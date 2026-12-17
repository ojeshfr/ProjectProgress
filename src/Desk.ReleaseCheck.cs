using System.Diagnostics;
using System.Windows;
namespace ProjectProgress;
public partial class Desk
{
    internal async void BeginReleaseCheck(Func<string, CancellationToken, Task<string?>>? checker = null)
    {
        using var closing = new CancellationTokenSource();
        void Stop(object? sender, EventArgs args) => closing.Cancel();
        Closed += Stop;
        try
        {
            var assembly = typeof(Desk).Assembly.GetName().Version;
            if (assembly is null) return;
            string? tag = await (checker ?? ReleaseCheck.GetAsync)(assembly.ToString(3), closing.Token);
            if (tag is not null && !closing.IsCancellationRequested)
            {
                UpdateControl.Content = $"Update {tag}";
                UpdateControl.ToolTip = "Open the official release page in your browser. Nothing installs automatically.";
                UpdateControl.Visibility = Visibility.Visible;
            }
        }
        finally { Closed -= Stop; }
    }

    private void OpenReleasePage(object sender, RoutedEventArgs args)
    {
        try { Process.Start(new ProcessStartInfo(ReleaseCheck.Releases) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, ReleaseCheck.Releases, "Official release page");
        }
    }
}