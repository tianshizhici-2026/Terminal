using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace Mist.Terminal;

// Resolve the release position before bringing Terminal forward for confirmation.
internal static class ExplorerDrag
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(int X, int Y);

    internal static async Task<string?> DestinationAsync(CancellationToken token)
    {
        while (GetAsyncKeyState(1) < 0)
        {
            if (GetAsyncKeyState(0x1B) < 0) return null;
            await Task.Delay(16, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (GetAsyncKeyState(0x1B) < 0 || !GetPhysicalCursorPos(out var point)) return null;
        return await DestinationAtAsync(point, token).ConfigureAwait(false);
    }

    internal static async Task<string?> DestinationAtAsync(Point point, CancellationToken token)
    {
        var window = WindowFromPhysicalPoint(point);
        var root = GetAncestor(window, 2); // GA_ROOT
        string kind = ClassName(root);
        if (kind is not ("CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW")) return null;

        // Shell extensions (including network folders) can respond slowly. Never call them on the UI thread.
        var lookup = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { lookup.TrySetResult(Resolve(point, window, root, kind)); }
            catch (Exception ex) { lookup.TrySetException(ex); }
        }) { IsBackground = true, Name = "Explorer drop location" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { return await lookup.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); }
        catch (TimeoutException) { throw new IOException("资源管理器未响应，请使用下载按钮选择位置。"); }
    }

    private static string? Resolve(Point point, nint window, nint root, string kind)
    {
        nint view = window;
        while (view != 0 && ClassName(view) != "SHELLDLL_DefView") view = GetParent(view);
        bool desktop = kind is "Progman" or "WorkerW";
        if (view == 0) return desktop ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : null;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        try
        {
            if (desktop)
                return FolderAtPoint(shell.NameSpace(0), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), point, root);
            dynamic windows = shell.Windows();
            try
            {
                foreach (dynamic browser in windows)
                {
                    if (browser == null) continue;
                    try
                    {
                        if ((nint)(long)browser.HWND != root || !ContainsView((object)browser, view)) continue;
                        dynamic folder = browser.Document.Folder;
                        return FolderAtPoint(folder, (string)folder.Self.Path, point, root);
                    }
                    catch (Exception ex) when (ex is COMException or MissingMemberException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { continue; }
                    finally { Marshal.ReleaseComObject((object)browser); }
                }
            }
            finally { Marshal.ReleaseComObject((object)windows); }
            throw new IOException("无法确定拖放目录，请使用下载按钮选择位置。");
        }
        catch (COMException ex) { throw new IOException("无法读取拖放位置，请使用下载按钮选择位置。", ex); }
        finally { Marshal.ReleaseComObject((object)shell); }
    }

    // Explorer tabs can share a top-level HWND. Match the tab's actual Shell view.
    private static bool ContainsView(object browser, nint view)
    {
        var provider = (IShellServiceProvider)browser;
        Guid service = new("4C96BE40-915C-11CF-99D3-00AA004AE837"); // SID_STopLevelBrowser
        Guid browserId = new("000214E2-0000-0000-C000-000000000046"); // IShellBrowser
        if (provider.QueryService(ref service, ref browserId, out var shellBrowser) < 0) return false;
        try
        {
            if (shellBrowser.QueryActiveShellView(out var active) < 0) return false;
            try { return active.GetWindow(out var hwnd) == 0 && (hwnd == view || IsChild(hwnd, view) || IsChild(view, hwnd)); }
            finally { Marshal.ReleaseComObject(active); }
        }
        finally { Marshal.ReleaseComObject(shellBrowser); }
    }

    private static string? FolderAtPoint(dynamic folder, string parent, Point point, nint root)
    {
        if (GetAncestor(WindowFromPhysicalPoint(point), 2) != root) return null;
        var element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
        for (; element != null; element = TreeWalker.RawViewWalker.GetParent(element))
        {
            var current = element.Current;
            if (current.ControlType == ControlType.ListItem || current.ControlType == ControlType.DataItem)
            {
                dynamic? item = folder.ParseName(current.Name);
                if (item == null) throw new IOException("无法确定指向的项目，请拖到文件夹空白处。");
                string path = (string)item.Path;
                if ((bool)item.IsLink) path = (string)item.GetLink.Target.Path;
                if (Directory.Exists(path)) return path;
                if (!File.Exists(path)) return null;
                break;
            }
            if (current.ControlType == ControlType.List || current.ControlType == ControlType.DataGrid ||
                current.NativeWindowHandle == root.ToInt64()) break;
        }
        return Directory.Exists(parent) ? parent : null;
    }

    private static string ClassName(nint window)
    {
        var text = new StringBuilder(128);
        GetClassName(window, text, text.Capacity);
        return text.ToString();
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, out IShellBrowser browser);
    }
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(); void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB(); void RemoveMenusSB();
        void SetStatusTextSB(); void EnableModelessSB(); void TranslateAcceleratorSB(); void BrowseObject(); void GetViewStateStream();
        void GetControlWindow(); void SendControlMsgSB();
        [PreserveSig] int QueryActiveShellView(out IShellView view);
    }
    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView { [PreserveSig] int GetWindow(out nint hwnd); }
    [DllImport("user32")] private static extern bool GetPhysicalCursorPos(out Point point);
    [DllImport("user32")] private static extern nint WindowFromPhysicalPoint(Point point);
    [DllImport("user32")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int max);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
}
