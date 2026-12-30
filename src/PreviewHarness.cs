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
        await CheckAgentStatus(output);
        await CheckFutureAgentObservation(output);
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


    private static async Task CheckFutureAgentObservation(string output)
    {
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        string root = Path.Combine(output, "future-feed-" + Guid.NewGuid().ToString("N"));
        string project = Path.Combine(root, "project");
        string agents = Path.Combine(root, "agents");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(project, "PROGRESS.md"), "- [ ] Synthetic\n");

        DateTime now = new(2026, 12, 29, 15, 30, 0, DateTimeKind.Utc);
        DateTime observed = now.AddMinutes(1);
        string feed = AgentStatusStore.ResolveFeedDirectory(project, agents);
        Directory.CreateDirectory(feed);
        string hash = AgentStatusStore.ComputeProjectHash(
            AgentStatusStore.CanonicalProjectPath(project));

        string path = Path.Combine(feed, "worker.json");
        string Json(DateTime timestamp) => System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1, projectPath = project, projectHash = hash,
            agentId = "worker", agentName = "Synthetic Worker",
            provider = "qa", model = "", task = "Synthetic test",
            state = "running",
            observedAt = timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            source = "qa"
        });

        File.WriteAllText(path, Json(observed));
        var desk = new Desk(ViewSettings.Default, Path.Combine(root, "preferences.json"))
        {
            agentsRootForQa = agents,
            agentClockForQa = () => now
        };

        try
        {
            await desk.OpenProjectForQa(project, DataBridge.SnapshotAsync);
            await desk.ToggleAgentsForQa(true);
            var summary = (TextBlock)desk.FindName("AgentsText");
            string stamp = AgentStatusStore.AgentFeedFingerprint(project, agents);
            Require(!summary.Text.Contains("1 running"), "Future record accepted early.");

            int reads = desk.AgentFileReadsForQa;
            await desk.CheckAgentsStampForQa();
            Require(desk.AgentFileReadsForQa == reads + 1, "Future retry missing.");

            now = observed.AddSeconds(-30);
            await desk.CheckAgentsStampForQa();
            Require(AgentStatusStore.AgentFeedFingerprint(project, agents) == stamp,
                "Fixture fingerprint changed.");
            Require(summary.Text.Contains("1 running"), "Unchanged future record did not recover.");

            reads = desk.AgentFileReadsForQa;
            await desk.CheckAgentsStampForQa();
            await desk.CheckAgentsStampForQa();
            Require(desk.AgentFileReadsForQa == reads, "Accepted feed reread unnecessarily.");

            File.WriteAllText(path, Json(now.AddDays(1)));
            await desk.CheckAgentsStampForQa();
            reads = desk.AgentFileReadsForQa;
            for (int i = 0; i < 3; i++)
                await desk.CheckAgentsStampForQa();
            Require(desk.AgentFileReadsForQa == reads + 3, "Future retries exceeded one per poll.");
            Require(!summary.Text.Contains("1 running"), "Far-future record accepted.");
        }
        finally
        {
            await desk.ToggleAgentsForQa(false);
            desk.Close();
        }
    }

    private static async Task CheckAgentStatus(string output)
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Agent status QA: " + message);
        }
        static string AgentDetailText(Desk desk)
        {
            static IEnumerable<string> Read(DependencyObject d)
            {
                if (d is TextBlock tb) yield return tb.Text;
                int count = VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < count; i++)
                {
                    foreach (var s in Read(VisualTreeHelper.GetChild(d, i))) yield return s;
                }
                if (d is ContentControl cc && cc.Content is DependencyObject child && count == 0)
                {
                    foreach (var s in Read(child)) yield return s;
                }
            }
            return string.Join("\n", Read((StackPanel)desk.FindName("AgentsDetails")));
        }
        static string MakeJson(
            string projectPath,
            string projectHash,
            string agentId,
            string agentName,
            string provider,
            string model,
            string task,
            string state,
            string observedAt,
            string source = "coordinator",
            string stateDetail = "",
            int schemaVersion = 1,
            string? extraProp = null)
        {
            static string Esc(string v) => System.Text.Json.JsonSerializer.Serialize(v);
            var extra = extraProp is null ? "" : $",\"secretToken\":{Esc(extraProp)}";
            return $"{{\"schemaVersion\":{schemaVersion},\"projectPath\":{Esc(projectPath)},\"projectHash\":{Esc(projectHash)}," +
                   $"\"agentId\":{Esc(agentId)},\"agentName\":{Esc(agentName)},\"provider\":{Esc(provider)},\"model\":{Esc(model)}," +
                   $"\"task\":{Esc(task)},\"state\":{Esc(state)},\"stateDetail\":{Esc(stateDetail)}," +
                   $"\"observedAt\":{Esc(observedAt)},\"source\":{Esc(source)}{extra}}}";
        }

        string root = Path.Combine(output, "agent-status-" + Guid.NewGuid().ToString("N"));
        string projA = Path.Combine(root, "project-a");
        string projB = Path.Combine(root, "project-b");
        string projC = Path.Combine(root, "project-c");
        string agentsRoot = Path.Combine(root, "agents-root");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);
        Directory.CreateDirectory(projC);
        Directory.CreateDirectory(agentsRoot);
        File.WriteAllText(Path.Combine(projA, "PROGRESS.md"), "- [x] Alpha milestone\n");
        File.WriteAllText(Path.Combine(projB, "PROGRESS.md"), "- [ ] Beta milestone\n");
        File.WriteAllText(Path.Combine(projC, "PROGRESS.md"), "- [ ] Gamma milestone\n");

        // Canonical path & safe ID validation.
        Require(AgentStatusStore.CanonicalProjectPath(projA + "\\") == AgentStatusStore.CanonicalProjectPath(projA),
            "trailing separator changed canonical path.");
        Require(AgentStatusStore.ComputeProjectHash(projA.ToLowerInvariant()) ==
                AgentStatusStore.ComputeProjectHash(projA.ToUpperInvariant() + "/"),
            "case/slash canonical hash mismatch.");
        Require(AgentStatusStore.IsSafeAgentId("worker-1.a_b"), "valid agent id rejected.");
        foreach (string badId in new[]
        {
            "", "..bad", "bad..id", "bad id", "bad/id", "agent.", "a.",
            "CON", "lpt1", "CON.foo", "AUX.x", "COM1.x", "LPT9.x", "nul.bar", "PRN.1",
            "bad\nid", "bad\0id", new string('a', 65)
        })
            Require(!AgentStatusStore.IsSafeAgentId(badId), $"unsafe agent id accepted: {badId}");

        bool uncRejected = false;
        try { AgentStatusStore.ResolveFeedDirectory(@"\\server\share\repo", agentsRoot); }
        catch (IOException) { uncRejected = true; }
        Require(uncRejected, "UNC project path was not rejected.");

        bool ctrlPathRejected = false;
        try { AgentStatusStore.ResolveFeedDirectory(projA + "\n", agentsRoot); }
        catch (IOException) { ctrlPathRejected = true; }
        Require(ctrlPathRejected, "Control char in project path was not rejected.");

        DateTime now = new(2026, 12, 29, 15, 30, 0, DateTimeKind.Utc);
        var desk = new Desk(ViewSettings.Default, Path.Combine(root, "preferences.json"))
        {
            agentsRootForQa = agentsRoot,
            agentClockForQa = () => now
        };
        var agentsText = (TextBlock)desk.FindName("AgentsText");
        var agentsSource = (TextBlock)desk.FindName("AgentsSourceText");
        var agentsWarning = (TextBlock)desk.FindName("AgentsWarningText");
        var agentsDetails = (StackPanel)desk.FindName("AgentsDetails");
        var agentsScroll = (ScrollViewer)desk.FindName("AgentsDetailScroll");
        var agentsControl = (Button)desk.FindName("AgentsControl");
        var agentsRefreshControl = (Button)desk.FindName("AgentsRefreshControl");
        var agentsCollapseControl = (Button)desk.FindName("AgentsCollapseControl");
        var agentsPanel = (Border)desk.FindName("AgentsPanel");
        var agentsHeader = (Grid)desk.FindName("AgentsHeader");
        var mainScroller = (ScrollViewer)desk.FindName("Scroller");

        bool closed = false;
        try
        {
            // No project selected.
            await desk.ToggleAgentsForQa(true);
            Require(agentsPanel.Visibility == Visibility.Visible, "Agents panel did not expand.");
            Require(agentsText.Text.StartsWith("No project selected"), "No-project state wording mismatch: " + agentsText.Text);
            Require(!desk.AgentPollingForQa, "Agent polling enabled without a selected project.");

            // Selected project with missing feed folder -> "No agent status data connected." (never "nothing running").
            await desk.OpenProjectForQa(projA, DataBridge.SnapshotAsync);
            Require(agentsText.Text == "No agent status data connected.", "Missing feed wording mismatch: " + agentsText.Text);
            Require(agentsDetails.Children.Count == 0 && agentsScroll.Visibility == Visibility.Collapsed, "Missing feed showed rows.");

            // Empty valid feed folder -> explicit empty valid feed state.
            string feedA = AgentStatusStore.ResolveFeedDirectory(projA, agentsRoot);
            string hashA = AgentStatusStore.ComputeProjectHash(AgentStatusStore.CanonicalProjectPath(projA));
            Directory.CreateDirectory(feedA);
            await desk.CheckAgentsStampForQa();
            Require(agentsText.Text.Contains("0 agents recorded"), "Empty valid feed wording mismatch: " + agentsText.Text);

            // Archived history is never presented as current data or a malformed feed.
            string archive = Path.Combine(feedA, ".completed-archive");
            Directory.CreateDirectory(archive);
            File.WriteAllText(Path.Combine(archive, "old-worker.json"),
                MakeJson(projA, hashA, "old-worker", "Archived Worker", "coordinator", "", "Old task", "complete", "2026-12-29T12:29:00Z"));
            var archivedOnly = AgentStatusStore.ReadFeed(projA, now, agentsRoot);
            Require(archivedOnly.Kind == AgentFeedKind.EmptyFeed && archivedOnly.Warnings.Length == 0 &&
                    archivedOnly.Records.Length == 0, "Archive-only feed was not empty and warning-free.");
            string unexpected = Path.Combine(feedA, "unexpected");
            Directory.CreateDirectory(unexpected);
            var unexpectedFeed = AgentStatusStore.ReadFeed(projA, now, agentsRoot);
            Require(unexpectedFeed.Warnings.Length == 1 && unexpectedFeed.Warnings[0].FileName == "unexpected",
                "Unrecognized directories should still warn.");
            Directory.Delete(unexpected);

            // Fresh vs stale vs terminal states.
            File.WriteAllText(Path.Combine(feedA, "w-run.json"),
                MakeJson(projA, hashA, "w-run", "Codex Runner", "openai-codex", "gpt-5.3-codex", "Verify API contract", "running", "2026-12-29T15:29:00Z", "codex-json"));
            File.WriteAllText(Path.Combine(feedA, "w-test.json"),
                MakeJson(projA, hashA, "w-test", "Test Runner", "openai-codex", "gpt-5.3-codex", "Run unit tests", "testing", "2026-12-29T15:28:00Z", "coordinator"));
            File.WriteAllText(Path.Combine(feedA, "w-wait.json"),
                MakeJson(projA, hashA, "w-wait", "Agy Reviewer", "antigravity", "gemini-3", "Confirm schema edit", "waiting", "2026-12-29T15:27:00Z", "agy-session", "approve"));
            File.WriteAllText(Path.Combine(feedA, "w-queue.json"),
                MakeJson(projA, hashA, "w-queue", "Queued Worker", "coordinator", "", "Await dispatch slot", "queued", "2026-12-29T15:26:00Z", "coordinator"));
            File.WriteAllText(Path.Combine(feedA, "w-stale.json"),
                MakeJson(projA, hashA, "w-stale", "Old Runner", "openai-codex", "gpt-5.3-codex", "Legacy task", "running", "2026-12-29T15:18:00Z", "coordinator"));
            File.WriteAllText(Path.Combine(feedA, "w-done.json"),
                MakeJson(projA, hashA, "w-done", "Completed Worker", "antigravity", "gemini-3", "Draft spec", "complete", "2026-12-29T15:00:00Z", "coordinator"));
            File.WriteAllText(Path.Combine(feedA, "w-fail.json"),
                MakeJson(projA, hashA, "w-fail", "Failed Worker", "openai-codex", "gpt-5.3-codex", "Broken build", "failed", "2026-12-29T14:45:00Z", "coordinator"));

            await desk.CheckAgentsStampForQa();
            Require(agentsDetails.Children.Count == 7, "Expected 7 agent rows.");
            Require(agentsWarning.Visibility != Visibility.Visible, "Expected archive should not produce a warning.");
            Require(agentsText.Text.Contains("1 running") && agentsText.Text.Contains("1 testing") &&
                    agentsText.Text.Contains("1 waiting") && agentsText.Text.Contains("1 queued") &&
                    agentsText.Text.Contains("1 stale (no current claim)") && agentsText.Text.Contains("1 failed") &&
                    agentsText.Text.Contains("1 complete"),
                "Summary miscounted fresh/stale/terminal states: " + agentsText.Text);
            Require(agentsSource.Text.Contains("2026-12-29T15:29:00Z") && agentsSource.Text.Contains("codex-json"),
                "Source/time detail missing: " + agentsSource.Text);

            string detail = AgentDetailText(desk);
            Require(detail.Contains("Stale · no current claim") && detail.Contains("Last observed as running · 12m ago"),
                "Stale active agent was not demoted from running.");
            Require(detail.Contains("Waiting (approve)"), "Waiting detail missing.");
            Require(detail.Contains("Historical · 30m ago") && detail.Contains("Historical · 45m ago"),
                "Historical terminal records missing.");

            // Advance clock past 10 minutes without disk changes -> all active agents become stale; never report running!
            now = now.AddMinutes(11);
            await desk.CheckAgentsStampForQa();
            Require(agentsText.Text.StartsWith("0 current · 5 stale (no current claim)"),
                "Clock advance did not transition fresh agents to stale: " + agentsText.Text);
            Require(!agentsText.Text.Contains("running"), "Stale-only summary claimed running: " + agentsText.Text);

            // Reset clock and test rejected malicious/unknown/future/mixed inputs alongside one valid file.
            now = new DateTime(2026, 12, 29, 15, 30, 0, DateTimeKind.Utc);
            foreach (string f in Directory.GetFiles(feedA)) File.Delete(f);
            File.WriteAllText(Path.Combine(feedA, "w-run.json"),
                MakeJson(projA, hashA, "w-run", "Valid Runner", "openai-codex", "gpt-5.3-codex", "Valid task", "running", "2026-12-29T15:29:30Z"));
            // Temp staging files must be ignored cleanly without warning or rejection.
            File.WriteAllText(Path.Combine(feedA, ".w-run.1234.tmp"), "{incomplete");
            File.WriteAllText(Path.Combine(feedA, ".w-run.1234.bak.tmp"), "{backup");
            File.WriteAllText(Path.Combine(feedA, "bad-enum.json"),
                MakeJson(projA, hashA, "bad-enum", "Bad Enum", "agy", "m", "t", "active", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-case.json"),
                MakeJson(projA, hashA, "bad-case", "Bad Case", "agy", "m", "t", "Running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-future.json"),
                MakeJson(projA, hashA, "bad-future", "Future", "agy", "m", "t", "running", "2026-12-29T15:30:31Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-hash.json"),
                MakeJson(projA, new string('0', 64), "bad-hash", "Wrong Hash", "agy", "m", "t", "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-project.json"),
                MakeJson(projB, hashA, "bad-project", "Mixed Project", "agy", "m", "t", "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-unc.json"),
                MakeJson(@"\\server\share\repo", hashA, "bad-unc", "UNC", "agy", "m", "t", "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-id.json"),
                MakeJson(projA, hashA, "other-id", "Mismatch ID", "agy", "m", "t", "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-ctrl.json"),
                MakeJson(projA, hashA, "bad-ctrl", "Ctrl", "agy", "m", "line1\nline2", "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-oversize.json"),
                MakeJson(projA, hashA, "bad-oversize", "Oversize", "agy", "m", new string('x', 121), "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-extra.json"),
                MakeJson(projA, hashA, "bad-extra", "Secret", "agy", "m", "t", "running", "2026-12-29T15:29:00Z", extraProp: "TOKEN_LEAK"));
            File.WriteAllText(Path.Combine(feedA, "bad-schema.json"),
                MakeJson(projA, hashA, "bad-schema", "Schema 2", "agy", "m", "t", "running", "2026-12-29T15:29:00Z", schemaVersion: 2));
            File.WriteAllText(Path.Combine(feedA, "bad-dup.json"),
                MakeJson(projA, hashA, "bad-dup", "Dup", "agy", "m", "t", "complete", "2026-12-29T15:29:00Z").Replace("\"state\":\"complete\"", "\"state\":\"complete\",\"state\":\"running\""));
            File.WriteAllText(Path.Combine(feedA, "agent..json"),
                MakeJson(projA, hashA, "agent.", "Trailing Dot", "agy", "m", "t", "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "..badname.json"),
                MakeJson(projA, hashA, "..badname", "Bad Name", "agy", "m", "t", "running", "2026-12-29T15:29:00Z"));
            File.WriteAllText(Path.Combine(feedA, "bad-bigfile.json"),
                MakeJson(projA, hashA, "bad-bigfile", "Big", "agy", "m", "t", "running", "2026-12-29T15:29:00Z") + new string(' ', 9000));
            Directory.CreateDirectory(Path.Combine(feedA, "bad-dir.json"));

            await desk.CheckAgentsStampForQa();
            detail = AgentDetailText(desk);
            Require(agentsDetails.Children.Count == 1 && detail.Contains("Valid Runner"),
                "Malformed files were not isolated from valid file.");
            Require(agentsWarning.Visibility == Visibility.Visible && agentsWarning.Text.Contains("malformed status file"),
                "Malformed files warning was not surfaced.");
            Require(!agentsWarning.Text.Contains(".w-run.1234"),
                "Temp staging files triggered malformed warning.");
            Require(!detail.Contains("TOKEN_LEAK") && !detail.Contains("Bad Enum") && !detail.Contains("Bad Case") &&
                    !detail.Contains("Mixed Project") && !detail.Contains("Schema 2") && !detail.Contains("Dup") &&
                    !detail.Contains("Trailing Dot"),
                "Rejected input leaked into UI.");

            // All malformed -> Unavailable state and cleared rows.
            File.Delete(Path.Combine(feedA, "w-run.json"));
            await desk.CheckAgentsStampForQa();
            Require(agentsText.Text == "Agent status unavailable." && agentsDetails.Children.Count == 0,
                "All-malformed feed did not show unavailable.");

            // Overflow (> 32 agent files and > 64 directory entries) -> explicit unavailable/no current claim.
            foreach (string d in Directory.GetDirectories(feedA)) Directory.Delete(d, recursive: true);
            foreach (string f in Directory.GetFiles(feedA)) File.Delete(f);
            for (int i = 1; i <= 33; i++)
            {
                string id = $"overflow-{i:D2}";
                File.WriteAllText(Path.Combine(feedA, id + ".json"),
                    MakeJson(projA, hashA, id, $"Overflow {i}", "coordinator", "", "Task", "running", "2026-12-29T15:29:30Z"));
            }
            await desk.CheckAgentsStampForQa();
            Require(agentsDetails.Children.Count == 0 &&
                    agentsText.Text.Contains("unavailable", StringComparison.OrdinalIgnoreCase) &&
                    agentsText.Text.Contains("no current claim", StringComparison.OrdinalIgnoreCase),
                "33-file overflow did not report unavailable with no current claim: " + agentsText.Text);

            for (int i = 1; i <= 40; i++)
                File.WriteAllText(Path.Combine(feedA, $"extra-{i:D2}.txt"), "extra");
            Require(AgentStatusStore.AgentFeedFingerprint(projA, agentsRoot) == "overflow",
                "Directory entry overflow was not detected as 'overflow' by fingerprint.");
            await desk.CheckAgentsStampForQa();
            Require(agentsDetails.Children.Count == 0 &&
                    agentsText.Text.Contains("unavailable", StringComparison.OrdinalIgnoreCase) &&
                    agentsText.Text.Contains("no current claim", StringComparison.OrdinalIgnoreCase),
                "65-entry directory overflow did not report unavailable with no current claim: " + agentsText.Text);

            // Feed path is a file instead of a directory -> Unavailable.
            foreach (string f in Directory.GetFiles(feedA)) File.Delete(f);
            Directory.Delete(feedA);
            File.WriteAllText(feedA, "not-a-directory");
            var fileFeed = AgentStatusStore.ReadFeed(projA, now, agentsRoot);
            Require(fileFeed.Kind == AgentFeedKind.Unavailable && fileFeed.Records.Length == 0,
                "File at feed directory path did not report Unavailable.");
            File.Delete(feedA);
            Directory.CreateDirectory(feedA);

            // Restore 2 valid files for polling, layout/theme, compact, and race checks.
            File.WriteAllText(Path.Combine(feedA, "w-run.json"),
                MakeJson(projA, hashA, "w-run", "Valid Runner", "openai-codex", "gpt-5.3-codex", "Check layout", "running", "2026-12-29T15:29:30Z"));
            File.WriteAllText(Path.Combine(feedA, "w-wait.json"),
                MakeJson(projA, hashA, "w-wait", "Agy Session", "antigravity", "gemini-3", "Review patch", "waiting", "2026-12-29T15:29:00Z", "agy-session", "input"));
            await desk.CheckAgentsStampForQa();
            Require(agentsDetails.Children.Count == 2, "Clean restore failed.");
            string badName = Path.Combine(feedA, "bad-unicode-name.json");
            string badValue = Path.Combine(feedA, "bad-unicode-value.json");
            string badDetail = Path.Combine(feedA, "bad-unicode-detail.json");
            File.WriteAllText(badName,
                MakeJson(projA, hashA, "bad-unicode-name", "Rejected Name", "agy", "m", "Task",
                    "running", "2026-12-29T15:29:00Z").Replace("\"task\":", "\"\\uDC00\":", StringComparison.Ordinal));
            File.WriteAllText(badValue,
                MakeJson(projA, hashA, "bad-unicode-value", "Rejected Value", "agy", "m", "UNICODE_SENTINEL",
                    "running", "2026-12-29T15:29:00Z").Replace("UNICODE_SENTINEL", "\\uD800", StringComparison.Ordinal));
            File.WriteAllText(badDetail,
                MakeJson(projA, hashA, "bad-unicode-detail", "Rejected Detail", "agy", "m", "Task",
                    "waiting", "2026-12-29T15:29:00Z", stateDetail: "UNICODE_SENTINEL").Replace("UNICODE_SENTINEL", "\\uDC00", StringComparison.Ordinal));
            try
            {
                var mixed = AgentStatusStore.ReadFeed(projA, now, agentsRoot);
                Require(mixed.Kind == AgentFeedKind.Loaded &&
                        mixed.Records.Select(r => r.AgentId).OrderBy(id => id, StringComparer.Ordinal)
                            .SequenceEqual(new[] { "w-run", "w-wait" }), "Malformed Unicode suppressed valid siblings.");
                Require(mixed.Warnings.Length == 3 &&
                        mixed.Warnings.All(w => w.Reason.StartsWith("Malformed Unicode", StringComparison.Ordinal)),
                    "Malformed Unicode rejection did not isolate all three bad records.");
                await desk.CheckAgentsStampForQa();
                Require(agentsDetails.Children.Count == 2 && agentsText.Text.Contains("1 running") &&
                        agentsText.Text.Contains("1 waiting") && agentsWarning.Visibility == Visibility.Visible,
                    "Native roster was incorrect after malformed Unicode.");
                Require(!AgentDetailText(desk).Contains("Rejected"), "Rejected Unicode record was displayed.");
            }
            finally
            {
                File.Delete(badName); File.Delete(badValue); File.Delete(badDetail);
            }
            await desk.CheckAgentsStampForQa();
            Require(agentsDetails.Children.Count == 2 && agentsWarning.Visibility != Visibility.Visible,
                "Native roster did not recover after Unicode rejection.");


            // Compact 500px and 25 theme/layout combinations.
            Capture(desk);
            Save(Capture(desk), Path.Combine(output, "agents-panel.png"));
            desk.ApplyWidth(500);
            Save(Capture(desk, 500, 425), Path.Combine(output, "agents-compact.png"));

            string MeasureAndVerifyCompactButton(Button btn, string label, bool requireInsideViewportHeight)
            {
                var rootEl = (FrameworkElement)desk.Content;
                var margin = btn.Margin;
                var desired = btn.DesiredSize;
                double desiredContentW = Math.Max(0, desired.Width - margin.Left - margin.Right);
                double desiredContentH = Math.Max(0, desired.Height - margin.Top - margin.Bottom);
                var bounds = btn.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, btn.ActualWidth, btn.ActualHeight));
                var viewport = mainScroller.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, mainScroller.ViewportWidth, mainScroller.ViewportHeight));
                string metrics = $"{label}: margin=({margin.Left:F1},{margin.Top:F1},{margin.Right:F1},{margin.Bottom:F1}) " +
                                 $"desired=({desired.Width:F2},{desired.Height:F2}) desiredContent=({desiredContentW:F2},{desiredContentH:F2}) " +
                                 $"actual=({btn.ActualWidth:F2},{btn.ActualHeight:F2}) " +
                                 $"bounds=({bounds.Left:F2},{bounds.Top:F2},{bounds.Right:F2},{bounds.Bottom:F2}) " +
                                 $"viewport=({viewport.Left:F2},{viewport.Top:F2},{viewport.Right:F2},{viewport.Bottom:F2}) " +
                                 $"vis={btn.Visibility} enabled={btn.IsEnabled} focusable={btn.Focusable} tabStop={btn.IsTabStop}";
                bool insideHorizontal = bounds.Left >= viewport.Left - 0.5 && bounds.Right <= viewport.Right + 0.5;
                bool insideVertical = !requireInsideViewportHeight || (bounds.Top >= viewport.Top - 0.5 && bounds.Bottom <= viewport.Bottom + 0.5);
                bool ok = btn.Visibility == Visibility.Visible &&
                          btn.IsEnabled &&
                          btn.Focusable &&
                          btn.IsTabStop &&
                          btn.ActualWidth > 0 && btn.ActualHeight > 0 &&
                          btn.ActualWidth + 0.5 >= desiredContentW &&
                          btn.ActualHeight + 0.5 >= desiredContentH &&
                          insideHorizontal &&
                          insideVertical;
                Require(ok, $"Compact {label} button is clipped or inaccessible. {metrics}");
                return metrics;
            }

            var compactMetrics = new[]
            {
                MeasureAndVerifyCompactButton(agentsControl, "AgentsControl", requireInsideViewportHeight: true),
                MeasureAndVerifyCompactButton(agentsRefreshControl, "AgentsRefreshControl", requireInsideViewportHeight: false),
                MeasureAndVerifyCompactButton(agentsCollapseControl, "AgentsCollapseControl", requireInsideViewportHeight: false)
            };
            File.WriteAllLines(Path.Combine(output, "agents-compact-metrics.txt"), compactMetrics);
            Require(agentsScroll.ActualHeight <= agentsScroll.MaxHeight + 1 && agentsPanel.ActualWidth <= 500,
                "Compact Agents panel exceeded bounds.");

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
                    var firstCard = (Border)((Button)agentsDetails.Children[0]).Content;
                    Require(agentsDetails.Children.Count == 2 &&
                            Equals(agentsText.Foreground, desk.FindResource("SecondaryBrush")) &&
                            Equals(firstCard.Background, desk.FindResource("SelectionBrush")),
                        $"Theme {t + 1}/Layout {l + 1} broke Agents panel.");
                }
            }
            ((RadioButton)themes.Children[0]).IsChecked = true;
            ((RadioButton)layouts.Children[0]).IsChecked = true;
            MotionPolicy.TestEnabled = null;

            // Window visibility / collapse polling lifecycle.
            Require(!desk.AgentPollingForQa, "Hidden window polled agents.");
            desk.WindowStartupLocation = WindowStartupLocation.Manual;
            desk.Left = desk.Top = -32000;
            desk.ShowActivated = desk.ShowInTaskbar = false;
            desk.Show();
            Require(desk.AgentPollingForQa, "Visible expanded Agents panel did not start polling.");
            await desk.ToggleAgentsForQa(false);
            Require(!desk.AgentPollingForQa, "Collapsed Agents panel continued polling.");
            await desk.ToggleAgentsForQa(true);
            Require(desk.AgentPollingForQa, "Re-expanded Agents panel did not resume polling.");
            desk.WindowState = WindowState.Minimized;
            Require(!desk.AgentPollingForQa, "Minimized window polled agents.");
            desk.WindowState = WindowState.Normal;
            Require(desk.AgentPollingForQa, "Restored window did not resume agent polling.");

            // One user-initiated expansion brings heading/first card into view after render; polling does not re-scroll.
            var tenMilestones = Enumerable.Range(1, 10)
                .Select(i => new Milestone($"M{i}", $"Milestone {i} layout anchor", "In progress", "Synthetic row", false))
                .ToArray();
            desk.SetSnapshot(new Snapshot("Project A", "PROGRESS.md", tenMilestones));
            for (int i = 1; i <= 6; i++)
            {
                string id = i == 1 ? "w-run" : $"w-extra-{i}";
                File.WriteAllText(Path.Combine(feedA, id + ".json"),
                    MakeJson(projA, hashA, id, $"Agent {i}", "openai-codex", "gpt-5.3-codex", $"Task {i}", i == 1 ? "running" : "queued", $"2026-12-29T15:29:{30 - i:D2}Z"));
            }
            await desk.ToggleAgentsForQa(false);
            mainScroller.ScrollToTop();
            Capture(desk);
            await desk.ToggleAgentsForQa(true);
            Capture(desk);
            var rootVisual = (FrameworkElement)desk.Content;
            var viewportRect = mainScroller.TransformToAncestor(rootVisual).TransformBounds(new Rect(0, 0, mainScroller.ViewportWidth, mainScroller.ViewportHeight));
            var headerRect = agentsHeader.TransformToAncestor(rootVisual).TransformBounds(new Rect(0, 0, agentsHeader.ActualWidth, agentsHeader.ActualHeight));
            var firstCardEl = (FrameworkElement)agentsDetails.Children[0];
            var firstCardRect = firstCardEl.TransformToAncestor(rootVisual).TransformBounds(new Rect(0, 0, firstCardEl.ActualWidth, firstCardEl.ActualHeight));
            Require(headerRect.Top >= viewportRect.Top - 1 && headerRect.Bottom <= viewportRect.Bottom + 1,
                $"Expanding Agents panel did not bring heading into view (header={headerRect}, viewport={viewportRect}).");
            Require(firstCardRect.Top >= viewportRect.Top - 1 && firstCardRect.Bottom <= viewportRect.Bottom + 1,
                $"Expanding Agents panel did not bring first card into view (card={firstCardRect}, viewport={viewportRect}).");

            // Polling update must NOT repeatedly scroll the outer Scroller back to AgentsPanel.
            mainScroller.ScrollToTop();
            Capture(desk);
            double offsetBeforePoll = mainScroller.VerticalOffset;
            File.WriteAllText(Path.Combine(feedA, "w-run.json"),
                MakeJson(projA, hashA, "w-run", "Agent 1", "openai-codex", "gpt-5.3-codex", "Updated poll task", "testing", "2026-12-29T15:29:35Z"));
            await desk.CheckAgentsStampForQa();
            Capture(desk);
            Require(Math.Abs(mainScroller.VerticalOffset - offsetBeforePoll) < 0.5 && AgentDetailText(desk).Contains("Updated poll task"),
                "Polling unexpectedly re-scrolled outer viewport or missed update.");

            // Deterministic held-task test: known changed feed in flight clears stale running rows / shows reading-no-current-claim,
            // restores same data (and updated data) while preserving focus and scroll offset.
            static (string Id, string Name, string Text)[] CaptureAgentRows(StackPanel panel)
            {
                static IEnumerable<string> ReadText(DependencyObject d)
                {
                    if (d is TextBlock tb) yield return tb.Text;
                    int count = VisualTreeHelper.GetChildrenCount(d);
                    for (int i = 0; i < count; i++)
                    {
                        foreach (var s in ReadText(VisualTreeHelper.GetChild(d, i))) yield return s;
                    }
                    if (d is ContentControl cc && cc.Content is DependencyObject child && count == 0)
                    {
                        foreach (var s in ReadText(child)) yield return s;
                    }
                }
                return panel.Children.OfType<Button>()
                    .Select(b => (
                        Id: b.Tag as string ?? "<null>",
                        Name: System.Windows.Automation.AutomationProperties.GetName(b) ?? "",
                        Text: string.Join(" | ", ReadText(b))))
                    .ToArray();
            }
            string DescribeFocus()
            {
                var el = System.Windows.Input.FocusManager.GetFocusedElement(desk);
                if (el is null) return "<null>";
                if (el is FrameworkElement fe)
                    return fe.Tag is string tag ? $"Tag={tag}" : $"{fe.GetType().Name}:{fe.Name}";
                return el.GetType().Name;
            }
            static string DescribeIds((string Id, string Name, string Text)[] rows) =>
                string.Join(",", rows.Select(r => r.Id));
            static string FirstRowDiff((string Id, string Name, string Text)[] expected, (string Id, string Name, string Text)[] actual)
            {
                int n = Math.Min(expected.Length, actual.Length);
                for (int i = 0; i < n; i++)
                {
                    if (expected[i] != actual[i])
                        return $"idx={i} expected=({expected[i].Id}; {expected[i].Name}; {expected[i].Text}) actual=({actual[i].Id}; {actual[i].Name}; {actual[i].Text})";
                }
                return expected.Length == actual.Length ? "none" : $"length expected={expected.Length} actual={actual.Length}";
            }

            Capture(desk);
            var expectedFixtureIds = new[] { "w-extra-2", "w-extra-3", "w-extra-4", "w-extra-5", "w-extra-6", "w-run", "w-wait" };
            var rowsBeforeSame = CaptureAgentRows(agentsDetails);
            Require(rowsBeforeSame.Select(r => r.Id).OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(expectedFixtureIds, StringComparer.Ordinal),
                $"Held-read fixture IDs mismatch before test (count={rowsBeforeSame.Length}, ids=[{DescribeIds(rowsBeforeSame)}], expected=[{string.Join(",", expectedFixtureIds)}]).");
            Require(agentsScroll.ScrollableHeight > 0, "AgentsDetailScroll must be scrollable for scroll-preservation QA.");
            double targetScroll = Math.Min(36, agentsScroll.ScrollableHeight);
            agentsScroll.ScrollToVerticalOffset(targetScroll);
            Capture(desk);
            var targetFocusBtn = agentsDetails.Children.OfType<Button>().First(b => (string)b.Tag == "w-run");
            System.Windows.Input.FocusManager.SetFocusedElement(desk, targetFocusBtn);

            // Held read returning SAME data.
            File.SetLastWriteTimeUtc(Path.Combine(feedA, "w-run.json"), new DateTime(2026, 12, 29, 15, 29, 36, DateTimeKind.Utc));
            var gateSame = new TaskCompletionSource();
            var startedSame = new TaskCompletionSource();
            desk.agentReaderForQa = async (path, ts) =>
            {
                startedSame.SetResult();
                await gateSame.Task;
                return AgentStatusStore.ReadFeed(path, ts, agentsRoot);
            };
            var pendingSame = desk.CheckAgentsStampForQa();
            await startedSame.Task;
            desk.agentReaderForQa = null;
            Require(agentsDetails.Children.Count == 0 && agentsScroll.Visibility == Visibility.Collapsed &&
                    agentsText.Text.Contains("Reading", StringComparison.OrdinalIgnoreCase) &&
                    agentsText.Text.Contains("no current claim", StringComparison.OrdinalIgnoreCase) &&
                    !agentsText.Text.Contains("running", StringComparison.OrdinalIgnoreCase) &&
                    !agentsText.Text.Contains("testing", StringComparison.OrdinalIgnoreCase),
                "Changed feed in flight left stale active state or omitted reading/no-current-claim: " + agentsText.Text);
            gateSame.SetResult();
            await pendingSame;
            Capture(desk);
            var rowsAfterSame = CaptureAgentRows(agentsDetails);
            bool sameRowsExact = rowsBeforeSame.SequenceEqual(rowsAfterSame);
            bool sameOffsetOk = Math.Abs(agentsScroll.VerticalOffset - targetScroll) <= 1.0;
            var newFocusBtnSame = agentsDetails.Children.OfType<Button>().FirstOrDefault(b => (string)b.Tag == "w-run");
            bool sameFocusOk = System.Windows.Input.FocusManager.GetFocusedElement(desk) is Button restoredSame &&
                newFocusBtnSame is not null &&
                ReferenceEquals(restoredSame, newFocusBtnSame) &&
                !ReferenceEquals(restoredSame, targetFocusBtn) &&
                (string)restoredSame.Tag == "w-run";
            Require(sameRowsExact && sameOffsetOk && sameFocusOk,
                $"Same-data async restore failed (count={rowsAfterSame.Length}/{rowsBeforeSame.Length}, " +
                $"ids=[{DescribeIds(rowsAfterSame)}], expectedIds=[{DescribeIds(rowsBeforeSame)}], " +
                $"rowsMatch={sameRowsExact}, diff={FirstRowDiff(rowsBeforeSame, rowsAfterSame)}, " +
                $"offset={agentsScroll.VerticalOffset:F2}, target={targetScroll:F2}, scrollable={agentsScroll.ScrollableHeight:F2}, " +
                $"focus={DescribeFocus()}, liveNewFocus={sameFocusOk}).");

            // Held read returning UPDATED data (testing -> complete), still preserving scroll, focus, and all other rows.
            var rowsBeforeUpdate = rowsAfterSame;
            var focusBtnBeforeUpdate = newFocusBtnSame!;
            File.WriteAllText(Path.Combine(feedA, "w-run.json"),
                MakeJson(projA, hashA, "w-run", "Agent 1", "openai-codex", "gpt-5.3-codex", "Finished task", "complete", "2026-12-29T15:29:40Z"));
            var gateUpdate = new TaskCompletionSource();
            var startedUpdate = new TaskCompletionSource();
            desk.agentReaderForQa = async (path, ts) =>
            {
                startedUpdate.SetResult();
                await gateUpdate.Task;
                return AgentStatusStore.ReadFeed(path, ts, agentsRoot);
            };
            var pendingUpdate = desk.CheckAgentsStampForQa();
            await startedUpdate.Task;
            desk.agentReaderForQa = null;
            Require(agentsDetails.Children.Count == 0 && agentsText.Text.Contains("no current claim", StringComparison.OrdinalIgnoreCase),
                "Updated feed in flight did not clear rows / show no-current-claim.");
            gateUpdate.SetResult();
            await pendingUpdate;
            Capture(desk);
            var rowsAfterUpdate = CaptureAgentRows(agentsDetails);
            bool updateIdSetOk = rowsBeforeUpdate.Select(r => r.Id).OrderBy(id => id, StringComparer.Ordinal)
                .SequenceEqual(rowsAfterUpdate.Select(r => r.Id).OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal);
            var updatedRunRow = rowsAfterUpdate.FirstOrDefault(r => r.Id == "w-run");
            bool updatedRunMovedTerminal = rowsAfterUpdate.Length > 0 && rowsAfterUpdate[^1].Id == "w-run";
            bool updatedRunStateOk = updatedRunRow.Id == "w-run" &&
                updatedRunRow.Text.Contains("Finished task", StringComparison.Ordinal) &&
                updatedRunRow.Text.Contains("Complete", StringComparison.Ordinal) &&
                updatedRunRow.Text.Contains("Historical", StringComparison.Ordinal) &&
                updatedRunRow.Text.Contains("2026-12-29T15:29:40Z", StringComparison.Ordinal) &&
                !updatedRunRow.Text.Contains("Updated poll task", StringComparison.Ordinal) &&
                !updatedRunRow.Text.Contains("Testing", StringComparison.Ordinal) &&
                updatedRunRow.Name.Contains("Complete", StringComparison.Ordinal) &&
                updatedRunRow.Name.Contains("Finished task", StringComparison.Ordinal);
            var otherRowsBefore = rowsBeforeUpdate.Where(r => r.Id != "w-run").ToArray();
            var otherRowsAfter = rowsAfterUpdate.Where(r => r.Id != "w-run").ToArray();
            bool otherRowsPreserved = otherRowsBefore.SequenceEqual(otherRowsAfter);
            bool updateOffsetOk = Math.Abs(agentsScroll.VerticalOffset - targetScroll) <= 1.0;
            var newFocusBtnUpdate = agentsDetails.Children.OfType<Button>().FirstOrDefault(b => (string)b.Tag == "w-run");
            bool updateFocusOk = System.Windows.Input.FocusManager.GetFocusedElement(desk) is Button restoredUpdate &&
                newFocusBtnUpdate is not null &&
                ReferenceEquals(restoredUpdate, newFocusBtnUpdate) &&
                !ReferenceEquals(restoredUpdate, focusBtnBeforeUpdate) &&
                (string)restoredUpdate.Tag == "w-run";
            Require(updateIdSetOk && updatedRunMovedTerminal && updatedRunStateOk && otherRowsPreserved && updateOffsetOk && updateFocusOk,
                $"Updated async feed restore failed (count={rowsAfterUpdate.Length}/{rowsBeforeUpdate.Length}, " +
                $"ids=[{DescribeIds(rowsAfterUpdate)}], expectedSet=[{DescribeIds(rowsBeforeUpdate)}], " +
                $"idSetOk={updateIdSetOk}, wRunTerminal={updatedRunMovedTerminal}, wRunStateOk={updatedRunStateOk}, " +
                $"otherRowsPreserved={otherRowsPreserved}, otherDiff={FirstRowDiff(otherRowsBefore, otherRowsAfter)}, " +
                $"offset={agentsScroll.VerticalOffset:F2}, target={targetScroll:F2}, scrollable={agentsScroll.ScrollableHeight:F2}, " +
                $"focus={DescribeFocus()}, liveNewFocus={updateFocusOk}).");

            // Held read on projA while switching to projB, and held read on projB while switching to projC (no feed).
            string feedB = AgentStatusStore.ResolveFeedDirectory(projB, agentsRoot);
            string hashB = AgentStatusStore.ComputeProjectHash(AgentStatusStore.CanonicalProjectPath(projB));
            Directory.CreateDirectory(feedB);
            File.WriteAllText(Path.Combine(feedB, "b-worker.json"),
                MakeJson(projB, hashB, "b-worker", "Project B Tester", "openai-codex", "gpt-5.3-codex", "Run B suite", "testing", "2026-12-29T15:29:40Z"));

            var gateA = new TaskCompletionSource();
            var startedA = new TaskCompletionSource();
            desk.agentReaderForQa = async (path, ts) =>
            {
                startedA.SetResult();
                await gateA.Task;
                return AgentStatusStore.ReadFeed(path, ts, agentsRoot);
            };
            var pendingA = desk.CheckAgentsStampForQa();
            await startedA.Task;
            desk.agentReaderForQa = null;
            await desk.OpenProjectForQa(projB, DataBridge.SnapshotAsync);
            Require(agentsDetails.Children.Count == 1 && AgentDetailText(desk).Contains("Project B Tester"),
                "Switching to projB did not clear projA rows immediately.");
            gateA.SetResult();
            await pendingA;
            Require(agentsDetails.Children.Count == 1 && AgentDetailText(desk).Contains("Project B Tester") &&
                    !AgentDetailText(desk).Contains("Valid Runner"),
                "Held read from projA republished over projB.");

            var gateB = new TaskCompletionSource();
            var startedB = new TaskCompletionSource();
            desk.agentReaderForQa = async (path, ts) =>
            {
                startedB.SetResult();
                await gateB.Task;
                return AgentStatusStore.ReadFeed(path, ts, agentsRoot);
            };
            var pendingB = desk.CheckAgentsStampForQa();
            await startedB.Task;
            desk.agentReaderForQa = null;
            await desk.OpenProjectForQa(projC, DataBridge.SnapshotAsync);
            Require(agentsDetails.Children.Count == 0 && agentsText.Text == "No agent status data connected.",
                "Switching to projC did not clear projB rows immediately.");
            gateB.SetResult();
            await pendingB;
            Require(agentsDetails.Children.Count == 0 && agentsText.Text == "No agent status data connected.",
                "Held read from projB republished over projC.");

            desk.Close();
            closed = true;
            Require(!desk.AgentPollingForQa, "Closed window polled agents.");
            File.WriteAllText(Path.Combine(output, "agents-status.txt"),
                "PASS: canonical hash, no-feed vs empty-feed, fresh/stale/terminal, rejected malicious/unknown inputs, 500px compact, 25 theme/layout combos, visibility polling gate, and held-read project switch fence.");
        }
        finally
        {
            MotionPolicy.TestEnabled = null;
            if (!closed) desk.Close();
        }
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