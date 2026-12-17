using System.Windows;

namespace ProjectProgress;

public partial class App : Application
{
#if QA_RENDER
    protected override async void OnStartup(StartupEventArgs e)
#else
    protected override void OnStartup(StartupEventArgs e)
#endif
    {
        base.OnStartup(e);
#if QA_RENDER
        if (e.Args.Length == 3 && e.Args[0] == "--render-qa")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await PreviewHarness.Run(e.Args[1], e.Args[2]); Shutdown(0); }
            catch (Exception ex)
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(e.Args[2], "qa-error.txt"), ex.ToString());
                Shutdown(1);
            }
            return;
        }
#endif
#if QA_UPDATER
        if (e.Args.Length == 2 && e.Args[0] == "--update-qa")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var desk = new Desk(ViewSettings.Default, System.IO.Path.Combine(e.Args[1], "view.json"));
            MainWindow = desk;
            desk.Show();
            desk.BeginReleaseCheck(async (_, cancellation) => { await Task.Delay(30, cancellation); return "v9.0.0"; });
            var verify = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            verify.Tick += (_, _) =>
            {
                verify.Stop();
                var b = (System.Windows.Controls.Button)desk.FindName("UpdateControl");
                bool ok = b.Visibility == Visibility.Visible && Equals(b.Content, "Update v9.0.0");
                System.IO.File.WriteAllText(System.IO.Path.Combine(e.Args[1], "startup-update-qa.txt"), ok ? "PASS synthetic startup notification" : "FAIL startup notification");
                Shutdown(ok ? 0 : 1);
            };
            verify.Start();
            return;
        }
#endif
        string path = SettingsStore.DefaultPath;
        var settings = SettingsStore.Load(path);
        if (e.Args.Length == 2 && e.Args[0] == "--theme" && int.TryParse(e.Args[1], out int theme) && theme is >= 1 and <= 5)
            settings = settings with { Theme = theme };
        var window = new Desk(settings, path);
        MainWindow = window;
        window.Show(); window.BeginReleaseCheck();
    }
}