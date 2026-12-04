using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Mist.Terminal;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int code = 0;
        app.Startup += async (_, _) =>
        {
            var owner = new Window { Left = -10000, Top = -10000, Width = 48, Height = 48, ShowActivated = false, ShowInTaskbar = false };
            owner.Show();
            try
            {
                foreach (var buttonName in new[] { "CancelButton", "AcceptButton", "DismissButton" })
                {
                    var result = ConfirmWindow.AskAsync(owner, "下载到此文件夹？", "small.txt", "下载", @"C:\test");
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var dialog = owner.OwnedWindows.OfType<ConfirmWindow>().Single();
                    ((Button)dialog.FindName(buttonName)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (await result != (buttonName == "AcceptButton") || dialog.IsVisible)
                        throw new InvalidOperationException("Drag confirmation did not finish.");
                }
                using var endSession = new CancellationTokenSource();
                var pending = ConfirmWindow.AskAsync(owner, "下载？", "small.txt", "下载", @"C:\test", endSession.Token);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                endSession.Cancel();
                if (await pending || owner.OwnedWindows.Count != 0) throw new Exception("Session cancellation left a window open.");
                if (args.Contains("--explorer")) await Task.Run(ExplorerViewCheck.Run);
                Console.WriteLine("PASS real WPF dispatcher remained responsive through cancel, accept, close and session cancellation.");
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); code = 1; }
            finally { owner.Close(); app.Shutdown(); }
        };
        app.Run();
        return code;
    }
}
