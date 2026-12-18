using System.IO;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Mist.Terminal;

internal sealed record UploadFileResult(string Name, string State, string? Error = null);
internal sealed record UploadProgress(string Name, int Index, int Count, long Done, long Total);
internal sealed record BatchUploadResult(UploadFileResult[] Files)
{
    public int Uploaded => Files.Count(x => x.State == "uploaded");
    public int Skipped => Files.Count(x => x.State == "skipped");
    public int Failed => Files.Count(x => x.State == "failed");
    public int Pending => Files.Count(x => x.State == "pending");
    public bool Success => Failed == 0 && Pending == 0;
}

// Sequential uploads, independent of the window and renderer. Existing remote entries are never overwritten.
internal static class BatchUpload
{
    private static bool ConnectionLost(Exception ex) => ex is SshConnectionException or SshOperationTimeoutException
        or ObjectDisposedException or SocketException or TimeoutException
        or SftpException { StatusCode: StatusCode.NoConnection or StatusCode.ConnectionLost };

    internal static string DescribeError(Exception ex, bool disconnected = false)
    {
        if (ex is SshOperationTimeoutException or TimeoutException)
            return "SFTP 操作超时，请检查连接后重试。";
        if (disconnected || ConnectionLost(ex))
            return "SFTP 连接已断开，请重新连接后重试。";
        if (ex is SftpException remote)
        {
            bool Contains(string text) => remote.Message.Contains(text, StringComparison.OrdinalIgnoreCase);
            if (Contains("read-only file system")) return "远程文件系统只读，请更换目录。";
            if (Contains("quota exceeded")) return "远程存储配额已用尽，请释放空间。";
            if (Contains("no space left") || Contains("disk full")) return "远程磁盘空间不足，请释放空间。";
            if (remote.StatusCode == StatusCode.PermissionDenied || Contains("permission denied"))
                return "没有远程目录的操作权限，请检查写入权限或更换目录。";
            if (remote.StatusCode == StatusCode.NoSuchFile)
                return "远程目录或临时文件不存在，请刷新目录后重试。";
            if (remote.StatusCode == StatusCode.OperationUnsupported) return "服务器不支持此上传操作。";
            if (string.IsNullOrWhiteSpace(remote.Message) || remote.Message.Equals("Failure", StringComparison.OrdinalIgnoreCase))
                return "服务器未说明失败原因，请检查目录权限和可用空间。";
            return "服务器返回错误：" + remote.Message;
        }
        return ex switch
        {
            FileNotFoundException or DirectoryNotFoundException => "本地文件不存在或已被移动，请重新选择。",
            UnauthorizedAccessException => "无法读取本地文件，请检查读取权限。",
            IOException io when (io.HResult & 0xffff) is 32 or 33 => "本地文件被占用，请关闭占用它的程序后重试。",
            _ => ex.Message
        };
    }

    public static BatchUploadResult Run(SftpClient client, IReadOnlyList<string> files, string directory,
        Action<UploadProgress> progress, CancellationToken cancellation = default)
    {
        var results = new List<UploadFileResult>();
        for (int i = 0; i < files.Count; i++)
        {
            if (cancellation.IsCancellationRequested)
            {
                for (; i < files.Count; i++) results.Add(new(Path.GetFileName(files[i]), "pending", "上传已取消"));
                break;
            }
            string local = files[i], name = Path.GetFileName(local), target = directory.TrimEnd('/') + "/" + name;
            string temporary = directory.TrimEnd('/') + "/.terminal-upload-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\')) throw new IOException("文件名无效。");
                if (client.Exists(target)) { results.Add(new(name, "skipped", "同名文件或文件夹已存在")); continue; }
                using var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024);
                long length = input.Length, done = 0, last = 0;
                var modified = File.GetLastWriteTimeUtc(local);
                progress(new(name, i + 1, files.Count, 0, length));
                cancellation.ThrowIfCancellationRequested();
                using (var output = client.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    created = true;
                    byte[] buffer = new byte[128 * 1024]; int count;
                    while ((count = input.ReadAsync(buffer, cancellation).AsTask().GetAwaiter().GetResult()) > 0)
                    {
                        output.WriteAsync(buffer.AsMemory(0, count), cancellation).AsTask().GetAwaiter().GetResult();
                        done += count;
                        if (Environment.TickCount64 - last >= 120 || done == length)
                        { last = Environment.TickCount64; progress(new(name, i + 1, files.Count, done, length)); }
                    }
                    output.Flush();
                }
                cancellation.ThrowIfCancellationRequested();
                if (done != length || input.Length != length || File.GetLastWriteTimeUtc(local) != modified || client.GetAttributes(temporary).Size != length)
                    throw new IOException("文件在上传期间发生变化，请重新上传。");
                if (client.Exists(target)) { results.Add(new(name, "skipped", "同名文件或文件夹已存在")); continue; }
                // Standard SFTP rename refuses an existing destination; never use the replacing POSIX extension.
                client.RenameFile(temporary, target);
                created = false; results.Add(new(name, "uploaded"));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                results.Add(new(name, "pending", "上传已取消"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshException || ConnectionLost(ex))
            {
                bool disconnected = !client.IsConnected;
                results.Add(new(name, "failed", DescribeError(ex, disconnected)));
                if (disconnected || ConnectionLost(ex))
                {
                    for (i++; i < files.Count; i++) results.Add(new(Path.GetFileName(files[i]), "pending", "连接中断，尚未上传"));
                    break;
                }
            }
            finally
            {
                if (created && client.IsConnected) try { client.DeleteFile(temporary); } catch { /* Connection loss can leave the staging file for later cleanup. */ }
            }
        }
        return new(results.ToArray());
    }
}
