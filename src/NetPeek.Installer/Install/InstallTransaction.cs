using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32;

namespace NetPeek.Installer;

internal sealed class InstallTransaction
{
    private readonly Stack<(string Name, Action Undo)> _undo = new();
    private readonly List<string> _boundaries = new();
    private readonly HashSet<string> _scratchFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _scratchDirectories = new(StringComparer.OrdinalIgnoreCase);
    private bool _retainBackup;
    public string? Workspace { get; set; }
    public Action? CheckWorkspaceVolume { get; set; }

    public void TrackScratch(string path, bool isDirectory = false) =>
        (isDirectory ? _scratchDirectories : _scratchFiles).Add(path);

    public void Record(string name, Action undo) => _undo.Push((name, undo));
    public void Note(string boundary, bool retainBackup = false)
    {
        if (!_boundaries.Contains(boundary)) _boundaries.Add(boundary);
        _retainBackup |= retainBackup;
    }

    public sealed record Result(int Restored, string[] Failed, string[] Notes, string? RetainedBackup)
    {
        public string Summary => Failed.Length != 0 ? "未能完全回退：" + string.Join("、", Failed) + "。"
            : Restored == 0 ? "没有需要回退的 NetPeek 改动。" : "已回退本次记录的 NetPeek 改动。";
    }

    public Result Rollback(List<string> log)
    {
        var restored = 0;
        var failed = new List<string>();
        while (_undo.TryPop(out var item))
        {
            try { item.Undo(); restored++; log.Add("已回退：" + item.Name); }
            catch (Exception ex) { failed.Add(item.Name); log.Add($"回退失败（{item.Name}）：{ex}"); }
        }
        if (failed.Count == 0 && !_retainBackup)
        {
            try { Clean(); }
            catch (Exception ex) { failed.Add("暂存目录清理"); log.Add("暂存目录清理失败：" + ex); }
        }
        foreach (var note in _boundaries) log.Add(note);
        if (Workspace is not null) log.Add("暂存和备份保留在：" + Workspace);
        return new(restored, failed.Distinct().ToArray(), _boundaries.ToArray(), Workspace);
    }

    public string? Commit()
    {
        _undo.Clear();
        try { Clean(); return null; }
        catch (Exception ex) { return "安装成功，但未能清理暂存目录 " + Workspace + "：" + ex.Message; }
    }

    private void Clean()
    {
        if (Workspace is not { } work) return;
        CheckWorkspaceVolume?.Invoke();
        if (!InstallFile.Exists(work, isDirectory: true)) { Workspace = null; return; }

        // 先查整个已知布局，再删清单里的文件；即使检查后加入未知文件，也绝不递归删除。
        void CheckLayout(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (_scratchDirectories.Contains(entry) && InstallFile.Exists(entry, isDirectory: true))
                    CheckLayout(entry);
                else if (!_scratchFiles.Contains(entry) || !InstallFile.Exists(entry, isDirectory: false))
                    throw new IOException("暂存目录中发现非安装器文件，已保留：" + entry);
            }
        }
        CheckLayout(work);
        foreach (var file in _scratchFiles)
            if (InstallFile.Exists(file, isDirectory: false)) File.Delete(file);
        foreach (var directory in _scratchDirectories.OrderByDescending(path => path.Length))
            if (InstallFile.Exists(directory, isDirectory: true)) Directory.Delete(directory);
        Directory.Delete(work);
        Workspace = null;
    }

    // 创建时就用受保护的安全描述符，不先在可写父目录下创建再补 ACL。
    public static void CreateProtectedDirectory(string path, DirectorySecurity security)
    {
        var pin = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        try
        {
            var attrs = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = pin.AddrOfPinnedObject(),
            };
            if (!CreateDirectory(path, ref attrs))
                throw new IOException("无法创建受保护的目录：" + path, new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
}

internal sealed record InstallFile(string Live, string Staged, string Backup, bool IsDirectory)
{
    public static void CheckCollectorDirectory(string path)
    {
        if (!Exists(path, isDirectory: true)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (!Path.GetFileName(entry).Equals(Defs.CollectorExeName, StringComparison.Ordinal) ||
                (InstallVolume.ReadAttributes(entry) is { } attributes &&
                 (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
                throw new IOException("采集器目录包含不属于安装器的内容，请先移出后重试：" + entry);
        }
    }

    public static long Measure(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            CheckCollectorDirectory(path);
            return Measure(Path.Combine(path, Defs.CollectorExeName), isDirectory: false);
        }
        return Exists(path, isDirectory: false) ? new FileInfo(path).Length : 0;
    }

    public void Snapshot(InstallTransaction tx)
    {
        Track(tx, Staged);
        Track(tx, Backup);
        if (!IsDirectory)
        {
            if (Exists(Live, isDirectory: false)) File.Copy(Live, Backup);
            return;
        }
        CheckCollectorDirectory(Live);
        if (!Exists(Live, isDirectory: true)) return;
        Directory.CreateDirectory(Backup);
        var source = Path.Combine(Live, Defs.CollectorExeName);
        if (Exists(source, isDirectory: false)) File.Copy(source, Path.Combine(Backup, Defs.CollectorExeName));
    }

    private void Track(InstallTransaction tx, string path)
    {
        tx.TrackScratch(path, IsDirectory);
        if (IsDirectory) tx.TrackScratch(Path.Combine(path, Defs.CollectorExeName));
    }

    // 同卷移动原件，不用复制品覆盖原 ACL/所有者。预先复制的备份只用于手动恢复。
    public bool UndoFailed { get; private set; }

    public void Swap(InstallTransaction tx, Func<bool> canRestore)
    {
        void UndoMove(string from, string to)
        {
            try { RequireSafe(canRestore); Move(from, to); }
            catch { UndoFailed = true; throw; }
        }

        var original = Backup + ".original";
        Track(tx, original);
        if (IsDirectory)
        {
            CheckCollectorDirectory(Staged);
            CheckCollectorDirectory(Live);
        }
        if (Exists(Live, IsDirectory))
        {
            if (!Exists(Backup, IsDirectory)) throw new IOException("切换时发现未备份的安装文件：" + Live);
            Move(Live, original);
            tx.Record("程序文件", () => UndoMove(original, Live));
            // 即使有文件在检查和移动之间写入，也恢复整份原件，不继续切换。
            if (IsDirectory) CheckCollectorDirectory(original);
        }
        Move(Staged, Live);
        tx.Record("程序文件", () =>
        {
            try { if (IsDirectory) CheckCollectorDirectory(Live); }
            catch { UndoFailed = true; throw; }
            UndoMove(Live, Staged);
        });
        if (IsDirectory) CheckCollectorDirectory(Live);
    }

    private void Move(string from, string to)
    {
        if (IsDirectory) Directory.Move(from, to);
        else File.Move(from, to);
    }

    private static void RequireSafe(Func<bool> canRestore)
    {
        if (!canRestore()) throw new InvalidOperationException("采集服务尚未确认停止，保留文件和备份以待恢复。");
    }

    internal static bool Exists(string path, bool isDirectory)
    {
        if (InstallVolume.ReadAttributes(path) is not { } attrs) return false;
        if ((attrs & FileAttributes.ReparsePoint) != 0 || ((attrs & FileAttributes.Directory) != 0) != isDirectory)
            throw new IOException("安装文件位置包含链接或不是预期类型：" + path);
        return true;
    }

}

internal static class InstallShortcut
{
    public static void CopyOver(string source, string live)
    {
        InstallFile.Exists(live, isDirectory: false);
        var temp = Path.Combine(Path.GetDirectoryName(live)!, ".NetPeek-link-" + Guid.NewGuid().ToString("N"));
        File.Copy(source, temp);
        try { File.Move(temp, live, overwrite: true); }
        finally { File.Delete(temp); }
    }
}

// 只还原安装器拥有的值，且保留 REG_EXPAND_SZ 的原始字符串和所有值类型。
internal sealed class InstallRegistrySnapshot(RegistryKey root, string path, IEnumerable<string> names)
{
    private readonly Dictionary<string, (object Value, RegistryValueKind Kind)> _values = new();
    private readonly string[] _names = names.ToArray();
    private bool _existed;

    public void Capture()
    {
        using var key = root.OpenSubKey(path);
        _existed = key is not null;
        if (key is null) return;
        foreach (var name in _names)
            if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is { } value)
                _values.Add(name, (value, key.GetValueKind(name)));
    }

    public void Restore()
    {
        using (var key = _existed ? root.CreateSubKey(path) : root.OpenSubKey(path, writable: true))
        {
            if (key is null) return;
            foreach (var name in _names)
                if (_values.TryGetValue(name, out var value)) key.SetValue(name, value.Value, value.Kind);
                else key.DeleteValue(name, throwOnMissingValue: false);
            if (_existed || key.ValueCount != 0 || key.SubKeyCount != 0) return;
        }
        root.DeleteSubKey(path, throwOnMissingSubKey: false);
    }
}
