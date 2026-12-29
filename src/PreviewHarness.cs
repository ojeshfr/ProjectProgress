#if QA_RENDER
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ProjectProgress;

internal static class PreviewHarness
{
    internal static async Task Run(string project, string output)
    {
        Directory.CreateDirectory(output);
        if (MotionPolicy.Allows(false, false) || MotionPolicy.Allows(true, true) || !MotionPolicy.Allows(true, false))
            throw new InvalidOperationException("Accessibility policy failed.");
        var data = await DataBridge.SnapshotAsync(project);
        if (data.Milestones.Length != 10 || data.Milestones.Count(m => m.Verified) != 4)
            throw new InvalidOperationException("Unexpected synthetic fixture.");
        string preferences = Path.Combine(output, "preferences-test.json");
        if (!SettingsStore.Save(preferences, ViewSettings.Default)) throw new IOException("Could not initialize QA preferences.");
        CheckPartialData(data, Path.Combine(output, "preferences-partial.json"));
        CheckRecordedStatus(data, output);
        await CheckLedgerReplacement(data, output);
        await CheckCopySummary(data, output);
        await CheckLedgerRetry(output);
        await CheckLedgerRetryTimer(output);
        await CheckRejectedLedger(data, output);
        await CheckProjectLedgerSwitch(output);
        await CheckActionableChecks(data, output);
        await CheckRecovery(output);
        await CheckRetryLifecycle(output);
        await CheckProjectPolling(output);
        await CheckReadStateRace(output);
        var desk = new Desk(ViewSettings.Default, preferences);
        desk.SetSnapshot(data); desk.SelectRow(3);
        Save(Capture(desk), Path.Combine(output, "provenance.png"));
        if (desk.FindName("ProgressSource") is not TextBlock source || source.Text != data.Source || source.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Successful snapshot provenance is not visible.");
        desk.SetSnapshot(data with { Source = "Synthetic updated source" });
        if (source.Text != "Synthetic updated source") throw new InvalidOperationException("Updated provenance was not refreshed.");
        desk.SetSnapshot(data with { Milestones = Array.Empty<Milestone>(), Source = "Synthetic empty state" });
        if (source.Visibility != Visibility.Collapsed || source.Text != "") throw new InvalidOperationException("Old provenance remained in an empty state.");
        desk.SetSnapshot(data); desk.SelectRow(3);
        Capture(desk);
        var reordered = data with { Milestones = data.Milestones.Reverse().ToArray() };
        desk.SetSnapshot(reordered);
        Save(Capture(desk), Path.Combine(output, "selection-reordered.png"));
        if (desk.SelectedMilestone != data.Milestones.Length - 1 - 3)
            throw new InvalidOperationException("Refresh selected a different milestone after reordering.");
        desk.SetSnapshot(data);
        if (desk.SelectedMilestone != 3) throw new InvalidOperationException("Selection did not follow the original milestone.");
        var duplicate = data.Milestones.ToArray();
        duplicate[2] = duplicate[3];
        desk.SetSnapshot(data with { Milestones = duplicate });
        if (desk.SelectedMilestone != -1) throw new InvalidOperationException("Ambiguous selection was retained.");
        desk.SetSnapshot(data); desk.SelectRow(3);

        var themes = (StackPanel)desk.FindName("ThemeChoices");
        var layouts = (StackPanel)desk.FindName("LayoutChoices");
        MotionPolicy.TestEnabled = false;
        for (int t = 0; t < 5; t++)
        {
            ((RadioButton)themes.Children[t]).IsChecked = true;
            for (int l = 0; l < 5; l++)
            {
                ((RadioButton)layouts.Children[l]).IsChecked = true;
                var state = SettingsStore.Load(preferences);
                if (state.Theme != t + 1 || (int)state.Layout != l + 1 || desk.HasMotion)
                    throw new InvalidOperationException($"Combination {t + 1}/{l + 1} failed.");
            }
        }
        ((RadioButton)themes.Children[0]).IsChecked = true;
        ((RadioButton)layouts.Children[0]).IsChecked = true;
        desk.FinishMotion(); Capture(desk);
        MotionPolicy.TestEnabled = true;
        ((RadioButton)themes.Children[3]).IsChecked = true;
        if (!desk.HasMotion) throw new InvalidOperationException("Fold did not start.");
        var themeClip = new List<RenderTargetBitmap>();
        var angles = new List<double>();
        for (int i = 0; i < 19; i++)
        {
            desk.SeekMotion(i / 18.0); angles.Add(desk.FoldAngle); themeClip.Add(Capture(desk));
        }

        if (angles[0] > 1 || angles[9] < 35 || angles[18] < 85)
            throw new InvalidOperationException($"Fold angles: {angles[0]}, {angles[9]}, {angles[18]}.");
        ((RadioButton)themes.Children[2]).IsChecked = true;
        desk.SeekMotion(0);
        if (!desk.HasMotion || desk.FoldAngle > 1) throw new InvalidOperationException("Rapid fold did not restart.");
        ((RadioButton)layouts.Children[2]).IsChecked = true;
        desk.FinishMotion(); Capture(desk);
        ((RadioButton)layouts.Children[4]).IsChecked = true;
        if (!desk.HasMotion) throw new InvalidOperationException("Layout reflow did not start.");
        var layoutClip = new List<RenderTargetBitmap>();
        var distances = new List<double>();
        for (int i = 0; i < 19; i++)
        {
            desk.SeekMotion(i / 18.0); distances.Add(desk.LayoutDistance); layoutClip.Add(Capture(desk));
        }
        Save(layoutClip[0], Path.Combine(output, "layout-start.png")); Save(layoutClip[9], Path.Combine(output, "layout-mid.png"));
        if (distances[0] < 10 || distances[18] > distances[0] * .02)
            throw new InvalidOperationException("Layout travel did not settle.");
        ((RadioButton)layouts.Children[4]).IsChecked = true;
        ((RadioButton)layouts.Children[3]).IsChecked = true;
        ((RadioButton)themes.Children[1]).IsChecked = true;
        ((RadioButton)layouts.Children[1]).IsChecked = true;
        await Task.Delay(900);
        bool completed = !desk.HasMotion;
        if (!completed) throw new InvalidOperationException("Motion failed to clean up after completion.");
        desk.SetSwitcher(true, focus: false);
        for (int t = 0; t < 5; t++)
        {
            for (int l = 0; l < 5; l++)
            {
                ((RadioButton)themes.Children[t]).IsChecked = true;
                ((RadioButton)layouts.Children[l]).IsChecked = true;
                var state = SettingsStore.Load(preferences);
                if (state.Theme != t + 1 || (int)state.Layout != l + 1 || desk.SelectedMilestone != 3)
                    throw new InvalidOperationException("Motion-enabled combination lost selection or preferences.");
                desk.FinishMotion(); Capture(desk);
            }
        }
        if (themes.Children.OfType<RadioButton>().Any(b => !b.Focusable) || layouts.Children.OfType<RadioButton>().Any(b => !b.Focusable))
            throw new InvalidOperationException("A switcher is not focusable.");
        desk.SetSwitcher(false, focus: false);
        SaveClip(themeClip, Path.Combine(output, "theme-fold.gif"), 440);
        SaveClip(layoutClip, Path.Combine(output, "layout-reflow.gif"), 460);
        Save(Sheet(themeClip.Where((_, i) => i is 0 or 4 or 9 or 14 or 18).ToArray(),
                   layoutClip.Where((_, i) => i is 0 or 4 or 9 or 14 or 18).ToArray()), Path.Combine(output, "motion-filmstrip.png"));
        var saved = SettingsStore.Load(preferences);
        File.WriteAllText(Path.Combine(output, "qa-result.txt"),
            $"PASS: 25 saved combinations with motion bypassed and enabled, selected milestone preserved, 3D fold angle, curved milestone flights, rapid switches, accessibility policy, natural cleanup. " +
            $"OS ClientAreaAnimation={SystemParameters.ClientAreaAnimation}, HighContrast={SystemParameters.HighContrast}. " +
            $"QA forced motion for evidence. Last saved={saved.Theme}/{saved.Layout}.");
        MotionPolicy.TestEnabled = null; desk.Close();
    }
    private static async Task CheckRecovery(string output)
    {
        string root = Path.Combine(output, "recovery-fixture");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "PROGRESS.md"), "- [x] Sample\n");
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "recovery-settings.json"));
        int reads = 0;
        DateTime now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        desk.retryClockForQa = () => now;
        async Task<Snapshot> Reader(string path)
        {
            reads++;
            if (reads <= 2) throw new IOException("synthetic transient failure");
            return await DataBridge.SnapshotAsync(path);
        }
        try
        {
            await desk.OpenProjectForQa(root, Reader);
            Save(Capture(desk), Path.Combine(output, "recovery-before.png"));
            await desk.CheckProjectStampForQa();
            if (reads != 1) throw new InvalidOperationException("Retry ignored first backoff.");
            now = now.AddSeconds(5);
            await desk.CheckProjectStampForQa();
            if (reads != 2) throw new InvalidOperationException("First retry missing.");
            now = now.AddSeconds(5);
            await desk.CheckProjectStampForQa();
            if (reads != 2) throw new InvalidOperationException("Retry ignored second backoff.");
            now = now.AddSeconds(5);
            await desk.CheckProjectStampForQa();
            if (reads != 3) throw new InvalidOperationException("Recovery missing.");
            Save(Capture(desk), Path.Combine(output, "recovery-after.png"));
        }
        finally { desk.Close(); }
    }
    private static async Task CheckRetryLifecycle(string output)
    {
        void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
        string root = Path.Combine(output, "retry-lifecycle"), other = Path.Combine(output, "retry-other");
        Directory.CreateDirectory(root); Directory.CreateDirectory(other);
        string notes = Path.Combine(root, "PROGRESS.md");
        File.WriteAllText(notes, "- [ ] Original\n"); File.WriteAllText(Path.Combine(other, "PROGRESS.md"), "- [x] Other\n");
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "retry-lifecycle-settings.json"));
        DateTime now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        desk.retryClockForQa = () => now;
        int reads = 0; bool fail = true;
        TaskCompletionSource? gate = null, started = null;
        async Task<Snapshot> Reader(string path)
        {
            reads++;
            var captured = await DataBridge.SnapshotAsync(path);
            bool shouldFail = fail && path == root;
            var held = gate;
            if (held != null) { started!.SetResult(); await held.Task; }
            if (shouldFail) throw new IOException("synthetic failure");
            return captured;
        }
        bool closed = false;
        try
        {
            await desk.OpenProjectForQa(root, Reader);
            now = now.AddMinutes(5);
            await desk.PollProjectForQa(); Require(reads == 1, "Hidden retry polled.");
            desk.WindowStartupLocation = WindowStartupLocation.Manual; desk.Left = desk.Top = -32000;
            desk.ShowActivated = desk.ShowInTaskbar = false; desk.Show();
            await desk.PollProjectForQa(); Require(reads == 2, "Visible retry missing.");
            desk.WindowState = WindowState.Minimized; now = now.AddMinutes(5);
            await desk.PollProjectForQa(); Require(reads == 2, "Minimized retry polled.");
            desk.WindowState = WindowState.Normal;
            await desk.PollProjectForQa(); Require(reads == 3, "Restored retry missing.");
            // Failures 3-5 produce delays 20, 40, and capped 60 seconds.
            foreach (int seconds in new[]{20,40,60,60})
            {
                now = now.AddSeconds(seconds-1); await desk.PollProjectForQa();
                int before = reads; await desk.PollProjectForQa(); Require(reads == before, "Backoff polled early.");
                now = now.AddSeconds(1); await desk.PollProjectForQa(); Require(reads == before+1, "Backoff deadline missed.");
            }
            // A changed note bypasses the delay.
            File.AppendAllText(notes, "- [ ] Changed\n"); int prior = reads;
            await desk.PollProjectForQa(); Require(reads == prior+1, "Changed notes did not reset retry.");
            // Manual refresh supersedes an in-flight automatic read, whose late failure must not replace success.
            now = now.AddSeconds(5); gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            var pending = desk.PollProjectForQa(); await started.Task;
            await desk.PollProjectForQa(); Require(reads == prior+2, "Overlapping automatic retry.");
            var held = gate; gate = null; fail = false;
            await desk.ManualProjectForQa(); held.SetResult(); await pending;
            Require(((TextBlock)desk.FindName("ProgressCaption")).Text.StartsWith("0 of 2"), "Stale failure replaced manual refresh.");
            // A late successful result cannot replace a newly selected project.
            File.AppendAllText(notes, "- [ ] Another\n"); gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            pending = desk.CheckProjectStampForQa(); await started.Task; held = gate; gate = null;
            await desk.OpenProjectForQa(other, Reader); held.SetResult(); await pending;
            Require(((TextBlock)desk.FindName("ProgressCaption")).Text.StartsWith("1 of 1"), "Stale success replaced switched project.");
            desk.Close(); closed = true;
            now = now.AddMinutes(5); int atClose = reads;
            await desk.PollProjectForQa(); Require(reads == atClose && !desk.ProjectPollingForQa, "Closed window polled.");
        }
        finally { if (!closed) desk.Close(); }
    }

    private static void CheckRecordedStatus(Snapshot data, string output)
    {
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "status-settings.json"));
        try
        {
            var rows = new[] {
                new Milestone("A", "Synthetic completion", "Done", "", true),
                new Milestone("B", "Synthetic verification", "Verified locally", "", true)
            };
            desk.SetSnapshot(data with { Milestones = rows });
            var layouts = (StackPanel)desk.FindName("LayoutChoices");
            for (int i = 0; i < 5; i++)
            {
                ((RadioButton)layouts.Children[i]).IsChecked = true;
                desk.FinishMotion(); Capture(desk);
                var names = new List<string>();
                void Visit(DependencyObject d)
                {
                    if (d is Button b) names.Add(System.Windows.Automation.AutomationProperties.GetName(b));
                    for (int j = 0; j < VisualTreeHelper.GetChildrenCount(d); j++) Visit(VisualTreeHelper.GetChild(d, j));
                }
                Visit((DependencyObject)desk.Content);
                if (!names.Any(n => n.Contains("Synthetic completion") && n.Contains("Done")) ||
                    !names.Any(n => n.Contains("Synthetic verification") && n.Contains("Verified locally")))
                    throw new InvalidOperationException($"Recorded status was changed in layout {i + 1}.");
            }
        }
        finally { desk.Close(); }
    }
    private static async Task CheckProjectLedgerSwitch(string output)
    {
        string first = Path.Combine(output, "switch-a"), second = Path.Combine(output, "switch-b");
        Directory.CreateDirectory(first); Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(first, "PROGRESS.md"), "- [x] Project A\n");
        File.WriteAllText(Path.Combine(second, "PROGRESS.md"), "- [ ] Project B\n");
        string ledger = Path.Combine(AppContext.BaseDirectory, "status", "ledger-race.tsv");
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "switch-settings.json"));
        ((Border)desk.FindName("ChecksPanel")).Visibility = Visibility.Visible;
        try
        {
            await desk.OpenProjectForQa(first, DataBridge.SnapshotAsync);
            await desk.LoadChecksForQa(ledger, DataBridge.ChecksAsync);
            await desk.OpenProjectForQa(first, DataBridge.SnapshotAsync);
            if (!CheckDetailText(desk).Contains("Synthetic replacement check"))
                throw new InvalidOperationException("Reopening the same project cleared checks.");
            var gate = new TaskCompletionSource();
            var started = new TaskCompletionSource();
            var pending = desk.LoadChecksForQa(ledger, async path =>
            {
                var result = await DataBridge.ChecksAsync(path);
                started.SetResult(); await gate.Task; return result;
            });
            await started.Task;
            await desk.OpenProjectForQa(second, DataBridge.SnapshotAsync);
            gate.SetResult(); await pending;
            Save(Capture(desk), Path.Combine(output, "checks-project-switch.png"));
            var text = (TextBlock)desk.FindName("ChecksText");
            if (text.Text != "No checks ledger configured." || !CheckDetailsEmpty(desk))
                throw new InvalidOperationException("Previous project's checks remained after switching projects.");
        }
        finally { desk.Close(); }
    }
    private static async Task CheckRejectedLedger(Snapshot data, string output)
    {
        string selected = Path.Combine(AppContext.BaseDirectory, "status", "ledger-race.tsv");
        string rejected = Path.Combine(output, "outside.tsv");
        File.WriteAllText(rejected, "fixture");
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "ledger-reject-settings.json"));
        ((Border)desk.FindName("ChecksPanel")).Visibility = Visibility.Visible;
        try
        {
            desk.SetSnapshot(data);
            await desk.LoadChecksForQa(selected, DataBridge.ChecksAsync);
            await desk.SelectLedgerForQa(rejected);
            Save(Capture(desk), Path.Combine(output, "ledger-rejection.png"));
            string text = ((TextBlock)desk.FindName("ChecksText")).Text;
            if (!text.Contains("Previous ledger remains selected") || !CheckDetailsEmpty(desk))
                throw new InvalidOperationException("Rejected ledger did not disclose previous selection or clear details.");
            await desk.CheckLedgerStampForQa();
            if (!((TextBlock)desk.FindName("ChecksText")).Text.Contains("Previous ledger remains selected"))
                throw new InvalidOperationException("Unchanged old ledger cleared rejection notice.");
            var gate = new TaskCompletionSource();
            var started = new TaskCompletionSource();
            var pending = desk.LoadChecksForQa(selected, async path =>
            {
                var result = await DataBridge.ChecksAsync(path);
                started.SetResult(); await gate.Task; return result;
            });
            await started.Task;
            await desk.SelectLedgerForQa(rejected);
            gate.SetResult(); await pending;
            if (!((TextBlock)desk.FindName("ChecksText")).Text.Contains("Previous ledger remains selected") || !CheckDetailsEmpty(desk))
                throw new InvalidOperationException("A stale ledger read hid the rejection notice or republished old details.");
        }
        finally { desk.Close(); }
    }
    private static async Task CheckLedgerRetry(string output)
    {
        string ledger = Path.Combine(AppContext.BaseDirectory, "status", "ledger-race.tsv");
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "ledger-retry-settings.json"));
        ((Border)desk.FindName("ChecksPanel")).Visibility = Visibility.Visible;
        int reads = 0;
        async Task<ChecksResult> Reader(string path)
        {
            reads++;
            if (reads == 2 || reads == 3) throw new IOException("Synthetic transient failure");
            return await DataBridge.ChecksAsync(path);
        }
        try
        {
            await desk.LoadChecksForQa(ledger, Reader);
            await desk.ReloadChecksForQa();
            if (!((TextBlock)desk.FindName("ChecksText")).Text.StartsWith("Checks unavailable.") || !CheckDetailsEmpty(desk))
                throw new InvalidOperationException("Synthetic read failure was not shown or details were retained.");
            Save(Capture(desk), Path.Combine(output, "ledger-retry-unavailable.png"));
            await desk.CheckLedgerStampForQa();
            if (reads != 3 || !((TextBlock)desk.FindName("ChecksText")).Text.StartsWith("Checks unavailable."))
                throw new InvalidOperationException("Unchanged ledger did not retry after transient failure.");
            await desk.CheckLedgerStampForQa();
            if (reads != 4 || !CheckDetailText(desk).Contains("Synthetic replacement check"))
                throw new InvalidOperationException("Unchanged ledger did not recover after repeated failure.");
            Save(Capture(desk), Path.Combine(output, "ledger-retry-recovered.png"));
            await desk.CheckLedgerStampForQa();
            if (reads != 4) throw new InvalidOperationException("Recovered ledger was read unnecessarily.");
        }
        finally { desk.Close(); }
    }

    private static async Task CheckLedgerRetryTimer(string output)
    {
        string ledger = Path.Combine(AppContext.BaseDirectory, "status", "ledger-race.tsv");
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "ledger-timer-settings.json"));
        int reads = 0;
        async Task<ChecksResult> Reader(string path)
        {
            reads++;
            if (reads <= 2) throw new IOException("Synthetic transient failure");
            return await DataBridge.ChecksAsync(path);
        }
        try
        {
            await desk.LoadChecksForQa(ledger, Reader);
            desk.WindowStartupLocation = WindowStartupLocation.Manual;
            desk.Left = desk.Top = -32000; desk.ShowActivated = desk.ShowInTaskbar = false;
            desk.Show();
            await Task.Delay(10000);
            if (reads != 1) throw new InvalidOperationException("Ledger retried before the 20-second interval.");
            await Task.Delay(12500);
            if (reads != 2) throw new InvalidOperationException("First timer retry was missing or repeated.");
            await Task.Delay(20500);
            if (reads != 3 || !CheckDetailText(desk).Contains("Synthetic replacement check"))
                throw new InvalidOperationException("Timer did not recover on the second tick.");
            File.WriteAllText(Path.Combine(output, "ledger-retry-timer.txt"), $"PASS: {reads} reads over 43 seconds.");
        }
        finally { desk.Close(); }
    }

    private static async Task CheckCopySummary(Snapshot data, string output)
    {
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "copy-settings.json"));
        var button = (Button)desk.FindName("CopySummaryControl");
        var feedback = (TextBlock)desk.FindName("CopySummaryFeedback");
        var texts = new List<string>();
        void Click() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Assert(bool success, string message)
        {
            if (!success) throw new InvalidOperationException(message);
        }

        try
        {
            desk.SummaryWriterForQa = texts.Add;
            desk.SetSnapshot(data with { Title = "PRIVATE NAME", Source = "PRIVATE PATH" });
            Assert(texts.Count == 0, "Loading milestones wrote to the clipboard.");
            Click();
            Assert(texts.Single() == "Project progress\r\nMilestones: 4 of 10 recorded complete.", "Complete summary differed.");
            desk.SetSnapshot(data with { Truncated = true });
            Click();
            Assert(texts.Last().Contains("overall progress unknown") && !texts.Last().Contains('%'), "Partial summary overstated progress.");
            desk.SetSnapshot(data with { Milestones = Array.Empty<Milestone>() });
            Click();
            Assert(texts.Last().EndsWith("progress unknown."), "Empty summary overstated progress.");
            desk.SetSnapshot(data);
            string ledger = Path.Combine(AppContext.BaseDirectory, "status", "ledger-race.tsv");
            int count = texts.Count;
            await desk.LoadChecksForQa(ledger, DataBridge.ChecksAsync);
            await desk.CheckLedgerStampForQa();
            Assert(texts.Count == count, "Reading checks wrote to the clipboard.");
            Click();
            Assert(texts.Last().Contains("Checks: 1 of 1 verified, 0 active, 0 planned.") &&
                !texts.Last().Contains("Synthetic replacement check"), "Combined summary exposed check text or miscounted.");
            await desk.SelectLedgerForQa(Path.Combine(output, "missing.tsv"));
            Click();
            Assert(texts.Last().Contains("Previous ledger remains selected") && !texts.Last().Contains("checks verified"), "Rejected ledger was presented as current.");
            await desk.LoadChecksForQa(ledger, _ => throw new IOException("PRIVATE PATH"));
            Click();
            Assert(texts.Last().EndsWith("Checks: unavailable."), "Unavailable checks were not marked.");
            desk.ClearChecksForQa();
            desk.SummaryWriterForQa = _ => throw new System.Runtime.InteropServices.COMException();
            Click();
            Assert(feedback.Text.StartsWith("Clipboard unavailable"), "Clipboard failure was not handled.");
            desk.SummaryWriterForQa = texts.Add;
            Click();
            Assert(feedback.Text == "Summary copied." && !texts.Last().Contains("Checks:"), "Copy did not recover.");
            Assert(texts.All(t => !t.Contains("PRIVATE")), "Private text leaked.");
            desk.ApplyWidth(500);
            Save(Capture(desk, 500, 425), Path.Combine(output, "copy-summary-compact.png"));
            Assert(button.Focusable && button.ActualWidth >= button.DesiredSize.Width, "Compact copy button is clipped or inaccessible.");
        }
        finally { desk.Close(); }
    }

    private static async Task CheckLedgerReplacement(Snapshot data, string output)
    {
        string status = Path.Combine(AppContext.BaseDirectory, "status");
        Directory.CreateDirectory(status);
        string ledger = Path.Combine(status, "ledger-race.tsv");
        string replacement = Path.Combine(status, "ledger-race-new.tsv");
        static string Ledger(string title, string date) =>
            $"PROJECTPROGRESS-CHECKS\t1\t{date}\n" +
            $"demo.a\tM0\t{title}\tverified\treports/check.txt\t{date}\n";
        var oldStamp = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
        var newStamp = oldStamp.AddMinutes(1);
        File.WriteAllText(ledger, Ledger("Synthetic original check", "2026-01-02T10:00:00Z"));
        File.SetLastWriteTimeUtc(ledger, oldStamp);
        File.WriteAllText(replacement, Ledger("Synthetic replacement check", "2026-01-02T10:01:00Z"));
        File.SetLastWriteTimeUtc(replacement, newStamp);
        if (File.GetLastWriteTimeUtc(ledger) == File.GetLastWriteTimeUtc(replacement))
            throw new InvalidOperationException("Ledger QA stamps are not distinct.");

        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "preferences-race.json"));
        desk.SetSnapshot(data with { Milestones = data.Milestones.Take(2).ToArray() });
        ((Border)desk.FindName("ChecksPanel")).Visibility = Visibility.Visible;
        int reads = 0;
        try
        {
            // Read with the real helper, then replace before returning its old result.
            // This makes the asynchronous read/replacement race deterministic.
            await desk.LoadChecksForQa(ledger, async path =>
            {
                var result = await DataBridge.ChecksAsync(path);
                if (++reads == 1) File.Move(replacement, ledger, overwrite: true);
                return result;
            });
            var text = (TextBlock)desk.FindName("ChecksText");
            if (!CheckDetailText(desk).Contains("Synthetic original check"))
                throw new InvalidOperationException("Ledger QA did not read the original record.");
            if (File.GetLastWriteTimeUtc(ledger) != newStamp)
                throw new InvalidOperationException("Ledger QA did not install the replacement.");
            await desk.CheckLedgerStampForQa();
            Save(Capture(desk), Path.Combine(output, "checks-ledger-race.png"));
            string details = CheckDetailText(desk);
            File.WriteAllText(Path.Combine(output, "checks-ledger-race.txt"), $"Reads={reads}; {text.Text}\n{details}");
            if (reads != 2 || !details.Contains("Synthetic replacement check") ||
                details.Contains("Synthetic original check"))
                throw new InvalidOperationException("Changed ledger was incorrectly marked as read; the next poll skipped the replacement.");
            await desk.CheckLedgerStampForQa();
            if (reads != 2) throw new InvalidOperationException("Unchanged ledger triggered an unnecessary read.");
        }
        finally { desk.Close(); }
    }

    private static string CheckDetailText(Desk desk)
    {
        static IEnumerable<string> Read(Panel panel) => panel.Children.OfType<FrameworkElement>().SelectMany(e =>
            e is TextBlock text ? new[] { text.Text } : e is Panel child ? Read(child) : Enumerable.Empty<string>());
        return string.Join("\n", Read((StackPanel)desk.FindName("ChecksDetails")));
    }

    private static bool CheckDetailsEmpty(Desk desk) =>
        ((StackPanel)desk.FindName("ChecksDetails")).Children.Count == 0 &&
        ((ScrollViewer)desk.FindName("ChecksDetailScroll")).Visibility == Visibility.Collapsed;

    private static async Task CheckActionableChecks(Snapshot data, string output)
    {
        string ledger = Path.Combine(AppContext.BaseDirectory, "status", "actionable-checks.tsv");
        const string updated = "2026-01-02T12:00:00Z";
        File.WriteAllText(ledger, $"PROJECTPROGRESS-CHECKS\t1\t{updated}\n" +
            "sample.win\tM4\tWindows proof\tverified\treports/win.log\t2026-01-02T11:01:00Z\n" +
            "sample.device\tM4\tReview device\tactive\t\t\n" +
            "sample.store\tM6\tConfirm storage\tplanned\t\t\n" +
            "sample.invalid\tM6\tRejected evidence\tverified\t../never-open.log\t2026-01-02T11:02:00Z\n");
        var desk = new Desk(ViewSettings.Default, Path.Combine(output, "actionable-settings.json"));
        ((Border)desk.FindName("ChecksPanel")).Visibility = Visibility.Visible;
        try
        {
            desk.SetSnapshot(data with { Milestones = data.Milestones.Take(1).ToArray() });
            desk.SelectRow(0);
            await desk.LoadChecksForQa(ledger, DataBridge.ChecksAsync);
            var summary = (TextBlock)desk.FindName("ChecksText");
            string detail = CheckDetailText(desk);
            if (summary.Text != $"1 of 4 checks verified · 1 active · 2 planned\nUpdated {updated}" ||
                detail != "M4\nActive · Review device\nVerified · Windows proof\nreports/win.log · 2026-01-02T11:01:00Z\n" +
                    "M6\nPlanned · Confirm storage\nPlanned · Rejected evidence" ||
                detail.Contains("never-open") || detail.Contains("2026-01-02T11:02:00Z"))
                throw new InvalidOperationException("Actionable check detail did not preserve normalized counts, grouping and verified-only evidence.");
            var scroller = (ScrollViewer)desk.FindName("Scroller");
            var details = (ScrollViewer)desk.FindName("ChecksDetailScroll");
            Capture(desk); scroller.ScrollToEnd(); details.ScrollToTop();
            Save(Capture(desk), Path.Combine(output, "checks-actionable-details.png"));
            if (details.ActualHeight > details.MaxHeight + 1 || !details.Focusable)
                throw new InvalidOperationException("Checks detail list is not bounded or keyboard-focusable.");
            desk.ApplyWidth(500);
            Capture(desk, 500, 425); scroller.ScrollToEnd(); details.ScrollToTop();
            Save(Capture(desk, 500, 425), Path.Combine(output, "checks-actionable-compact.png"));
            if (CheckDetailText(desk) != detail || details.ActualHeight > details.MaxHeight + 1)
                throw new InvalidOperationException("Compact width lost check details or exceeded the list height.");
            desk.ApplyWidth(740);
            var themes = (StackPanel)desk.FindName("ThemeChoices");
            var layouts = (StackPanel)desk.FindName("LayoutChoices");
            MotionPolicy.TestEnabled = false;
            for (int t = 0; t < themes.Children.Count; t++)
            {
                ((RadioButton)themes.Children[t]).IsChecked = true;
                for (int l = 0; l < layouts.Children.Count; l++)
                {
                    ((RadioButton)layouts.Children[l]).IsChecked = true;
                    var heading = (TextBlock)((StackPanel)desk.FindName("ChecksDetails")).Children[0];
                    if (CheckDetailText(desk) != detail || !Equals(heading.Foreground, desk.FindResource("SecondaryBrush")))
                        throw new InvalidOperationException("Theme or layout lost check details or their theme foreground.");
                }
            }
            ((RadioButton)themes.Children[0]).IsChecked = true;
            ((RadioButton)layouts.Children[0]).IsChecked = true;
            MotionPolicy.TestEnabled = null;

            string many = Path.Combine(AppContext.BaseDirectory, "status", "actionable-many.tsv");
            File.WriteAllText(many, $"PROJECTPROGRESS-CHECKS\t1\t{updated}\n" +
                string.Join("\n", Enumerable.Range(1, 24).Select(i =>
                    $"many.{i}\tM6\tQueued check {i:D2}\t{(i == 1 ? "active" : "planned")}\t\t")) + "\n");
            await desk.LoadChecksForQa(many, DataBridge.ChecksAsync);
            Capture(desk); scroller.ScrollToEnd(); details.ScrollToEnd();
            Save(Capture(desk), Path.Combine(output, "checks-actionable-many-scroll-end.png"));
            if (summary.Text != $"0 of 24 checks verified · 1 active · 23 planned\nUpdated {updated}" ||
                details.ActualHeight > details.MaxHeight + 1 || details.ScrollableHeight <= 0 ||
                Math.Abs(details.VerticalOffset - details.ScrollableHeight) > 1 ||
                !CheckDetailText(desk).Contains("Planned · Queued check 24"))
                throw new InvalidOperationException("Long check list did not stay bounded or scroll to its last row.");

            // Keep the rows associated with the current read, and never show them after a failed or malformed result.
            await desk.LoadChecksForQa(ledger, async path =>
            {
                var result = await DataBridge.ChecksAsync(path);
                return result with { Verified_Count = result.Verified_Count + 1 };
            });
            if (!summary.Text.StartsWith("Checks unavailable.") || !CheckDetailsEmpty(desk))
                throw new InvalidOperationException("Invalid check counts were published or stale details remained.");

            await desk.LoadChecksForQa(ledger, DataBridge.ChecksAsync);
            if (CheckDetailText(desk) != detail)
                throw new InvalidOperationException("Valid check details did not recover.");
            var started = new TaskCompletionSource();
            var gate = new TaskCompletionSource();
            var pending = desk.LoadChecksForQa(ledger, async path =>
            {
                var result = await DataBridge.ChecksAsync(path);
                started.SetResult(); await gate.Task; return result;
            });
            await started.Task;
            desk.ClearChecksForQa();
            gate.SetResult(); await pending;
            if (summary.Text != "No checks ledger configured." || !CheckDetailsEmpty(desk))
                throw new InvalidOperationException("Clearing during a pending read republished check details.");
            File.WriteAllText(Path.Combine(output, "checks-actionable-details.txt"),
                "PASS: exact active/planned/verified rows, verified-only evidence, milestone grouping, compact bound, 25 theme/layout combinations, 24-row scroll-to-end, failure and pending-clear fences.");
        }
        finally { MotionPolicy.TestEnabled = null; desk.Close(); }
    }

    private static async Task CheckProjectPolling(string output)
    {
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Project polling: " + message);
        }
        // A fresh folder per run, holding only synthetic notes.
        string root = Path.Combine(output, "poll-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(root, "first"), second = Path.Combine(root, "second");
        Directory.CreateDirectory(Path.Combine(first, "docs"));
        Directory.CreateDirectory(second);
        string notes = Path.Combine(first, "docs", "PROGRESS.md");
        File.WriteAllText(notes, "- [ ] Alpha\n- [ ] Beta\n");
        File.WriteAllText(Path.Combine(second, "PROGRESS.md"), "- [x] Other project\n");

        var desk = new Desk(ViewSettings.Default, Path.Combine(root, "preferences.json"));
        var caption = (TextBlock)desk.FindName("ProgressCaption");
        var rows = (StackPanel)desk.FindName("Rows");
        int reads = 0;
        // A gate holds a result back; "loaded" confirms the helper has already read the old file.
        TaskCompletionSource? gate = null;
        var loaded = new TaskCompletionSource();
        async Task<Snapshot> Reader(string path)
        {
            reads++;
            var held = gate;
            var result = await DataBridge.SnapshotAsync(path);
            if (held is not null) { loaded.SetResult(); await held.Task; }
            return result;
        }
        try
        {
            await desk.OpenProjectForQa(first, Reader);
            desk.SelectRow(1);
            var row = rows.Children[0];
            await desk.CheckProjectStampForQa();
            await desk.CheckProjectStampForQa();
            Require(reads == 1, "unchanged notes were read again.");

            File.SetLastWriteTimeUtc(notes, File.GetLastWriteTimeUtc(notes).AddMinutes(1));
            await desk.CheckProjectStampForQa();
            Require(reads == 2 && ReferenceEquals(row, rows.Children[0]), "identical milestones were redrawn.");

            // Replace the file while its old content is still being returned.
            gate = new TaskCompletionSource();
            File.WriteAllText(notes, "- [x] Alpha\n- [ ] Beta\n");
            var pending = desk.CheckProjectStampForQa();
            Require(rows.Children.Count > 0 && caption.Text != "Reading local milestones", "a background read cleared the view.");
            await loaded.Task;
            string replacement = notes + ".new";
            File.WriteAllText(replacement, "- [x] Alpha\n- [x] Beta\n- [ ] Gamma\n");
            File.Move(replacement, notes, overwrite: true);
            await desk.CheckProjectStampForQa();
            Require(reads == 3, "overlapping refreshes were not coalesced.");
            gate.SetResult(); gate = null;
            await pending;
            Require(caption.Text.StartsWith("1 of 2"), "the in-flight result was discarded: " + caption.Text);
            await desk.CheckProjectStampForQa();
            Require(reads == 4 && caption.Text.StartsWith("2 of 3"), "the replacement was missed: " + caption.Text);
            Require(desk.SelectedMilestone == 1, "selection was lost.");

            // A late result from the previous project must not reach the new one.
            gate = new TaskCompletionSource();
            loaded = new TaskCompletionSource();
            File.WriteAllText(notes, "- [ ] Stale\n");
            pending = desk.CheckProjectStampForQa();
            var held = gate; gate = null;
            await loaded.Task;
            await desk.OpenProjectForQa(second, Reader);
            held.SetResult();
            await pending;
            Require(caption.Text.StartsWith("1 of 1"), "a stale project replaced the current one: " + caption.Text);

            // Missing notes, then newly available.
            File.Delete(Path.Combine(second, "PROGRESS.md"));
            await desk.CheckProjectStampForQa();
            Require(caption.Text == "Progress unknown", "removed notes still showed progress.");
            int before = reads;
            await desk.CheckProjectStampForQa();
            Require(reads == before, "missing notes were read repeatedly.");
            Directory.CreateDirectory(Path.Combine(second, "docs"));
            File.WriteAllText(Path.Combine(second, "docs", "ROADMAP.md"), "- [ ] New\n");
            await desk.CheckProjectStampForQa();
            Require(reads == before + 1 && caption.Text.StartsWith("0 of 1"), "new notes were not found.");

            // Off-screen, so the real visibility and window-state handlers run.
            Require(!desk.ProjectPollingForQa, "a hidden window was polling.");
            desk.WindowStartupLocation = WindowStartupLocation.Manual;
            desk.Left = desk.Top = -32000;
            desk.ShowActivated = desk.ShowInTaskbar = false;
            desk.Show();
            Require(desk.ProjectPollingForQa, "a visible window was not polling.");
            // Only the timer can pick this up.
            File.WriteAllText(Path.Combine(second, "docs", "ROADMAP.md"), "- [x] New\n");
            await Task.Delay(6000);
            Require(caption.Text.StartsWith("1 of 1"), "the timer did not refresh: " + caption.Text);
            desk.WindowState = WindowState.Minimized;
            Require(!desk.ProjectPollingForQa, "a minimized window was polling.");
            desk.WindowState = WindowState.Normal;
            Require(desk.ProjectPollingForQa, "polling did not resume.");
        }
        finally { desk.Close(); }
        Require(!desk.ProjectPollingForQa, "a closed window was polling.");
        File.WriteAllText(Path.Combine(output, "project-polling.txt"), $"PASS: {reads} helper reads.");
    }

    private static async Task CheckReadStateRace(string output)
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Read state race: " + message);
        }
        string root = Path.Combine(output, "read-state-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string notes = Path.Combine(root, "PROGRESS.md");
        File.WriteAllText(notes, "- [x] Alpha\n- [ ] Beta\n");

        string status = Path.Combine(AppContext.BaseDirectory, "status");
        Directory.CreateDirectory(status);
        string ledger = Path.Combine(status, "read-state-race.tsv");
        static string Ledger(string updated, params string[] rows) =>
            $"PROJECTPROGRESS-CHECKS\t1\t{updated}\n" + string.Join("\n", rows) + "\n";
        var t0 = new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(ledger, Ledger("2026-01-03T10:00:00Z",
            "race.a\tM0\tCheck A\tverified\treports/check.txt\t2026-01-03T10:00:00Z"));
        File.SetLastWriteTimeUtc(ledger, t0);

        var desk = new Desk(ViewSettings.Default, Path.Combine(root, "preferences.json"));
        var button = (Button)desk.FindName("CopySummaryControl");
        var rows = (StackPanel)desk.FindName("Rows");
        var texts = new List<string>();
        string Copy()
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return texts.Last();
        }

        TaskCompletionSource? projectGate = null, projectStarted = null;
        bool failProject = false;
        async Task<Snapshot> ProjectReader(string path)
        {
            var held = projectGate;
            var started = projectStarted;
            bool shouldFail = failProject;
            projectGate = null;
            projectStarted = null;
            var captured = await DataBridge.SnapshotAsync(path);
            if (held is not null) { started!.SetResult(); await held.Task; }
            if (shouldFail) throw new IOException("synthetic milestone failure");
            return captured;
        }

        TaskCompletionSource? checksGate = null, checksStarted = null;
        bool failChecks = false;
        async Task<ChecksResult> ChecksReader(string path)
        {
            var held = checksGate;
            var started = checksStarted;
            bool shouldFail = failChecks;
            checksGate = null;
            checksStarted = null;
            var captured = await DataBridge.ChecksAsync(path);
            if (held is not null) { started!.SetResult(); await held.Task; }
            if (shouldFail) throw new IOException("synthetic checks failure");
            return captured;
        }

        try
        {
            desk.SummaryWriterForQa = texts.Add;
            await desk.OpenProjectForQa(root, ProjectReader);
            Require(Copy().Contains("Milestones: 1 of 2 recorded complete."), "initial milestone summary mismatch.");

            // Background milestone read with unchanged content: Reading in flight, Current restored on success.
            File.SetLastWriteTimeUtc(notes, File.GetLastWriteTimeUtc(notes).AddMinutes(1));
            var gate = new TaskCompletionSource();
            var started = new TaskCompletionSource();
            projectGate = gate; projectStarted = started;
            var pending = desk.CheckProjectStampForQa();
            await started.Task;
            string inFlight = Copy();
            Require(inFlight.Contains("Milestones: reading.") && !inFlight.Contains("recorded complete"),
                "background milestone read left Current during await: " + inFlight);
            Require(rows.Children.Count > 0, "background milestone read cleared rows.");
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Milestones: 1 of 2 recorded complete."),
                "unchanged background milestone success did not restore Current.");

            // Background milestone read with changed content: Reading in flight, updated Current on success.
            File.WriteAllText(notes, "- [x] Alpha\n- [x] Beta\n- [ ] Gamma\n");
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            projectGate = gate; projectStarted = started;
            pending = desk.CheckProjectStampForQa();
            await started.Task;
            Require(Copy().Contains("Milestones: reading."), "changed milestone read did not report Reading.");
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Milestones: 2 of 3 recorded complete."),
                "changed background milestone success did not update Current.");

            // Background milestone read that fails: Reading in flight, Unavailable on failure.
            File.WriteAllText(notes, "- [x] Alpha\n- [ ] Beta\n");
            failProject = true;
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            projectGate = gate; projectStarted = started;
            pending = desk.CheckProjectStampForQa();
            await started.Task;
            Require(Copy().Contains("Milestones: reading."), "failing milestone read did not report Reading.");
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Milestones: progress unknown."),
                "failed background milestone read did not report unknown.");

            // Old-generation milestone success ignored.
            failProject = false;
            await desk.ManualProjectForQa();
            Require(Copy().Contains("Milestones: 1 of 2 recorded complete."), "milestone recovery failed.");
            File.WriteAllText(notes, "- [ ] OnlyOne\n");
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            projectGate = gate; projectStarted = started;
            pending = desk.CheckProjectStampForQa();
            await started.Task;
            Require(Copy().Contains("Milestones: reading."), "old-gen milestone success read did not report Reading.");
            File.WriteAllText(notes, "- [x] One\n- [x] Two\n");
            await desk.ManualProjectForQa();
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Milestones: 2 of 2 recorded complete."),
                "old-gen milestone success replaced newer Current state.");

            // Old-generation milestone failure ignored.
            File.WriteAllText(notes, "- [ ] FailOld\n");
            failProject = true;
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            projectGate = gate; projectStarted = started;
            pending = desk.CheckProjectStampForQa();
            await started.Task;
            Require(Copy().Contains("Milestones: reading."), "old-gen milestone failure read did not report Reading.");
            File.WriteAllText(notes, "- [x] One\n- [x] Two\n");
            failProject = false;
            await desk.ManualProjectForQa();
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Milestones: 2 of 2 recorded complete."),
                "old-gen milestone failure replaced newer Current state.");

            // Checks background refresh with unchanged content: Reading in flight, Current restored on success.
            await desk.LoadChecksForQa(ledger, ChecksReader);
            Require(Copy().Contains("Checks: 1 of 1 verified, 0 active, 0 planned."), "initial checks summary mismatch.");
            var t1 = t0.AddMinutes(1);
            File.SetLastWriteTimeUtc(ledger, t1);
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            checksGate = gate; checksStarted = started;
            pending = desk.CheckLedgerStampForQa();
            await started.Task;
            inFlight = Copy();
            Require(inFlight.Contains("Checks: reading selected ledger.") && !inFlight.Contains("checks verified"),
                "background checks read left Current during await: " + inFlight);
            Require(!CheckDetailsEmpty(desk), "background checks read cleared details during await.");
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Checks: 1 of 1 verified, 0 active, 0 planned."),
                "unchanged background checks success did not restore Current.");

            // Checks background refresh that fails: Reading in flight, Unavailable on failure.
            var t2 = t1.AddMinutes(1);
            File.SetLastWriteTimeUtc(ledger, t2);
            failChecks = true;
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            checksGate = gate; checksStarted = started;
            pending = desk.CheckLedgerStampForQa();
            await started.Task;
            Require(Copy().Contains("Checks: reading selected ledger."), "failing checks read did not report Reading.");
            gate.SetResult();
            await pending;
            Require(Copy().EndsWith("Checks: unavailable."), "failed background checks read did not report unavailable.");

            // Old-generation checks success ignored.
            failChecks = false;
            await desk.ReloadChecksForQa();
            Require(Copy().Contains("Checks: 1 of 1 verified, 0 active, 0 planned."), "checks recovery failed.");
            var t3 = t2.AddMinutes(1);
            File.WriteAllText(ledger, Ledger("2026-01-03T10:03:00Z",
                "race.b\tM0\tCheck B\tactive\t\t",
                "race.c\tM0\tCheck C\tplanned\t\t"));
            File.SetLastWriteTimeUtc(ledger, t3);
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            checksGate = gate; checksStarted = started;
            pending = desk.CheckLedgerStampForQa();
            await started.Task;
            Require(Copy().Contains("Checks: reading selected ledger."), "old-gen checks success read did not report Reading.");
            var t4 = t3.AddMinutes(1);
            File.WriteAllText(ledger, Ledger("2026-01-03T10:04:00Z",
                "race.a\tM0\tCheck A\tverified\treports/check.txt\t2026-01-03T10:04:00Z"));
            File.SetLastWriteTimeUtc(ledger, t4);
            await desk.ReloadChecksForQa();
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Checks: 1 of 1 verified, 0 active, 0 planned."),
                "old-gen checks success replaced newer Current state.");

            // Old-generation checks failure ignored.
            var t5 = t4.AddMinutes(1);
            File.SetLastWriteTimeUtc(ledger, t5);
            failChecks = true;
            gate = new TaskCompletionSource(); started = new TaskCompletionSource();
            checksGate = gate; checksStarted = started;
            pending = desk.CheckLedgerStampForQa();
            await started.Task;
            Require(Copy().Contains("Checks: reading selected ledger."), "old-gen checks failure read did not report Reading.");
            var t6 = t5.AddMinutes(1);
            File.SetLastWriteTimeUtc(ledger, t6);
            failChecks = false;
            await desk.ReloadChecksForQa();
            gate.SetResult();
            await pending;
            Require(Copy().Contains("Checks: 1 of 1 verified, 0 active, 0 planned."),
                "old-gen checks failure replaced newer Current state.");
        }
        finally { desk.Close(); }
    }

    private static void CheckPartialData(Snapshot data, string preferences)
    {
        if (data.Truncated) throw new InvalidOperationException("The demo was reported as partial.");
        MotionPolicy.TestEnabled = false;
        var desk = new Desk(ViewSettings.Default, preferences);
        var track = (Grid)desk.FindName("Track");
        var caption = (TextBlock)desk.FindName("ProgressCaption");
        desk.SetSnapshot(data with { Truncated = true });
        ((RadioButton)((StackPanel)desk.FindName("ThemeChoices")).Children[1]).IsChecked = true;
        if (track.Visibility != Visibility.Collapsed || !caption.Text.Contains("overall progress unknown"))
            throw new InvalidOperationException("Partial data was shown as exact progress.");
        desk.SetSnapshot(data);
        Save(Capture(desk), Path.Combine(Path.GetDirectoryName(preferences)!, "status-wording.png"));
        if (track.Visibility != Visibility.Visible || caption.Text != "4 of 10 milestones · recorded complete")
            throw new InvalidOperationException("Complete data did not restore exact progress.");
        desk.Close();
    }

    private static void SaveClip(IReadOnlyList<RenderTargetBitmap> frames, string path, int durationMs)
    {
        var encoder = new GifBitmapEncoder();
        foreach (var frame in frames.Concat(frames.Reverse().Skip(1).SkipLast(1))) encoder.Frames.Add(BitmapFrame.Create(frame));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        byte[] data = buffer.ToArray();
        int header = 13 + ((data[10] & 0x80) != 0 ? 3 * (1 << ((data[10] & 7) + 1)) : 0);
        var bytes = new List<byte>(data.Length + 20);
        bytes.AddRange(data.Take(header));
        bytes.AddRange(new byte[] { 0x21, 0xFF, 0x0B });
        bytes.AddRange(System.Text.Encoding.ASCII.GetBytes("NETSCAPE2.0"));
        bytes.AddRange(new byte[] { 3, 1, 0, 0, 0 });
        int p = header, frameIndex = 0;
        while (p < data.Length)
        {
            int marker = data[p];
            if (marker == 0x21 && p + 7 < data.Length && data[p + 1] == 0xF9 && data[p + 2] == 4)
            {
                int delay = (int)Math.Round((frameIndex + 1) * durationMs / (double)(frames.Count - 1) / 10.0) - (int)Math.Round(frameIndex * durationMs / (double)(frames.Count - 1) / 10.0);
                data[p + 4] = (byte)delay; data[p + 5] = 0; frameIndex++;
            }
            if (marker == 0x3B) { bytes.Add((byte)marker); break; }
            int start = p++;
            if (marker == 0x21) p++;
            else if (marker == 0x2C)
            {
                if (p + 9 > data.Length) throw new InvalidDataException("Invalid GIF image descriptor.");
                int flags = data[p + 8]; p += 9;
                if ((flags & 0x80) != 0) p += 3 * (1 << ((flags & 7) + 1));
                p++;
            }
            else throw new InvalidDataException("Invalid GIF block.");
            while (p < data.Length)
            {
                int count = data[p++];
                if (count == 0) break;
                p += count;
            }
            if (p > data.Length) throw new InvalidDataException("Invalid GIF data.");
            bytes.AddRange(data.AsSpan(start, p - start).ToArray());
        }
        File.WriteAllBytes(path, bytes.ToArray());
    }
    private static RenderTargetBitmap Capture(Desk desk, int width = 740, int height = 425)
    {
        var root = (FrameworkElement)desk.Content;
        root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height)); root.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root); bitmap.Freeze(); return bitmap;
    }

    private static RenderTargetBitmap Sheet(IReadOnlyList<RenderTargetBitmap> theme, IReadOnlyList<RenderTargetBitmap> layout)
    {
        const int width = 1544, height = 540;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(215, 218, 223)), null, new Rect(0, 0, width, height));
            Label(dc, "WPF transition frames", 25, 24, 15);
            Label(dc, "Theme · Obsidian to Porcelain · hinged fold, 440 ms", 16, 24, 52);
            Label(dc, "Layout · Split to Board · milestone paths, 460 ms", 16, 24, 291);
            for (int i = 0; i < 5; i++)
            {
                double x = 24 + i * 300;
                dc.DrawImage(theme[i], new Rect(x, 78, 284, 163));
                Label(dc, $"{i * 110} ms", 13, x, 244);
                dc.DrawImage(layout[i], new Rect(x, 317, 284, 163));
                Label(dc, $"{i * 115:0} ms", 13, x, 483);
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual); bitmap.Freeze(); return bitmap;
    }

    private static void Label(DrawingContext dc, string text, double size, double x, double y)
    {
        var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            size, new SolidColorBrush(Color.FromRgb(31, 35, 42)), 1.0);
        dc.DrawText(label, new Point(x, y));
    }

    private static void Save(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }
}
#endif