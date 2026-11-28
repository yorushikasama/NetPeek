using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NetPeek.Installer;

/// 文件清单和提权下的文件操作；测试直接调用这里，不触碰服务、注册表或用户目录。
internal static class UninstallFiles
{
    private const uint ReadAttributes = 0x80;
    private const uint Delete = 0x10000;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileAttributeTagInfo = 9;
    private const uint MountPointTag = 0xA0000003;
    private const int FileDispositionInfoEx = 21;
    private const uint DeletePosix = 0x01 | 0x02; // DELETE | POSIX_SEMANTICS
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private const int DirNotEmpty = 145;

    internal static void RemoveBinaries(string installDir, Guid? volume = null)
    {
        RemoveFile(Path.Combine(installDir, Defs.AppExeName), volume);
        RemoveFile(Path.Combine(installDir, Defs.CollectorExeRelPath), volume);
        RemoveEmptyDirectory(Path.Combine(installDir, Defs.CollectorRelDir), volume);
    }

    internal static void RemoveSetupCopy(string installDir, Guid volume)
    {
        RemoveFile(Path.Combine(installDir, Defs.SetupExeName), volume);
        RemoveEmptyDirectory(installDir, volume);
    }

    internal static bool HasLegacyFiles(string installDir, Guid volume) =>
        new[] { Defs.AppExeName, Defs.SetupExeName, Defs.CollectorExeRelPath }.All(name =>
        {
            var regular = false;
            WithPath(Path.Combine(installDir, name), ReadAttributes, (path, handle) =>
                regular = (Attributes(handle, path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0, volume);
            return regular;
        });

    internal static void RemoveAppShortcuts(string programsPath, string desktopPath)
    {
        if (!string.IsNullOrEmpty(programsPath)) RemoveFile(Path.Combine(programsPath, "NetPeek", "NetPeek.lnk"));
        if (!string.IsNullOrEmpty(desktopPath)) RemoveFile(Path.Combine(desktopPath, "NetPeek.lnk"));
    }

    internal static void RemoveUninstallShortcut(string programsPath)
    {
        if (string.IsNullOrEmpty(programsPath)) return;
        var group = Path.Combine(programsPath, "NetPeek");
        RemoveFile(Path.Combine(group, "卸载 NetPeek.lnk"));
        RemoveEmptyDirectory(group);
    }

    internal static void WithInstallDirectory(string installDir, Guid volume, Action action) =>
        WithPath(installDir, ReadAttributes, (path, handle) =>
        {
            RequireDirectory(path, Attributes(handle, path));
            action();
        }, volume);

    internal static bool RemoveFile(string path, Guid? volume = null)
    {
        var removed = false;
        WithPath(path, Delete | ReadAttributes, (full, handle) =>
        {
            var attributes = Attributes(handle, full);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("预期为普通文件，已保留：" + full);
            removed = MarkForDeletion(handle, full);
        }, volume);
        return removed;
    }

    internal static void RemoveEmptyDirectory(string path, Guid? volume = null) =>
        WithPath(path, Delete | ReadAttributes, (full, handle) =>
        {
            RequireDirectory(full, Attributes(handle, full));
            MarkForDeletion(handle, full, allowNonempty: true);
        }, volume);

    internal static void RemoveUserData(string profileDataPath)
    {
        if (!string.IsNullOrEmpty(profileDataPath))
            WithPath(Path.Combine(profileDataPath, Defs.AppDataDirName), Delete | ReadAttributes,
                (path, handle) => RemoveDataEntry(path, handle, expectDirectory: true));
    }

    private static void RemoveDataEntry(string path, SafeFileHandle handle, bool expectDirectory = false)
    {
        var attributes = Attributes(handle, path);
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if (expectDirectory && !isDirectory)
            throw new IOException("预期为数据目录，已保留：" + path);
        if (isDirectory && (attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                using var childHandle = Open(child, Delete | ReadAttributes);
                if (childHandle is not null) RemoveDataEntry(child, childHandle);
            }
        }
        // 数据清除是显式授权的；若遇重解析点，仅删除打开的链接本身。
        MarkForDeletion(handle, path);
    }

    internal static string LocalPath(string path)
    {
        // 不接受相对路径、UNC、设备路径或备用数据流。
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            (path[2] != '\\' && path[2] != '/') || path.AsSpan(2).Contains(':'))
            throw new IOException("不是本机绝对路径：" + path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.Length <= 3)
            throw new IOException("不能清理磁盘根目录：" + full);
        return full;
    }

    private static void WithPath(string path, uint access, Action<string, SafeFileHandle> action, Guid? expectedVolume = null)
    {
        var full = LocalPath(path);
        var ancestors = new Stack<string>();
        for (var parent = Path.GetDirectoryName(full); parent is { Length: > 3 }; parent = Path.GetDirectoryName(parent))
            ancestors.Push(parent);
        var pinned = new List<SafeFileHandle>();
        string? mountPath = null;
        string? volumeRoot = null;
        string PhysicalPath(string current) => mountPath is null || volumeRoot is null
            ? current : volumeRoot + current[(mountPath.Length + 1)..];
        try
        {
            foreach (var ancestor in ancestors)
            {
                var physical = PhysicalPath(ancestor);
                var directory = Open(physical, ReadAttributes);
                if (directory is null) return;
                pinned.Add(directory);
                var info = ReadInfo(directory, physical);
                if (info.ReparseTag == MountPointTag && ReadMountedVolume(physical, ancestor) is { } mounted)
                {
                    // 仅接受 Mount Manager 识别的实际挂载卷。后续路径从卷 GUID 根打开，
                    // 不再经过挂载点；普通 junction 不会被作为目录遍历。
                    mountPath = ancestor;
                    volumeRoot = mounted;
                }
                else
                {
                    RequireDirectory(physical, info.Attributes);
                }
            }
            var target = PhysicalPath(full);
            using var handle = Open(target, access);
            if (handle is null) return;
            if (expectedVolume is { } expected)
            {
                // 核对实际打开的对象，不能只相信先前通过盘符/挂载目录查到的卷。
                var final = new StringBuilder(32768);
                var length = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 1 /* VOLUME_NAME_GUID */);
                if (length < 49 || length >= final.Capacity ||
                    !InstallVolume.TryParseVolumeGuidPath(final.ToString().AsSpan(0, 49), out var actual) || actual != expected)
                    throw new IOException("打开的文件不在原安装卷，已保留：" + full);
            }
            action(target, handle);
        }
        finally
        {
            for (var i = pinned.Count - 1; i >= 0; i--) pinned[i].Dispose();
        }
    }

    private static string? ReadMountedVolume(string path, string logicalPath)
    {
        if (!InstallVolume.TryReadVolumeGuidPath(path + "\\", out var root)) return null;

        var names = new char[512];
        if (!GetVolumePathNamesForVolumeNameW(root, names, (uint)names.Length, out var size))
        {
            if (size <= names.Length || size > 32768) return null;
            names = new char[size];
            if (!GetVolumePathNamesForVolumeNameW(root, names, (uint)names.Length, out _)) return null;
        }
        var registered = new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return registered.Contains(logicalPath + "\\", StringComparer.OrdinalIgnoreCase) ? root : null;
    }

    private static SafeFileHandle? Open(string path, uint access)
    {
        // 不共享 DELETE，防止已核对的祖先/目标被重命名替换。末段始终打开自身而非链接目标。
        var handle = CreateFileW(path, access, FileShare.ReadWrite, IntPtr.Zero, OpenExisting,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is FileNotFound or PathNotFound) return null;
            throw FileError(path, error);
        }
        // 即使中间路径被重定向，也不对实际打开的位置不同的对象执行删除。
        var useVolumeGuid = path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);
        var expected = useVolumeGuid ? path : @"\\?\" + path;
        var actual = new StringBuilder(expected.Length + 1);
        var length = GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, useVolumeGuid ? 1u : 0u);
        if (length > 0 && length < actual.Capacity &&
            string.Equals(actual.ToString(), expected, StringComparison.OrdinalIgnoreCase))
            return handle;

        handle.Dispose();
        throw new IOException("实际路径与预期不同，已保留：" + path);
    }

    private static FileAttributes Attributes(SafeFileHandle handle, string path) => ReadInfo(handle, path).Attributes;

    private static AttributeTagInfo ReadInfo(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, 8))
            throw FileError(path, Marshal.GetLastPInvokeError());
        return info;
    }

    private static void RequireDirectory(string path, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            throw new IOException("路径不是普通目录，已保留：" + path);
    }

    private static bool MarkForDeletion(SafeFileHandle handle, string path, bool allowNonempty = false)
    {
        // POSIX disposition 允许已共享打开的文件在最后句柄释放前先解除名称绑定，
        // 删除绑定在打开的对象上，不将路径交给延迟运行的提权命令。
        var flags = DeletePosix;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, ref flags, sizeof(uint))) return true;
        var error = Marshal.GetLastPInvokeError();
        if (allowNonempty && error == DirNotEmpty) return false;
        throw FileError(path, error);
    }

    private static IOException FileError(string path, int code) =>
        new($"无法清理 {path}：{new Win32Exception(code).Message} ({code})");

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, FileShare shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, [Out] char[] names, uint size,
        out uint requiredSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref uint flags, uint size);
}
