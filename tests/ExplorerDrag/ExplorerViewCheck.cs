using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Mist.Terminal;

internal static class ExplorerViewCheck
{
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
    // Test hit detection in an actual Explorer view without injecting mouse or keyboard input.
    internal static async Task Run()
    {
        var parent = Directory.CreateTempSubdirectory("terminal-drop-view-");
        var child = parent.CreateSubdirectory("drop-here");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        dynamic? window = null;
        try
        {
            shell.Explore(parent.FullName);
            for (int i=0; window == null && i<50; i++)
            {
                await Task.Delay(150);
                foreach (var w in shell.Windows())
                {
                    dynamic candidate = w;
                    if (ShowsFolder(candidate, parent.FullName)) { window = candidate; break; }
                }
            }
            if (window == null) throw new Exception("Test Explorer window did not open.");
            nint testWindow = (nint)(long)window.HWND;
            SetWindowPos(testWindow,-1,35,35,720,520,0x10);
            var root = AutomationElement.FromHandle(testWindow);
            var condition = new AndCondition(new PropertyCondition(AutomationElement.NameProperty, child.Name),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
            AutomationElement? item = null;
            for (int i=0; item == null && i<30; i++)
            {
                item = root.FindFirst(TreeScope.Descendants, condition);
                if (item == null) await Task.Delay(100);
            }
            if (item == null) throw new Exception("Test folder item was absent.");
            var rect=item.Current.BoundingRectangle;
            var pt=new System.Windows.Point(rect.Left+10, rect.Top+rect.Height/2);
            var location = await ExplorerDrag.DestinationAtAsync(new((int)pt.X, (int)pt.Y), default);
            if (!string.Equals(location, child.FullName, StringComparison.OrdinalIgnoreCase))
                throw new Exception("Folder icon resolved to " + (location ?? "<none>"));
            var list = TreeWalker.ControlViewWalker.GetParent(item);
            var area = list.Current.BoundingRectangle;
            location = await ExplorerDrag.DestinationAtAsync(new((int)(area.Left+area.Width/2), (int)(area.Bottom-20)), default);
            if (!string.Equals(location, parent.FullName, StringComparison.OrdinalIgnoreCase))
                throw new Exception("Folder background resolved to " + (location ?? "<none>"));
            Console.WriteLine("PASS Explorer folder icon and background resolved to their exact destinations.");
        }
        finally
        {
            if (window is object view && ShowsFolder(view, parent.FullName)) ((dynamic)view).Quit();
            child.Delete(); parent.Delete();
        }
    }

    private static bool ShowsFolder(dynamic window, string folder)
    {
        try { return string.Equals((string?)window.Document.Folder.Self.Path, folder, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is MissingMemberException or COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
    }
}
