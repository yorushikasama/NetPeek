using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NetPeek.Installer;

internal sealed record InstallVolume(string Root, string Format, long AvailableBytes, Guid Id)
{
    internal sealed record Identity(string Root, Guid Id, uint DriveType)
    {
        public bool IsFixedDriveRoot => DriveType == 3 && Root.Length == 3 &&
            char.IsAsciiLetter(Root[0]) && Root[1] == ':' && Root[2] == '\\';
    }

    public static InstallVolume Query(string path)
    {
        var identity = Resolve(path, out var existing);
        var name = identity.Root;
        var format = new StringBuilder(256);
        if (!GetVolumeInformation(name, IntPtr.Zero, 0, out _, out _, out var flags, format, (uint)format.Capacity))
            throw VolumeError(name);
        if (!GetDiskFreeSpaceEx(existing, out var available, out _, out _))
            throw VolumeError(existing);
        var fs = format.ToString();
        if ((flags & 8 /* FILE_PERSISTENT_ACLS */) == 0 ||
            (!fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && !fs.Equals("ReFS", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"卷 {name} 是 {fs} 格式，不支持所需的访问权限控制。请选择本机 NTFS 或 ReFS 磁盘上的目录。");
        return new(name, fs, (long)Math.Min(available, (ulong)long.MaxValue), identity.Id);
    }

    internal static Identity Resolve(string path) => Resolve(path, out _);

    private static Identity Resolve(string path, out string existing)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("请选择本机磁盘上的目录。");
        CheckInstallPath(path);
        existing = FindExistingDirectory(path, ReadAttributes);
        var root = new StringBuilder(32768);
        if (!GetVolumePathName(existing, root, (uint)root.Capacity))
            throw VolumeError(existing);
        var name = root.ToString();
        var driveType = GetDriveType(name);
        if (driveType is not (2 or 3 or 6) || !TryReadVolumeGuidPath(name, out var volume) ||
            !TryParseVolumeGuidPath(volume, out var id))
            throw VolumeError(name);
        if (string.Equals(Path.TrimEndingDirectorySeparator(name), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能使用卷根目录，请选择一个专用子目录。");
        return new(name, id, driveType);
    }

    internal static bool TryParseVolumeGuidPath(ReadOnlySpan<char> path, out Guid id)
    {
        id = Guid.Empty;
        return path.Length == 49 && path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) &&
            path[^1] == '\\' && Guid.TryParseExact(path.Slice(10, 38), "B", out id) && id != Guid.Empty;
    }

    internal static bool TryReadVolumeGuidPath(string mount, out string volume)
    {
        var buffer = new StringBuilder(64);
        var ok = GetVolumeNameForVolumeMountPoint(mount, buffer, (uint)buffer.Capacity);
        volume = buffer.ToString();
        return ok && TryParseVolumeGuidPath(volume, out _);
    }

    internal static Guid ParseRegisteredId(object value)
    {
        if (value is not string text || !Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty)
            throw new IOException("卸载登记中的安装卷 GUID 无效，未修改安装。");
        return id;
    }

    internal static void RequireIdentity(string path, Guid expected, Func<string, Identity> resolve)
    {
        Identity actual;
        try { actual = resolve(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new IOException("无法确认原安装卷，请恢复原磁盘和挂载路径后重试：" + path, ex);
        }
        if (actual.Id != expected)
            throw new IOException("安装位置已指向另一个卷，请恢复原磁盘和挂载路径后重试：" + path);
    }

    // 不把文件、权限错误或无效路径当成「尚未创建」；只回溯实际缺失的目录。
    internal static string FindExistingDirectory(string path, Func<string, FileAttributes?> attributes)
    {
        for (var current = path; ; current = Path.GetDirectoryName(current) ?? throw new DirectoryNotFoundException(path))
        {
            if (attributes(current) is not { } value) continue;
            if ((value & FileAttributes.Directory) == 0)
                throw new IOException("安装路径已被同名文件占用：" + current);
            return current;
        }
    }

    internal static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // 支持真正的目录挂载卷，但不通过符号链接或目录联接写入提升权限的安装文件。
    internal static void CheckInstallPath(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((ReadAttributes(current) & FileAttributes.ReparsePoint) != FileAttributes.ReparsePoint) continue;
            var mount = Path.TrimEndingDirectorySeparator(current) + "\\";
            if (!TryReadVolumeGuidPath(mount, out _))
                throw new InvalidOperationException("安装路径不能经过符号链接或目录联接：" + current);
        }
    }

    private static InvalidOperationException VolumeError(string path) =>
        new("无法查询安装位置所在的卷：" + path, new Win32Exception(Marshal.GetLastWin32Error()));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePath, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, IntPtr volumeName, uint volumeNameLength,
        out uint serial, out uint maxComponentLength, out uint flags, StringBuilder fsName, uint fsNameLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}
