using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Mist.Terminal;

public partial class MainWindow : Window
{
    private readonly ConcurrentDictionary<string, ITerminalSession> sessions = new();
    private readonly Dictionary<string,CancellationTokenSource> drags = new();
    private readonly HashSet<string> opening = [];
    private readonly HashSet<string> cancelled = [];
    private readonly Dictionary<string, (CancellationTokenSource Cancellation, string TransferId, TaskCompletionSource Completion)> downloads = new();
    private readonly Dictionary<string, (CancellationTokenSource Cancellation, TaskCompletionSource Completion)> uploads = new();
    private readonly Dictionary<(string Id, string Path), string> downloadDestinations = new();
    private readonly string dataDir = Environment.GetEnvironmentVariable("TERMINAL_DATA_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Terminal");
    private bool closing;
    private AppUpdates? updates;
    private RemoteEditor? editor;
    private static readonly JsonSerializerOptions json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public MainWindow()
    {
        InitializeComponent();
        WindowBounds.Attach(this);
        Loaded += async (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                editor = new RemoteEditor(Path.Combine(dataDir, "RemoteEdits"));
                editor.Changed += () => Send(new { type = "remoteEdits", entries = editor.List() });
                updates = new AppUpdates(dataDir);
                updates.Changed += status => Send(new { type = "update", status });
                string previous = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MistTerminal");
                foreach (var name in new[] { "settings.json", "known-hosts.json" })
                    if (Environment.GetEnvironmentVariable("TERMINAL_DATA_DIR") == null && !File.Exists(Path.Combine(dataDir, name)) && File.Exists(Path.Combine(previous, name))) File.Copy(Path.Combine(previous, name), Path.Combine(dataDir, name));
                var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDir, "WebView"));
                await Web.EnsureCoreWebView2Async(environment);
                Web.CoreWebView2.SetVirtualHostNameToFolderMapping("terminal.local", Path.Combine(AppContext.BaseDirectory, "www"), CoreWebView2HostResourceAccessKind.DenyCors);
                Web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                Web.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
                Web.CoreWebView2.Settings.IsZoomControlEnabled = false;
                Web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                Web.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
                Web.CoreWebView2.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://terminal.local/", StringComparison.Ordinal)) e.Cancel = true; };
                Web.CoreWebView2.WebMessageReceived += OnMessage;
                Web.Source = new Uri("https://terminal.local/index.html");
            }
            catch (Exception ex) { ConfirmWindow.Ask(this, "无法启动界面", "请确保已安装 Microsoft Edge WebView2 Runtime。", "知道了", ex.Message, false); Close(); }
        };
        Closing += (_, e) =>
        {
            if ((sessions.Count > 0 || opening.Count > 0) && !ConfirmWindow.Ask(this, "退出 Terminal？", "所有终端连接及正在运行的任务将结束。", "退出")) { e.Cancel = true; return; }
            closing = true;
            updates?.Dispose();
            editor?.Dispose();
            foreach (var download in downloads.Values) download.Cancellation.Cancel();
            foreach (var drag in drags.Values) drag.Cancel();
            foreach (var upload in uploads.Values) upload.Cancellation.Cancel();
            foreach (var session in sessions.Values) _ = Task.Run(session.Dispose);
            sessions.Clear(); Web.Dispose();
        };
    }
    private async void ToolbarClick(object sender, RoutedEventArgs e)
    {
        if (Web.CoreWebView2 == null) return;
        var action = (sender as FrameworkElement)?.Tag?.ToString();
        await Web.ExecuteScriptAsync($"window.terminalAction?.({JsonSerializer.Serialize(action)})");
        Web.Focus();
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void Send(object payload)
    {
        if (closing || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(() => { if (!closing) Web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, json)); });
    }
    private static string S(JsonElement p, string key, string fallback = "") => p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    private static int N(JsonElement p, string key, int fallback) => p.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) ? n : fallback;
    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string request = "";
        bool uploading = false;
        try
        {
            if (!e.Source.StartsWith("https://terminal.local/", StringComparison.Ordinal)) return;
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var p = document.RootElement.Clone();
            request = S(p, "request");
            var action = S(p, "action");
            uploading = action == "sftp" && S(p,"op") == "upload";
            var result = uploading && p.TryGetProperty("dropped",out var dropped) && dropped.ValueKind == JsonValueKind.True
                ? await FileOperation(S(p,"id"), p, e.AdditionalObjects.Cast<CoreWebView2File>().Select(f => f.Path).ToArray())
                : await Handle(action, p);
            if (request.Length > 0) Send(new { request, ok = true, result });
        }
        catch (Exception ex)
        {
            string error = uploading ? BatchUpload.DescribeError(ex) : ex.Message;
            if (request.Length > 0) Send(new { request, ok = false, error });
            else Send(new { type = "error", error });
        }
    }
    private async Task<object?> Handle(string action, JsonElement p)
    {
        string id = S(p, "id");
        switch (action)
        {
            case "panels":
                FilesButton.IsChecked = p.GetProperty("files").GetBoolean();
                SnippetsButton.IsChecked = p.GetProperty("snippets").GetBoolean();
                return null;
            case "cancelFileDrag":
                if (drags.TryGetValue(id, out var pendingDrag)) pendingDrag.Cancel();
                return null;
            case "updateStatus": return updates?.Status;
            case "updateCheck":
                if (updates != null) _ = updates.CheckAsync(manual: true);
                return updates?.Status;
            case "updateAutomatic":
                updates?.SetAutomatic(S(p, "enabled") == "yes");
                if (updates != null) _ = updates.CheckAsync();
                return updates?.Status;
            case "ready":
                if (updates != null) _ = updates.CheckAsync();
                return updates?.Status;
            case "load": return new SettingsStore(Path.Combine(dataDir, "settings.json")).LoadForUi();
            case "password": return new SettingsStore(Path.Combine(dataDir, "settings.json")).GetPassword(id);
            case "save":
                new SettingsStore(Path.Combine(dataDir, "settings.json")).Save(p);
                return null;
            case "create":
                if (sessions.ContainsKey(id) || !opening.Add(id)) throw new InvalidOperationException("会话已存在");
                ITerminalSession? created = null;
                try
                {
                    int cols = Math.Clamp(N(p, "cols", 100), 2, 500), rows = Math.Clamp(N(p, "rows", 30), 2, 300);
                    Action<string> output = data => Send(new { type = "output", id, data });
                    Action exited = () => Send(new { type = "exit", id });
                    created = await Task.Run<ITerminalSession>(() =>
                    {
                        if (S(p, "kind") != "ssh") return new ConPtySession(S(p, "shell"), cols, rows, output, exited);
                        string host = S(p, "host").Trim(); int port = N(p, "port", 22);
                        var remote = new SshSession(host, port, S(p, "username"), S(p, "password"), S(p, "keyPath"), S(p, "passphrase"), fingerprint => VerifyHost(host, port, fingerprint));
                        try { remote.Connect(cols, rows, output, exited); return remote; }
                        catch { remote.Dispose(); throw; }
                    });
                    if (closing || cancelled.Remove(id)) { created.Dispose(); return null; }
                    sessions[id] = created;
                    if (created is SshSession connected) editor?.Attach(connected.FileIdentity, connected, connected.CreateEditorClient);
                    return new { connected = true };
                }
                finally { opening.Remove(id); cancelled.Remove(id); }
            case "input":
                if (sessions.TryGetValue(id, out var input)) input.Write(S(p, "data"));
                else if (!opening.Contains(id)) Send(new { type = "exit", id });
                return null;
            case "resize":
                if (sessions.TryGetValue(id, out var resized)) resized.Resize(Math.Clamp(N(p, "cols", 80), 2, 500), Math.Clamp(N(p, "rows", 24), 2, 300));
                else if (!opening.Contains(id)) Send(new { type = "exit", id });
                return null;
            case "close":
                downloads.TryGetValue(id, out var download);
                download.Cancellation?.Cancel();
                if (drags.TryGetValue(id, out var drag)) drag.Cancel();
                uploads.TryGetValue(id, out var upload);
                upload.Cancellation?.Cancel();
                foreach (var key in downloadDestinations.Keys.Where(x => x.Id == id).ToArray()) downloadDestinations.Remove(key);
                if (opening.Contains(id)) cancelled.Add(id);
                sessions.TryRemove(id, out var removed);
                if (removed != null && editor != null) await editor.DetachAsync(removed);
                if (download.Completion != null) await download.Completion.Task;
                if (upload.Completion != null) await upload.Completion.Task;
                if (removed != null) await Task.Run(removed.Dispose);
                return null;
            case "copy": await ClipboardAccess.WriteAsync(new System.Windows.Interop.WindowInteropHelper(this).Handle, S(p, "text")); return null;
            case "paste": return await ClipboardAccess.ReadAsync(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            case "chooseKey":
                var keyDialog = new OpenFileDialog { Title = "选择 SSH 私钥", Filter = "所有文件|*.*" };
                return keyDialog.ShowDialog(this) == true ? keyDialog.FileName : null;
            case "pauseDownload":
                if (downloads.TryGetValue(id, out var running) && (S(p,"transferId").Length == 0 || running.TransferId == S(p,"transferId"))) running.Cancellation.Cancel();
                return null;
            case "sftp": return await FileOperation(id, p);
            case "remoteEdits": return editor?.List();
            case "remoteEditResolve":
                var issue = editor?.List().FirstOrDefault(e => e.Id == id);
                if (issue == null) return null;
                if (issue.State == "waiting")
                    ConfirmWindow.Ask(this, "文件尚未保存到服务器", "连接已断开，本地修改已保留，重连后自动保存。", "知道了", issue.RemotePath, false);
                else if (issue.State == "conflict")
                {
                    string observed = editor!.ConflictToken(id);
                    if (ConfirmWindow.Ask(this, "覆盖远端修改？", "远端文件已有其他修改，是否用本地内容覆盖？", "覆盖", issue.RemotePath))
                        await editor.SyncAsync(id, true, observed);
                }
                else if (issue.State == "failed" && ConfirmWindow.Ask(this, "文件保存失败", "本地修改已保留。", "重试", issue.RemotePath + "\n" + issue.Error))
                    await editor!.SyncAsync(id);
                return null;
            default: throw new InvalidOperationException("不支持的操作");
        }
    }
    private bool VerifyHost(string host, int port, string fingerprint) => Dispatcher.Invoke(() =>
    {
        if (closing) return false;
        string path = Path.Combine(dataDir, "known-hosts.json"), key = $"{host}:{port}";
        var hosts = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))! : new Dictionary<string, string>();
        if (hosts.TryGetValue(key, out string? known))
        {
            if (known == fingerprint) return true;
            ConfirmWindow.Ask(this, "服务器身份已更改", $"{key} 的指纹与已保存记录不同，连接已阻止。\n请核实服务器身份后再更新记录。", "知道了", $"SHA256:{fingerprint}", false); return false;
        }
        if (!ConfirmWindow.Ask(this, "信任此服务器？", $"首次连接 {key}\n核对指纹后，信任并保存此服务器。", "信任并连接", $"SHA256:{fingerprint}")) return false;
        hosts[key] = fingerprint; File.WriteAllText(path, JsonSerializer.Serialize(hosts)); return true;
    });
    private async Task<object?> FileOperation(string id, JsonElement p, string[]? droppedFiles = null)
    {
        if (!sessions.TryGetValue(id, out var session) || session is not SshSession remote) throw new InvalidOperationException("请先连接 SSH 会话");
        string op = S(p, "op"), path = S(p, "path", "."), local = "";
        if (op is "chooseDownloadFolder" or "dragDownload")
        {
            string[] paths = p.GetProperty("paths").EnumerateArray().Select(v => v.GetString() ?? "").ToArray();
            var names = paths.Select(v => FolderDownload.SafeName(v.Split('/').Last())).ToArray();
            if (names.Length == 0 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                throw new IOException("请选择可分别保存的文件。");
            if (op == "dragDownload")
            {
                using var drag = new CancellationTokenSource();
                if (!drags.TryAdd(id,drag)) throw new IOException("请等待拖放完成。");
                try
                {
                    string? folder = await ExplorerDrag.DestinationAsync(drag.Token);
                    if (folder == null || drag.IsCancellationRequested) return null;
                    string message = names.Length == 1 ? names[0] : $"已选择 {names.Length} 项";
                    if (!await ConfirmWindow.AskAsync(this, "下载到此文件夹？", message, "下载", folder, drag.Token)) return null;
                    if (drag.IsCancellationRequested) return null;
                    return names.Select(name => Path.Combine(folder, name)).ToArray();
                }
                catch (OperationCanceledException) when (drag.IsCancellationRequested) { return null; }
                finally { drags.Remove(id); }
            }
            var picker = new OpenFolderDialog { Title = "选择下载目录" };
            return picker.ShowDialog(this) == true ? names.Select(name => Path.Combine(picker.FolderName,name)).ToArray() : null;
        }
        if (op == "edit")
        {
            editor!.Attach(remote.FileIdentity, remote, remote.CreateEditorClient);
            string editId = await editor.OpenAsync(remote.FileIdentity, path);
            OpenWith.Show(new System.Windows.Interop.WindowInteropHelper(this).Handle, editor.LocalPath(editId));
            return new { success = true };
        }
        bool overwrite = S(p,"overwrite") == "yes", restart = S(p,"restart") == "yes";
        string transferId = S(p,"transferId");
        string[] uploadFiles = [];
        if (op == "upload")
        {
            if (uploads.ContainsKey(id)) throw new InvalidOperationException("当前会话已有上传任务。");
            if (droppedFiles != null)
            {
                if (droppedFiles.Length == 0 || droppedFiles.Any(path => !File.Exists(path))) throw new IOException("请拖入普通文件。");
                string message = droppedFiles.Length == 1 ? Path.GetFileName(droppedFiles[0]) : $"已选择 {droppedFiles.Length} 个文件";
                if (!await ConfirmWindow.AskAsync(this, "上传到远程目录？", message, "上传", path))
                    return new { cancelled = true };
                uploadFiles = droppedFiles;
            }
            else
            {
                var dialog = new OpenFileDialog { Title = "选择上传文件", Multiselect = true };
                if (dialog.ShowDialog(this) != true) return new { cancelled = true };
                uploadFiles = dialog.FileNames;
            }
            if (!sessions.TryGetValue(id, out var selectedSession) || selectedSession != remote) throw new IOException("会话已结束，请重新连接后上传。");
        }
        if (op is "download" or "prepareDownload")
        {
            if (op == "download" && downloads.ContainsKey(id)) throw new InvalidOperationException("当前会话已有下载任务。");
            if (S(p,"destination") is { Length: > 0 } destination) local = destination;
            else if (S(p, "resume") == "yes" && downloadDestinations.TryGetValue((id, path), out var saved)) local = saved;
            else if (S(p, "directory") == "yes")
            {
                var dialog = new OpenFolderDialog { Title = "选择保存位置（在其中创建同名文件夹）" };
                if (dialog.ShowDialog(this) != true) return new { cancelled = true };
                local = Path.Combine(dialog.FolderName, FolderDownload.SafeName(path.TrimEnd('/').Split('/').Last()));
            }
            else
            {
                var dialog = new SaveFileDialog { FileName = path.Split('/').Last(), Title = "下载 / 续传", OverwritePrompt = false };
                if (dialog.ShowDialog(this) != true) return new { cancelled = true };
                local = dialog.FileName;
            }
            downloadDestinations[(id, path)] = local;
            if (op == "prepareDownload" || S(p,"destination").Length == 0)
            {
                if (restart || File.Exists(local) || Directory.Exists(local))
                {
                    bool folder = S(p,"directory") == "yes";
                    string message = restart ? (folder ? "将清除旧断点，重新检查文件。" : "将丢弃此位置的旧断点，从头下载。") : "此位置已存在同名内容。";
                    message += folder ? "\n新增或更新文件，跳过未改动文件，保留本地其他文件。" : "\n下载完成后替换原文件；中断时保留原文件。";
                    if (!await ConfirmWindow.AskAsync(this, "确认下载并覆盖？", message, "下载并覆盖", local)) return new { cancelled = true };
                    overwrite = true;
                }
                if (op == "prepareDownload") return new { prepared = true, destination = local, overwrite = overwrite ? "yes" : "no" };
            }
        }
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (op == "download") downloads.Add(id, (cancellation, transferId, completion));
        if (op == "upload") uploads.Add(id, (cancellation, completion));
        var operationLock = op == "list" ? remote.BrowseLock : remote.FileLock;
        bool locked = false;
        try
        {
            await operationLock.WaitAsync(cancellation.Token);
            locked = true;
            return await Task.Run<object?>(() =>
            {
                var client = op == "list" ? remote.BrowserFiles : remote.Files;
                if (!client.IsConnected) client.Connect();
                if (op == "list")
                {
                    client.ChangeDirectory(path);
                    return new { path = client.WorkingDirectory, entries = client.ListDirectory(".").Where(x => x.Name is not "." and not "..").OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name).Select(x => new { name = x.Name, path = x.FullName, directory = x.IsDirectory, size = x.Length, modified = x.LastWriteTimeUtc }).ToArray() };
                }
                if (op == "upload")
                {
                    return BatchUpload.Run(client, uploadFiles, path,
                        progress => Send(new { type = "transfer", id, transferId, done = progress.Done, total = progress.Total, name = progress.Name, index = progress.Index, count = progress.Count }), cancellation.Token);
                }
                else if (op == "download")
                {
                    if (S(p, "directory") == "yes")
                    {
                        int skipped = FolderDownload.Run(client, remote.FileIdentity, path, local,
                            (done, total) => Send(new { type = "transfer", id, transferId, done, total }), cancellation.Token, overwrite, restart);
                        return new { success = true, skipped };
                    }
                    else ResumableDownload.Run(client, remote.FileIdentity, path, local,
                        (done, total) => Send(new { type = "transfer", id, transferId, done, total }), cancellation.Token, overwrite, restart);
                }
                else if (op == "mkdir") client.CreateDirectory(path);
                else if (op == "createFile") RemoteFiles.CreateEmptyFile(client, path);
                else if (op == "rename") client.RenameFile(path, S(p, "destination"));
                else throw new InvalidOperationException("不支持的文件操作");
                return new { success = true };
            });
        }
        catch (DownloadRestartRequiredException ex) { return new { restartRequired = true, error = ex.Message }; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return new { paused = true }; }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshConnectionException or Renci.SshNet.Common.SshOperationTimeoutException or ObjectDisposedException)
        {
            await Task.Run(() => remote.ResetFileClient(op == "list"));
            throw;
        }
        finally
        {
            if (op == "download") downloads.Remove(id);
            if (op == "upload") uploads.Remove(id);
            if (locked) operationLock.Release();
            completion.TrySetResult();
        }
    }
}
