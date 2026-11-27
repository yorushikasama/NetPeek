using System.IO;
using System.Text.RegularExpressions;

namespace NetPeek.Installer;

/// 把步骤异常翻成用户看得懂的一句话。安装器自己抛的异常本来就是中文可操作文案，原样用；
/// 系统抛的（IO/ACL/权限）是英文 Win32 原文，单独弹给用户只会得到截图里那种
/// 「The security identifier is not allowed…」—— 这里按类型和 HResult 换成中文原因，
/// 英文原文降级成细节行，日志里两样都留。
internal static class SetupErrors
{
    private static readonly Regex Cjk = new(@"\p{IsCJKUnifiedIdeographs}");

    // Win32 错误码（IOException.HResult 低 16 位）
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorHandleDiskFull = 39;
    private const int ErrorDiskFull = 112;

    public static (string Reason, string? Raw) Describe(Exception ex)
    {
        var raw = ex.InnerException?.Message ?? ex.Message;
        if (ex is InvalidOperationException && Cjk.IsMatch(ex.Message))
            return (ex.Message, ex.InnerException?.Message);

        var reason = ex switch
        {
            UnauthorizedAccessException =>
                "没有写入权限：目标文件被设为只读，或被安全软件拦截。请换一个目录，或暂时放行安装程序后重试。",
            PathTooLongException => "安装路径太长，请换一个更短的目录。",
            DirectoryNotFoundException or DriveNotFoundException => "安装目录所在的磁盘或上级目录不存在，请重新选择安装位置。",
            IOException io => (io.HResult & 0xFFFF) switch
            {
                ErrorSharingViolation or ErrorLockViolation =>
                    "有文件正被占用（可能是 NetPeek 仍在运行或正被杀毒软件扫描）。请稍等片刻后重试。",
                ErrorHandleDiskFull or ErrorDiskFull => "磁盘空间不足，请清理后重试，或换一个磁盘。",
                _ => "读写文件出错。",
            },
            _ => "安装时发生意外错误。",
        };
        return (reason, raw);
    }

    /// 日志用：异常本身 + 内层原文，一行写完。
    public static string ForLog(Exception ex) =>
        ex.InnerException is null ? ex.Message : ex.Message + " ← " + ex.InnerException.Message;
}
