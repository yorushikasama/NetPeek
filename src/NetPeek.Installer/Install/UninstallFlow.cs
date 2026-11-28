using System.IO;
using Microsoft.Win32;

namespace NetPeek.Installer;

/// 显式卸载仍清理当前用户的历史、设置和 WebView2 缓存。
internal sealed class UninstallFlow
{
    public sealed record Result(bool Success, string? Error, string? Warning = null);

    internal sealed record Operations(
        Action CheckVolume, Action StopService, Action DeleteService, Action RemoveBinaries,
        Action RemoveAppShortcuts, Action RemoveUserData, Action RemoveAutostart,
        Action RemoveRegistration, Action RemoveUninstallShortcut, Action RemoveSetupCopy);

    public static Result Run(Action<string>? notify = null)
    {
        try
        {
            // 没有登记就没有归属依据；不猜路径，也不改动服务或当前用户数据。
            var registration = ReadRegistration();
            if (registration is null) return new Result(true, null);
            var (dir, volume) = registration.Value;
            SetupLog.Write("卸载开始，安装目录=" + dir);

            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var notes = new List<string>();
            var warning = RunCleanup(new Operations(
                CheckVolume: () => InstallVolume.RequireIdentity(dir, volume, InstallVolume.Resolve),
                StopService: () =>
                {
                    if (Svc.GetState(Defs.ServiceName) is not (Svc.State.Missing or Svc.State.DeletePending) && !ServiceMatches(dir))
                        throw new IOException("采集服务启动路径与原安装不一致，未停止或删除服务。");
                    Svc.StopConfirmed(Defs.ServiceName);
                },
                DeleteService: () => Svc.DeleteConfirmed(Defs.ServiceName),
                RemoveBinaries: () =>
                {
                    UninstallFiles.WithInstallDirectory(dir, volume, () => InstallFlow.KillApp(dir, Defs.AppExeName, notes));
                    UninstallFiles.RemoveBinaries(dir, volume);
                },
                RemoveAppShortcuts: () => UninstallFiles.RemoveAppShortcuts(programs, desktop),
                RemoveUserData: () =>
                {
                    UninstallFiles.RemoveUserData(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
                    UninstallFiles.RemoveUserData(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                },
                RemoveAutostart: () =>
                {
                    using var run = Registry.CurrentUser.OpenSubKey(Defs.RunKeyPath, writable: true);
                    run?.DeleteValue(Defs.RunValueName, throwOnMissingValue: false);
                },
                RemoveRegistration: () => Registry.LocalMachine.DeleteSubKey(Defs.UninstallKeyPath, throwOnMissingSubKey: false),
                RemoveUninstallShortcut: () => UninstallFiles.RemoveUninstallShortcut(programs),
                RemoveSetupCopy: () => UninstallFiles.RemoveSetupCopy(dir, volume)));
            notes.Add("已清理采集服务、NetPeek 程序文件、本用户数据和卸载登记；保留未知程序文件。");
            if (warning is not null) notes.Add(warning);
            SetupLog.Write("卸载完成：" + string.Join("；", notes));
            notify?.Invoke(string.Join("\n", notes));
            return new Result(true, null, warning);
        }
        catch (Exception ex)
        {
            SetupLog.Write("卸载失败：" + ex.Message);
            return new Result(false, ex.Message);
        }
    }

    private static (string Directory, Guid Volume)? ReadRegistration()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Defs.UninstallKeyPath, writable: true);
        if (key is null) return null;
        var registered = ReadRaw(key, "InstallLocation") as string;
        if (string.IsNullOrWhiteSpace(registered)) throw new IOException("卸载登记缺少有效的安装目录，未执行清理。");
        var dir = InstallFlow.ValidateDir(UninstallFiles.LocalPath(registered));
        var volume = ValidateRegistration(dir, ReadRaw(key, Defs.InstallVolumeValue), InstallVolume.Resolve,
            id => UninstallFiles.HasLegacyFiles(dir, id) && ServiceMatches(dir) &&
                string.Equals(ReadRaw(key, "UninstallString") as string,
                    "\"" + Path.Combine(dir, Defs.SetupExeName) + "\" --uninstall", StringComparison.OrdinalIgnoreCase),
            id => key.SetValue(Defs.InstallVolumeValue, id.ToString("D"), RegistryValueKind.String));
        return (dir, volume);
    }

    private static object? ReadRaw(RegistryKey? key, string name) =>
        key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

    private static bool ServiceMatches(string dir)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Defs.ServiceName);
        return ReadRaw(key, "ImagePath") is string image &&
            InstallFlow.MatchesServicePath(image, Path.Combine(dir, Defs.CollectorExeRelPath));
    }

    internal static Guid ValidateRegistration(string dir, object? registeredVolume, Func<string, InstallVolume.Identity> resolve,
        Func<Guid, bool> hasLegacyEvidence, Action<Guid> persistLegacyVolume)
    {
        if (registeredVolume is not null)
        {
            var id = InstallVolume.ParseRegisteredId(registeredVolume);
            InstallVolume.RequireIdentity(dir, id, resolve);
            return id;
        }

        // 未登记过卷身份时不兼容目录挂载卷、移动盘或缺少佐证的半残安装。
        var legacy = resolve(dir);
        if (!legacy.IsFixedDriveRoot || !hasLegacyEvidence(legacy.Id))
            throw new IOException("旧版未登记安装卷，无法确认原安装。请恢复原本机固定磁盘和 NetPeek 安装后重试；未执行清理。");
        InstallVolume.RequireIdentity(dir, legacy.Id, resolve);
        // 清理可能先移除服务或 EXE 再失败，先保存刚核实的身份，让下次不再依赖旧版证据。
        persistLegacyVolume(legacy.Id);
        return legacy.Id;
    }

    internal static string? RunCleanup(Operations ops)
    {
        ops.CheckVolume();
        ops.StopService();
        ops.CheckVolume();
        ops.DeleteService();
        ops.CheckVolume();
        ops.RemoveBinaries();
        ops.RemoveAppShortcuts();
        ops.RemoveUserData();
        ops.RemoveAutostart();
        ops.CheckVolume();
        ops.RemoveRegistration();

        // 登记删除是最后一个必需步骤；失败时开始菜单卸载入口及其目标仍可重试。
        // 不把原路径交给退出后运行的提权命令；锁定或卷变化时仅报告残留。
        try
        {
            ops.RemoveUninstallShortcut();
            ops.CheckVolume();
            ops.RemoveSetupCopy();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "卸载已完成，但卸载快捷方式或安装器副本未能清理，可手动删除：" + ex.Message;
        }
    }
}
