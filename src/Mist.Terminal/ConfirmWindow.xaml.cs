using System.Windows;
using System.Windows.Input;

namespace Mist.Terminal;

public partial class ConfirmWindow : Window
{
    private TaskCompletionSource<bool>? pending;
    private bool accepted;
    public ConfirmWindow(string title, string message, string accept = "确定", string? detail = null, bool confirmation = true)
    {
        InitializeComponent();
        Heading.Text = title; Message.Text = message; AcceptButton.Content = accept;
        if (!string.IsNullOrEmpty(detail)) { Detail.Text = detail; DetailPanel.Visibility = Visibility.Visible; }
        CancelButton.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => { if (confirmation) CancelButton.Focus(); else AcceptButton.Focus(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Finish(false); } };
    }
    public static bool Ask(Window owner, string title, string message, string accept = "确定", string? detail = null, bool confirmation = true)
    {
        var dialog = new ConfirmWindow(title, message, accept, detail, confirmation) { Owner = owner };
        return dialog.ShowDialog() == true;
    }
    public static async Task<bool> AskAsync(Window owner, string title, string message, string accept, string detail, CancellationToken token = default)
    {
        // Let the WebView input callback return before opening a separate, nonblocking window.
        await System.Windows.Threading.Dispatcher.Yield();
        if (token.IsCancellationRequested || !owner.IsVisible) return false;
        var dialog = new ConfirmWindow(title, message, accept, detail) { Owner = owner };
        var result = dialog.pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.CancelButton.IsCancel = false;
        dialog.Closed += (_, _) => result.TrySetResult(dialog.accepted);
        using var registration = token.Register(() => dialog.Dispatcher.BeginInvoke(() =>
        {
            if (dialog.IsVisible) dialog.Finish(false);
        }));
        dialog.Show();
        return await result.Task;
    }
    private void Finish(bool value)
    {
        if (pending == null) { DialogResult = value; return; }
        accepted = value;
        Close();
    }
    private void AcceptClick(object sender, RoutedEventArgs e) => Finish(true);
    private void DismissClick(object sender, RoutedEventArgs e) => Finish(false);
    private void HeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBlock or System.Windows.Controls.Image) DragMove();
    }
}
