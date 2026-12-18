using System.Security.Cryptography;
using System.Text;
using Mist.Terminal;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

string root = Path.Combine(Path.GetTempPath(), "terminal-upload-test-" + Guid.NewGuid().ToString("N"));
string remote = "/batch-upload-" + Guid.NewGuid().ToString("N");
Directory.CreateDirectory(root);
SftpClient Connect() { var c = new SftpClient("127.0.0.1", 22992, "mist-test", "test-only"); c.Connect(); return c; }
void Check(bool value, string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }
string Local(string name, byte[] content) { string path = Path.Combine(root, name); File.WriteAllBytes(path, content); return path; }
using var client = Connect();
client.CreateDirectory(remote);
try
{
    byte[] binary = RandomNumberGenerator.GetBytes(512 * 1024), chinese = Encoding.UTF8.GetBytes("批量上传\r\n内容完整");
    string text = Local("中文 文本.txt", chinese), empty = Local("empty.txt", []), data = Local("data.bin", binary);
    var starts = new List<string>();
    var result = BatchUpload.Run(client, [text, empty, data], remote, p =>
    {
        if (p.Done != 0) return;
        starts.Add(p.Name);
        if (p.Index == 2 && !client.Exists(remote + "/中文 文本.txt")) throw new Exception("Uploads were not sequential");
    });
    Check(result.Success && result.Uploaded == 3 && starts.SequenceEqual(new[] {"中文 文本.txt", "empty.txt", "data.bin"}), "multiple files upload sequentially including Chinese names and empty files");
    Check(client.ReadAllBytes(remote + "/中文 文本.txt").SequenceEqual(chinese) && client.ReadAllBytes(remote + "/data.bin").SequenceEqual(binary) && client.GetAttributes(remote + "/empty.txt").Size == 0, "uploaded bytes exactly match selected files");
    string next = Local("new.txt", [4,5,6]);
    result = BatchUpload.Run(client, [text, Path.Combine(root, "missing.txt"), next], remote, _ => {});
    Check(result.Uploaded == 1 && result.Skipped == 1 && result.Failed == 1 && result.Files[1].Name == "missing.txt", "existing names skip and local failure does not block remaining files");
    Check(result.Files[1].Error!.Contains("本地文件不存在"), "missing local source is distinguished from a missing destination");
    string denied = remote + "/__deny_upload__", failed = remote + "/__fail_upload__";
    client.CreateDirectory(denied);
    client.CreateDirectory(failed);
    result = BatchUpload.Run(client, [text, data], denied, _ => {});
    Check(result.Failed == 2 && result.Files.All(f => f.Error!.Contains("写入权限")) && !client.Exists(denied + "/data.bin"), "readable but unwritable directory reports permission denial for each file");
    result = BatchUpload.Run(client, [text], remote + "/missing", _ => {});
    Check(result.Failed == 1 && result.Files[0].Error!.Contains("远程目录"), "missing remote directory is identified");
    result = BatchUpload.Run(client, [text], failed, _ => {});
    Check(result.Failed == 1 && result.Files[0].Error!.Contains("未说明"), "generic SFTP failure does not claim a specific cause");
    foreach (var (message, hint) in new[] { ("No space left on device", "磁盘空间不足"), ("Disk quota exceeded", "配额"), ("Read-only file system", "只读") })
        Check(BatchUpload.DescribeError(new SftpException(StatusCode.Failure, message)).Contains(hint), "explicit server reason: " + message);
    string locked = Local("locked.txt", [7]);
    using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        result = BatchUpload.Run(client, [locked], remote, _ => {});
    Check(result.Failed == 1 && result.Files[0].Error!.Contains("占用") && !client.Exists(remote + "/locked.txt"), "locked local source is reported without creating a remote file");
    result = BatchUpload.Run(client, [Local("__deny_rename__", [1]), Local("after.txt", [2])], remote, _ => {});
    Check(result.Failed == 1 && result.Uploaded == 1 && result.Files[0].Error!.Contains("写入权限")
        && !client.Exists(remote + "/__deny_rename__") && !client.ListDirectory(remote).Any(x=>x.Name.StartsWith(".terminal-upload-")),
        "rename denial after the last byte cleans up staging, reports failure and continues");
    Check(client.ReadAllBytes(remote + "/中文 文本.txt").SequenceEqual(chinese), "same-name upload never overwrites remote content");
    client.CreateDirectory(remote + "/directory.txt");
    result = BatchUpload.Run(client, [Local("directory.txt", [1])], remote, _ => {});
    Check(result.Skipped == 1 && client.GetAttributes(remote + "/directory.txt").IsDirectory, "remote directory name collision is preserved");

    string cancelled = Local("cancelled.bin", binary), pending = Local("pending.txt", [9]);
    using (var cancel = new CancellationTokenSource())
    {
        result = BatchUpload.Run(client, [cancelled, pending], remote, p => { if(p.Done > 0)cancel.Cancel(); }, cancel.Token);
        Check(result.Pending == 2 && !client.Exists(remote + "/cancelled.bin") && !client.Exists(remote + "/pending.txt"), "cancellation stops the batch without exposing a partial final file");
    }
    Check(!client.ListDirectory(remote).Any(x=>x.Name.StartsWith(".terminal-upload-")), "cancelled staging file is cleaned while connection remains available");

    string racing = Local("racing.txt", binary);
    bool raced = false;
    using (var other = Connect())
    {
        result = BatchUpload.Run(client, [racing], remote, p =>
        {
            if (!raced && p.Done == p.Total) { raced = true; using var bytes = new MemoryStream(new byte[]{42}); other.UploadFile(bytes, remote + "/racing.txt", false); }
        });
    }
    Check(result.Skipped == 1 && client.ReadAllBytes(remote + "/racing.txt").SequenceEqual(new byte[]{42}), "file created remotely during upload is not replaced");

    string first = Local("first.txt", [7]), dropped = Local("dropped.bin", binary), last = Local("last.txt", [8]);
    using (var broken = Connect())
        result = BatchUpload.Run(broken, [first, dropped, last], remote, p => { if(p.Index == 2 && p.Done > 0)broken.Disconnect(); });
    Check(result.Uploaded == 1 && result.Failed == 1 && result.Pending == 1 && client.Exists(remote + "/first.txt") && !client.Exists(remote + "/dropped.bin") && !client.Exists(remote + "/last.txt"), "transport loss retains completed files and reports failed/unattempted files");
    Check(result.Files[1].Error!.Contains("连接已断开"), "transport loss provides a reconnect hint");
    using (var reconnected = Connect()) result = BatchUpload.Run(reconnected, [first, dropped, last], remote, _ => {});
    Check(result.Uploaded == 2 && result.Skipped == 1 && client.ReadAllBytes(remote + "/dropped.bin").SequenceEqual(binary), "reselecting batch after reconnect skips completed files and uploads remaining files");
}
finally
{
    foreach(var item in client.ListDirectory(remote).Where(x=>x.Name is not "." and not ".."))
        if(item.IsDirectory)client.DeleteDirectory(item.FullName);else client.DeleteFile(item.FullName);
    client.DeleteDirectory(remote);
    Directory.Delete(root, true); // Unique test-created directory only.
}
