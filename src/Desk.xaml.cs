using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using Microsoft.Win32;
using ShapePath = System.Windows.Shapes.Path;

namespace ProjectProgress;

public partial class Desk : Window
{
    internal const string AgentPrompt = "Inspect this project and create or update docs/PROGRESS.md. List stable milestones with explicit Verified, In progress, or Planned status and cite a real test, log, or accepted review for each Verified item. Do not invent percentages or mark untested work Verified.";
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly DispatcherTimer projectTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer agentTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    // The note metadata seen before the latest read, so a change during that read is read again.
    private string? projectStamp, agentStamp;
    private bool projectReading, agentReading;
    private int projectFailures;
    private DateTime retryAfter = DateTime.MinValue;
#if QA_RENDER
    internal Func<DateTime>? retryClockForQa;
    internal Func<DateTime>? agentClockForQa;
    internal int AgentFileReadsForQa { get; private set; }
    internal string? agentsRootForQa;
    internal Func<string, DateTime, Task<AgentFeedSnapshot>>? agentReaderForQa;
#endif
    private DateTime RetryNow =>
#if QA_RENDER
        retryClockForQa?.Invoke() ??
#endif
        DateTime.UtcNow;
    private DateTime AgentNow =>
#if QA_RENDER
        agentClockForQa?.Invoke() ??
#endif
        DateTime.UtcNow;
    private enum ReadState { Absent, Reading, Current, Stale, Unavailable }
    private ReadState milestoneReadState, checkReadState;
    private (int Verified, int Active, int Planned)? checkCounts;
#if QA_RENDER
    internal Action<string>? SummaryWriterForQa;
#endif
    private Snapshot? snapshot;
    private AgentFeedSnapshot? agentSnapshot;
    private string? projectPath, ledgerPath;
    private long? lastStamp;
    private int selected = -1, projectRequest, checksRequest, agentsRequest, agentsExpandRequest, agentsRenderGeneration;
    private string? pendingAgentFocusId;
    private bool pendingAgentScrollFocus, hasPendingAgentViewState;
    private double pendingAgentScrollOffset;
    private bool compact;
    private Brush BrushFor(string key) => (Brush)FindResource(key);

    public Desk() : this(SettingsStore.Load(SettingsStore.DefaultPath), SettingsStore.DefaultPath) { }

    internal Desk(ViewSettings settings, string path)
    {
        viewSettings = settings;
        settingsPath = path;
        Themes.Apply(settings.Theme);
        InitializeComponent();
        timer.Tick += async (_, _) => await CheckStamp();
        projectTimer.Tick += async (_, _) => await PollProjectIfVisible();
        agentTimer.Tick += async (_, _) => await PollAgentsIfVisible();
        IsVisibleChanged +=(_, _) => { UpdateTimer(); if (!IsVisible) { StopThemeMotion(); StopLayoutMotion(); } };
        StateChanged += (_, _) => { UpdateTimer(); if (WindowState == WindowState.Minimized) { StopThemeMotion(); StopLayoutMotion(); } };
        Closed += (_, _) => { timer.Stop(); projectTimer.Stop(); agentTimer.Stop(); DetachMotion(); projectRequest++; checksRequest++; agentsRequest++; agentsRenderGeneration++; };
        ShowUnknown("Choose a project", "Select a local folder to read its recorded milestones from docs/PROGRESS.md.");
        InitializeSwitcher();
        AttachMotion();
    }
    internal void SetSnapshot(Snapshot data)
    {
        if (MotionActive) { StopThemeMotion(); StopLayoutMotion(); }
        if (snapshot?.Milestones is { } previous && selected >= 0 && selected < previous.Length && data.Milestones is not null)
        {
            var chosen = previous[selected];
            bool useId = !string.IsNullOrWhiteSpace(chosen.Id);
            bool Match(Milestone m) => useId
                ? string.Equals(m.Id, chosen.Id, StringComparison.Ordinal)
                : string.IsNullOrWhiteSpace(m.Id) && string.Equals(m.Title, chosen.Title, StringComparison.Ordinal);
            var matches = data.Milestones.Select((item, index) => (item, index)).Where(x => Match(x.item)).ToArray();
            selected = previous.Count(Match) == 1 && matches.Length == 1 ? matches[0].index : -1;
        }
        snapshot = data;
        milestoneReadState = ReadState.Current;
        ProjectTitle.Text = ProjectChip.Text = string.IsNullOrWhiteSpace(data.Title) ? "Local project" : data.Title;
        if (data.Milestones is null || data.Milestones.Length == 0)
        {
            ShowUnknown("Progress is unknown", string.IsNullOrWhiteSpace(data.Source) ? "Add a status table or checklist to docs/PROGRESS.md." : data.Source);
            return;
        }
        UnknownPanel.Visibility = Notice.Visibility = Visibility.Collapsed;
        ProgressSource.Text = data.Source ?? "";
        ProgressSource.Visibility = string.IsNullOrWhiteSpace(data.Source) ? Visibility.Collapsed : Visibility.Visible;
        int verified = data.Milestones.Count(m => m.Verified);
        ProgressCaption.Text = data.Truncated
            ? $"Partial data · {verified} recorded complete among {data.Milestones.Length} milestones read · overall progress unknown"
            : $"{verified} of {data.Milestones.Length} milestones · recorded complete";
        selected = Math.Clamp(selected, -1, data.Milestones.Length - 1);
        if (viewSettings.Layout != LayoutMode.Focus && selected < 0) selected = 0;
        DrawTrack(verified, data.Milestones.Length);
        RenderRows();
    }

    private void ShowUnknown(string title, string message)
    {
        selected = -1;
        Rows.Children.Clear();
        ProgressSource.Text = "";
        ProgressSource.Visibility = Visibility.Collapsed;
        milestoneReadState = ReadState.Unavailable;
        ProgressCaption.Text = "Progress unknown";
        DrawTrack(0, 0);
        UnknownTitle.Text = title;
        UnknownText.Text = message;
        UnknownPanel.Visibility = Visibility.Visible;
    }

    private void DrawTrack(int verified, int total)
    {
        // A bar over partial data would read as exact completion. Theme and motion redraws pass through here too.
        if (snapshot?.Truncated == true) total = 0;
        Track.Visibility = total == 0 ? Visibility.Collapsed : Visibility.Visible;
        Track.Children.Clear();
        Track.ColumnDefinitions.Clear();
        const int parts = 10;
        double fill = total == 0 ? 0 : verified * parts / (double)total;
        for (int i = 0; i < parts; i++)
        {
            Track.ColumnDefinitions.Add(new ColumnDefinition());
            double fraction = Math.Clamp(fill - i, 0, 1);
            FrameworkElement part;
            if (fraction > 0 && fraction < 1)
            {
                var split = new Grid();
                split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fraction, GridUnitType.Star) });
                split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - fraction, GridUnitType.Star) });
                split.Children.Add(new Border { Background = BrushFor("ProgressBrush"), CornerRadius = new CornerRadius(3, 0, 0, 3) });
                var rest = new Border { Background = BrushFor("RuleBrush"), CornerRadius = new CornerRadius(0, 3, 3, 0) };
                Grid.SetColumn(rest, 1); split.Children.Add(rest); part = split;
            }
            else part = new Border { Background = BrushFor(fraction >= 1 ? "ProgressBrush" : "RuleBrush"), CornerRadius = new CornerRadius(3) };
            part.Margin = new Thickness(0, 0, i == parts - 1 ? 0 : 3, 0);
            Grid.SetColumn(part, i); Track.Children.Add(part);
        }
        System.Windows.Automation.AutomationProperties.SetName(Track, total == 0 ? "Progress unknown" : $"{verified} of {total} milestones recorded complete");
    }
    internal void SelectRow(int index)
    {
        if (MotionActive) { StopThemeMotion(); StopLayoutMotion(); }
        if (snapshot is null || index < 0 || index >= snapshot.Milestones.Length) return;
        int previous = selected;
        selected = viewSettings.Layout == LayoutMode.Focus && previous == index ? -1 : index;
        if (viewSettings.Layout != LayoutMode.Focus) { RenderRows(); return; }
        if (Rows.Children.Count != snapshot.Milestones.Length) { RenderRows(); return; }
        if (previous >= 0) ReplaceRow(previous);
        if (selected >= 0 && selected != previous) ReplaceRow(selected);
    }

    private void RenderRows()
    {
        Rows.Children.Clear();
        layoutItems.Clear();
        selectedButton = null;
        if (snapshot is null || snapshot.Milestones.Length == 0) return;
        if (viewSettings.Layout != LayoutMode.Focus && selected < 0) selected = 0;
        switch (viewSettings.Layout)
        {
            case LayoutMode.Focus:
                for (int i = 0; i < snapshot.Milestones.Length; i++) Rows.Children.Add(BuildRow(i));
                break;
            case LayoutMode.Ledger: RenderLedger(); break;
            case LayoutMode.Split: RenderSplit(); break;
            case LayoutMode.Timeline: RenderTimeline(); break;
            case LayoutMode.Board: RenderBoard(); break;
        }
    }
    private void ReplaceRow(int index)
    {
        Rows.Children.RemoveAt(index);
        Rows.Children.Insert(index, BuildRow(index));
    }

    private static string DisplayStatus(Milestone milestone) =>
        string.IsNullOrWhiteSpace(milestone.Status) ? "Unknown" : milestone.Status;

    private Border BuildRow(int index)
    {
        var milestone = snapshot!.Milestones[index];
        bool expanded = selected == index;
        var row = new Grid { Margin = new Thickness(10, 0, 9, 0), MinHeight = 37 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(29) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        if (!compact) row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        row.Children.Add(MakeStatusIcon(milestone.Verified, milestone.Status));
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 5, 8, 5) };
        labels.Children.Add(new TextBlock { Text = milestone.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        string status = DisplayStatus(milestone);
        if (compact) labels.Children.Add(new TextBlock { Text = status, FontSize = 12, Foreground = BrushFor("SecondaryBrush"), Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(labels, 1); row.Children.Add(labels);
        if (!compact)
        {
            var statusText = new TextBlock { Text = status, Foreground = BrushFor("SecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
            Grid.SetColumn(statusText, 2); row.Children.Add(statusText);
        }
        var arrow = new ShapePath
        {
            Data = Geometry.Parse(expanded ? "M 1,3 L 5,7 9,3" : "M 3,1 L 7,5 3,9"),
            Stroke = BrushFor("SecondaryBrush"), StrokeThickness = 1.25, Width = 10, Height = 10,
            Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(arrow, row.ColumnDefinitions.Count - 1); row.Children.Add(arrow);
        var button = new Button { Style = (Style)FindResource("RowAction"), Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        RegisterLayoutItem(index, button);
        System.Windows.Automation.AutomationProperties.SetName(button, $"{milestone.Title}, {status}, {(expanded ? "expanded" : "collapsed")}");
        button.Click += (_, _) =>
        {
            SelectRow(index);
            if (Rows.Children[index] is Border b && b.Child is StackPanel group && group.Children[0] is Button replacement)
                replacement.Focus();
        };
        var group = new StackPanel();
        group.Children.Add(button);
        if (expanded)
        {
            var evidence = new StackPanel { Margin = new Thickness(39, 3, 18, 14) };

            evidence.Children.Add(new TextBlock { Text = "Evidence", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = BrushFor("SecondaryBrush"), Margin = new Thickness(0, 0, 0, 4) });
            evidence.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(milestone.Evidence) ? "No evidence recorded for this milestone." : milestone.Evidence,
                FontSize = 14, LineHeight = 21, TextWrapping = TextWrapping.Wrap
            });
            group.Children.Add(evidence);
        }
        return new Border
        {
            Background = expanded ? BrushFor("SelectionBrush") : Brushes.Transparent,
            BorderBrush = expanded ? BrushFor("EdgeBrush") : BrushFor("RuleBrush"),
            BorderThickness = expanded ? new Thickness(1) : new Thickness(0, 0, 0, 1),
            CornerRadius = expanded ? new CornerRadius(8) : new CornerRadius(0),
            Child = group
        };
    }

    private FrameworkElement MakeStatusIcon(bool verified, string? status)
    {
        var canvas = new Canvas { Width = 17, Height = 17, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        canvas.Children.Add(new Ellipse
        {
            Width = 16, Height = 16, Fill = verified ? BrushFor("SecondaryBrush") : Brushes.Transparent,
            Stroke = verified ? BrushFor("SecondaryBrush") : BrushFor("SecondaryBrush"), StrokeThickness = 1
        });
        if (verified)
        {
            var check = new ShapePath { Data = Geometry.Parse("M 0,4 L 3,7 9,1"), Stroke = BrushFor("CanvasBrush"), StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            Canvas.SetLeft(check, 3.5); Canvas.SetTop(check, 4); canvas.Children.Add(check);
        }
        else if (string.Equals(status, "In progress", StringComparison.OrdinalIgnoreCase))
        {
            var dot = new Ellipse { Width = 6, Height = 6, Fill = BrushFor("SecondaryBrush") };
            Canvas.SetLeft(dot, 5); Canvas.SetTop(dot, 5); canvas.Children.Add(dot);
        }
        return canvas;
    }

    // A background read keeps the current view until its result arrives.
    private async Task LoadProject(bool background = false)
    {
        string? path = projectPath;
        if (path is null) return;
        int request = ++projectRequest;
        projectReading = true;
        milestoneReadState = ReadState.Reading;
        if (!background)
        {
            RefreshControl.IsEnabled = false;
            Rows.Children.Clear();
            UnknownPanel.Visibility = Visibility.Collapsed;
            ProgressSource.Text = "";
            ProgressSource.Visibility = Visibility.Collapsed;
            ProgressCaption.Text = "Reading local milestones";
            DrawTrack(0, 0);
        }
        try
        {
            string stamp = ProjectFingerprint(path);
            projectStamp = stamp;
#if QA_RENDER
            var data = await (snapshotReaderForQa ?? DataBridge.SnapshotAsync)(path);
#else
            var data = await DataBridge.SnapshotAsync(path);
#endif
            if (request != projectRequest) return;
            projectFailures = 0; retryAfter = DateTime.MinValue;
            if (!background) SetSnapshot(data);
            else if (!SameSnapshot(snapshot, data)) UpdateSnapshot(data);
            else milestoneReadState = data.Milestones is { Length: > 0 } ? ReadState.Current : ReadState.Unavailable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            if (request == projectRequest)
            {
                projectFailures = Math.Min(projectFailures + 1, 5);
                retryAfter = RetryNow.AddSeconds(Math.Min(5 * (1 << (projectFailures - 1)), 60));
                snapshot = null;
                ShowUnknown("Progress is unknown", DataBridge.SnapshotFailureMessage(ex));
            }
        }
        finally
        {
            if (request == projectRequest) { projectReading = false; RefreshControl.IsEnabled = true; }
        }
    }

    private static bool SameSnapshot(Snapshot? a, Snapshot b) =>
        a is not null && a.Title == b.Title && a.Source == b.Source && a.Truncated == b.Truncated &&
        a.Milestones is not null && b.Milestones is not null && a.Milestones.SequenceEqual(b.Milestones);

    private void UpdateSnapshot(Snapshot data)
    {
        bool focused = Rows.IsKeyboardFocusWithin;
        double? listOffset = Rows.Children.OfType<ScrollViewer>().FirstOrDefault()?.VerticalOffset;
        SetSnapshot(data);
        if (listOffset is double offset) Rows.Children.OfType<ScrollViewer>().FirstOrDefault()?.ScrollToVerticalOffset(offset);
        if (focused) Dispatcher.BeginInvoke(new Action(() => selectedButton?.Focus()));
    }

    private async Task PollProjectIfVisible()
    {
        if (IsVisible && WindowState != WindowState.Minimized) await CheckProjectStamp();
    }

    private async Task CheckProjectStamp()
    {
        // Skipping while a read runs coalesces changes and never discards that read's result.
        if (projectPath is null || projectReading) return;
        string stamp = ProjectFingerprint(projectPath);
        if (stamp != projectStamp)
        {
            projectFailures = 0; retryAfter = DateTime.MinValue;
            await LoadProject(background: true);
        }
        else if (projectFailures > 0 && RetryNow >= retryAfter) await LoadProject(background: true);
    }

    // Metadata only, for every file the helper may choose. Links are noted, never followed.
    private static string ProjectFingerprint(string project)
    {
        try { DataBridge.LocalPath(project); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unavailable:" + ex.GetType().Name; }
        return string.Join("|", new[] { "docs/PROGRESS.md", "PROGRESS.md", "docs/ROADMAP.md", "ROADMAP.md" }
            .Select(name => NoteStamp(project, name)));
    }

    private static string NoteStamp(string project, string name)
    {
        try
        {
            string path = project;
            FileInfo info = null!;
            foreach (string part in name.Split('/'))
            {
                path = Path.Combine(path, part);
                info = new FileInfo(path);
                if ((int)info.Attributes == -1) return "missing";
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return "link";
            }
            return (info.Attributes & FileAttributes.Directory) != 0
                ? "folder"
                : $"{info.Length},{info.LastWriteTimeUtc.Ticks},{info.CreationTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unavailable:" + ex.GetType().Name; }
    }

    private async Task OpenProject(string folder)
    {
        string nextProject = DataBridge.LocalPath(folder);
        bool switching = !string.Equals(projectPath, nextProject, StringComparison.OrdinalIgnoreCase);
        if (switching)
        {
            ResetChecks();
            ResetAgentsForProjectSwitch();
        }
        projectPath = nextProject;
        projectFailures = 0; retryAfter = DateTime.MinValue;
        selected = -1; snapshot = null;
        ProjectTitle.Text = ProjectChip.Text = new DirectoryInfo(projectPath).Name;
        Notice.Visibility = Visibility.Collapsed;
        UpdateTimer();
        await LoadProject();
        if (AgentsPanel.Visibility == Visibility.Visible)
            await LoadAgents(background: false);
    }

#if QA_RENDER
    private Func<string, Task<Snapshot>>? snapshotReaderForQa;
    internal Task OpenProjectForQa(string folder, Func<string, Task<Snapshot>> reader)
    {
        snapshotReaderForQa = reader;
        return OpenProject(folder);
    }
    internal Task CheckProjectStampForQa() => CheckProjectStamp();
    internal Task PollProjectForQa() => PollProjectIfVisible();
    internal Task ManualProjectForQa()
    {
        projectFailures = 0; retryAfter = DateTime.MinValue;
        return LoadProject();
    }
    internal bool ProjectPollingForQa => projectTimer.IsEnabled;
    internal Task ToggleAgentsForQa(bool visible) => SetAgentsPanelVisible(visible);
    internal Task CheckAgentsStampForQa() => CheckAgentStamp();
    internal Task PollAgentsForQa() => PollAgentsIfVisible();
    internal Task RefreshAgentsForQa() => LoadAgents(background: false, force: true);
    internal bool AgentPollingForQa => agentTimer.IsEnabled;
#endif

    private async void ChooseProject(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a local project folder", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        try { await OpenProject(dialog.FolderName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { ShowNotice(ex.Message); }
    }

    private async void RefreshProject(object sender, RoutedEventArgs e)
    {
        if (projectPath is null) { ChooseProject(sender, e); return; }
        projectFailures = 0; retryAfter = DateTime.MinValue;
        await LoadProject();
        if (ledgerPath is not null) await LoadChecks();
        if (AgentsPanel.Visibility == Visibility.Visible) await LoadAgents(background: false, force: true);
    }

    private async void ToggleAgents(object sender, RoutedEventArgs e) =>
        await SetAgentsPanelVisible(AgentsPanel.Visibility != Visibility.Visible);

    private async void RefreshAgents(object sender, RoutedEventArgs e)
    {
        if (projectPath is null) { ShowAgentsNoProject(); return; }
        await LoadAgents(background: false, force: true);
    }

    private async Task SetAgentsPanelVisible(bool visible)
    {
        AgentsPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible) AgentsControl.SetResourceReference(BackgroundProperty, "SelectionBrush");
        else AgentsControl.ClearValue(BackgroundProperty);
        System.Windows.Automation.AutomationProperties.SetName(AgentsControl, visible ? "Hide agents panel" : "Show agents panel");
        if (!visible)
        {
            agentsExpandRequest++;
            agentsRequest++;
            agentReading = false;
            ClearPendingAgentViewState();
            AgentsRefreshControl.IsEnabled = true;
            UpdateTimer();
            return;
        }
        int expandToken = ++agentsExpandRequest;
        UpdateTimer();
        if (projectPath is null) ShowAgentsNoProject();
        else await LoadAgents(background: false);
        if (expandToken != agentsExpandRequest || AgentsPanel.Visibility != Visibility.Visible)
            return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (expandToken == agentsExpandRequest && AgentsPanel.Visibility == Visibility.Visible)
                BringAgentsPanelIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void BringAgentsPanelIntoView()
    {
        if (AgentsPanel.Visibility != Visibility.Visible) return;
        AgentsPanel.UpdateLayout();
        if (AgentsPanel.ActualHeight <= 0) return;
        if (AgentsDetails.Children.Count > 0 && AgentsDetails.Children[0] is FrameworkElement firstCard)
        {
            AgentsDetailScroll.ScrollToTop();
            AgentsDetailScroll.UpdateLayout();
            double targetBottom = AgentsPanel.ActualHeight;
            if (Scroller.ViewportHeight > 0 && AgentsPanel.ActualHeight > Scroller.ViewportHeight)
            {
                var cardRect = firstCard.TransformToAncestor(AgentsPanel)
                    .TransformBounds(new Rect(0, 0, firstCard.ActualWidth, firstCard.ActualHeight));
                targetBottom = Math.Min(AgentsPanel.ActualHeight, Math.Max(0, cardRect.Bottom + 4));
            }
            AgentsPanel.BringIntoView(new Rect(0, 0, AgentsPanel.ActualWidth, targetBottom));
        }
        else
        {
            AgentsPanel.BringIntoView();
        }
    }

    private void ClearPendingAgentViewState()
    {
        hasPendingAgentViewState = false;
        pendingAgentFocusId = null;
        pendingAgentScrollFocus = false;
        pendingAgentScrollOffset = 0;
    }

    private void SetAgentsReadingState()
    {
        agentSnapshot = new AgentFeedSnapshot(
            AgentFeedKind.Reading,
            "",
            "Reading local agent status metadata · no current claim.",
            "",
            Array.Empty<AgentStatusRecord>(),
            Array.Empty<AgentFeedWarning>(),
            AgentNow);
        ClearAgentDetails();
        AgentsSourceText.Text = "";
        AgentsSourceText.Visibility = Visibility.Collapsed;
        AgentsWarningText.Text = "";
        AgentsWarningText.Visibility = Visibility.Collapsed;
        AgentsText.Text = agentSnapshot.Summary;
    }

    private void ResetAgentsForProjectSwitch()
    {
        agentsExpandRequest++;
        agentsRequest++;
        agentStamp = null;
        agentReading = false;
        agentSnapshot = null;
        ClearPendingAgentViewState();
        AgentsRefreshControl.IsEnabled = true;
        ClearAgentDetails();
        AgentsSourceText.Text = "";
        AgentsSourceText.Visibility = Visibility.Collapsed;
        AgentsWarningText.Text = "";
        AgentsWarningText.Visibility = Visibility.Collapsed;
        AgentsText.Text = AgentsPanel.Visibility == Visibility.Visible
            ? "Reading local agent status metadata · no current claim."
            : "No project selected. Choose a local project folder to view its agent status feed.";
    }

    private void ShowAgentsNoProject()
    {
        agentsRequest++;
        agentStamp = null;
        agentSnapshot = null;
        ClearPendingAgentViewState();
        ClearAgentDetails();
        AgentsSourceText.Text = "";
        AgentsSourceText.Visibility = Visibility.Collapsed;
        AgentsWarningText.Text = "";
        AgentsWarningText.Visibility = Visibility.Collapsed;
        AgentsText.Text = "No project selected. Choose a local project folder to view its agent status feed.";
    }

    private async Task LoadAgents(bool background = false, bool force = false)
    {
        string? path = projectPath;
        if (path is null) { ShowAgentsNoProject(); return; }
        if (AgentsPanel.Visibility != Visibility.Visible) return;
        int request = ++agentsRequest;
        agentReading = true;
        if (!hasPendingAgentViewState && agentSnapshot is { Kind: AgentFeedKind.Loaded } && AgentsDetails.Children.Count > 0)
        {
            var focusedEl = FocusManager.GetFocusedElement(this) as FrameworkElement ?? Keyboard.FocusedElement as FrameworkElement;
            string? focusedId = focusedEl is not null && AgentsDetails.IsAncestorOf(focusedEl) ? focusedEl.Tag as string : null;
            bool scrollFocused = focusedId is null &&
                (AgentsDetailScroll.IsKeyboardFocusWithin || ReferenceEquals(focusedEl, AgentsDetailScroll));
            pendingAgentFocusId = focusedId;
            pendingAgentScrollFocus = scrollFocused;
            pendingAgentScrollOffset = AgentsDetailScroll.VerticalOffset;
            hasPendingAgentViewState = true;
        }
        if (!background)
            AgentsRefreshControl.IsEnabled = false;
        SetAgentsReadingState();
        try
        {
            DateTime nowUtc = AgentNow;
#if QA_RENDER
            if (agentReaderForQa is null) AgentFileReadsForQa++;
            string stamp = agentReaderForQa is null
                ? AgentStatusStore.AgentFeedFingerprint(path, agentsRootForQa)
                : "qa:" + nowUtc.Ticks;
            var feed = agentReaderForQa is not null
                ? await agentReaderForQa(path, nowUtc)
                : await Task.Run(() => AgentStatusStore.ReadFeed(path, nowUtc, agentsRootForQa));
#else
            string stamp = AgentStatusStore.AgentFeedFingerprint(path);
            var feed = await Task.Run(() => AgentStatusStore.ReadFeed(path, nowUtc));
#endif
            if (request != agentsRequest || !string.Equals(projectPath, path, StringComparison.Ordinal) ||
                AgentsPanel.Visibility != Visibility.Visible)
                return;
            agentStamp = stamp;
            RenderAgentFeed(feed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException or ArgumentException)
        {
            if (request == agentsRequest && string.Equals(projectPath, path, StringComparison.Ordinal) &&
                AgentsPanel.Visibility == Visibility.Visible)
            {
                ClearPendingAgentViewState();
                agentStamp = null;
                RenderAgentFeed(new AgentFeedSnapshot(
                    AgentFeedKind.Unavailable,
                    "",
                    "Agent status unavailable.",
                    ex.Message,
                    Array.Empty<AgentStatusRecord>(),
                    Array.Empty<AgentFeedWarning>(),
                    AgentNow));
            }
        }
        finally
        {
            if (request == agentsRequest)
            {
                agentReading = false;
                AgentsRefreshControl.IsEnabled = true;
            }
        }
    }

    private async Task PollAgentsIfVisible()
    {
        if (IsVisible && WindowState != WindowState.Minimized && AgentsPanel.Visibility == Visibility.Visible)
            await CheckAgentStamp();
    }

    private async Task CheckAgentStamp()
    {
        if (projectPath is null || agentReading || AgentsPanel.Visibility != Visibility.Visible) return;
#if QA_RENDER
        if (agentReaderForQa is not null)
        {
            await LoadAgents(background: true);
            return;
        }
        string stamp = AgentStatusStore.AgentFeedFingerprint(projectPath, agentsRootForQa);
#else
        string stamp = AgentStatusStore.AgentFeedFingerprint(projectPath);
#endif
        if (stamp != agentStamp ||
            agentSnapshot?.Warnings.Any(w => w.Reason == "Future observedAt timestamp rejected.") == true)
        {
            await LoadAgents(background: true);
            return;
        }
        if (agentSnapshot is { Kind: AgentFeedKind.Loaded } current)
        {
            var reevaluated = AgentStatusStore.ReevaluateFreshness(current, AgentNow);
            if (NeedsAgentUiRefresh(current, reevaluated))
                RenderAgentFeed(reevaluated);
        }
    }

    private static bool NeedsAgentUiRefresh(AgentFeedSnapshot? previous, AgentFeedSnapshot next)
    {
        if (previous is null) return true;
        if (previous.Kind != next.Kind || previous.Summary != next.Summary || previous.Detail != next.Detail)
            return true;
        if (!previous.Warnings.SequenceEqual(next.Warnings))
            return true;
        if (previous.Records.Length != next.Records.Length)
            return true;
        for (int i = 0; i < previous.Records.Length; i++)
        {
            var a = previous.Records[i];
            var b = next.Records[i];
            if (a != b) return true;
            if (AgentStatusStore.DisplayFreshnessLine(a, previous.EvaluatedAtUtc) !=
                AgentStatusStore.DisplayFreshnessLine(b, next.EvaluatedAtUtc))
                return true;
        }
        return false;
    }

    private void RenderAgentFeed(AgentFeedSnapshot feed)
    {
        if (!NeedsAgentUiRefresh(agentSnapshot, feed))
        {
            ClearPendingAgentViewState();
            agentSnapshot = feed;
            return;
        }

        string? focusedAgentId;
        bool scrollFocused;
        double scrollOffset;
        if (hasPendingAgentViewState)
        {
            focusedAgentId = pendingAgentFocusId;
            scrollFocused = pendingAgentScrollFocus;
            scrollOffset = pendingAgentScrollOffset;
            ClearPendingAgentViewState();
        }
        else
        {
            var focusedEl = FocusManager.GetFocusedElement(this) as FrameworkElement ?? Keyboard.FocusedElement as FrameworkElement;
            focusedAgentId = focusedEl is not null && AgentsDetails.IsAncestorOf(focusedEl) ? focusedEl.Tag as string : null;
            scrollFocused = IsAgentScrollFocused(focusedEl, focusedAgentId);
            scrollOffset = AgentsDetailScroll.VerticalOffset;
        }

        agentSnapshot = feed;
        AgentsText.Text = feed.Summary;
        AgentsSourceText.Text = feed.Detail;
        AgentsSourceText.Visibility = string.IsNullOrWhiteSpace(feed.Detail) ? Visibility.Collapsed : Visibility.Visible;

        if (feed.Warnings.Length > 0 && feed.Kind == AgentFeedKind.Loaded)
        {
            AgentsWarningText.Text = feed.Warnings.Length == 1
                ? $"Ignored malformed status file ({feed.Warnings[0].FileName}: {feed.Warnings[0].Reason})."
                : $"Ignored {feed.Warnings.Length} malformed status files (first: {feed.Warnings[0].FileName}: {feed.Warnings[0].Reason}).";
            AgentsWarningText.Visibility = Visibility.Visible;
        }
        else
        {
            AgentsWarningText.Text = "";
            AgentsWarningText.Visibility = Visibility.Collapsed;
        }

        if (feed.Records.Length == 0)
        {
            ClearAgentDetails();
            return;
        }

        int renderGeneration = ++agentsRenderGeneration;
        AgentsDetails.Children.Clear();
        Button? focusTarget = null;
        foreach (var record in feed.Records)
        {
            var rowButton = BuildAgentRow(record, feed.EvaluatedAtUtc);
            if (focusedAgentId is not null && string.Equals(record.AgentId, focusedAgentId, StringComparison.Ordinal))
                focusTarget = rowButton;
            AgentsDetails.Children.Add(rowButton);
        }
        AgentsDetailScroll.Visibility = Visibility.Visible;
        AgentsDetailScroll.ScrollToVerticalOffset(scrollOffset);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (renderGeneration == agentsRenderGeneration &&
                AgentsPanel.Visibility == Visibility.Visible &&
                AgentsDetailScroll.Visibility == Visibility.Visible)
                AgentsDetailScroll.ScrollToVerticalOffset(scrollOffset);
        }));

        bool canRestoreFocus = CanRestoreAgentFocus();
        if (canRestoreFocus && focusTarget is not null)
        {
            FocusManager.SetFocusedElement(this, focusTarget);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (renderGeneration == agentsRenderGeneration &&
                    AgentsPanel.Visibility == Visibility.Visible &&
                    AgentsDetails.Children.Contains(focusTarget) &&
                    CanRestoreAgentFocus(allowTarget: focusTarget))
                {
                    FocusManager.SetFocusedElement(this, focusTarget);
                    focusTarget.Focus();
                }
            }));
        }
        else if (canRestoreFocus && scrollFocused)
        {
            FocusManager.SetFocusedElement(this, AgentsDetailScroll);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (renderGeneration == agentsRenderGeneration &&
                    AgentsPanel.Visibility == Visibility.Visible &&
                    AgentsDetailScroll.Visibility == Visibility.Visible &&
                    CanRestoreAgentFocus(allowTarget: AgentsDetailScroll))
                {
                    FocusManager.SetFocusedElement(this, AgentsDetailScroll);
                    AgentsDetailScroll.Focus();
                }
            }));
        }
    }

    private bool IsAgentScrollFocused(FrameworkElement? focusedEl, string? focusedAgentId) =>
        focusedAgentId is null &&
        (AgentsDetailScroll.IsKeyboardFocusWithin || ReferenceEquals(focusedEl, AgentsDetailScroll));

    private bool CanRestoreAgentFocus(FrameworkElement? allowTarget = null)
    {
        var currentObj = FocusManager.GetFocusedElement(this);
        if (currentObj is null) return true;
        if (allowTarget is not null && ReferenceEquals(currentObj, allowTarget)) return true;
        if (ReferenceEquals(currentObj, this) || ReferenceEquals(currentObj, Scroller) || ReferenceEquals(currentObj, AgentsDetailScroll))
            return true;
        if (currentObj is Visual visual)
            return !IsAncestorOf(visual);
        return false;
    }

    private Button BuildAgentRow(AgentStatusRecord record, DateTime nowUtc)
    {
        string badgeText = AgentStatusStore.DisplayStateBadge(record);
        string freshnessLine = AgentStatusStore.DisplayFreshnessLine(record, nowUtc);
        string providerModel = string.IsNullOrWhiteSpace(record.Model)
            ? record.Provider
            : $"{record.Provider} · {record.Model}";

        var card = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        card.SetResourceReference(Border.BackgroundProperty, record.IsStale ? "CanvasBrush" : "SelectionBrush");
        card.SetResourceReference(Border.BorderBrushProperty, record.IsStale || record.State == AgentState.Failed ? "EdgeBrush" : "RuleBrush");

        var content = new StackPanel();
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new Grid { VerticalAlignment = VerticalAlignment.Center };
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var indicator = MakeAgentStateIndicator(record);
        left.Children.Add(indicator);
        var nameBlock = new TextBlock
        {
            Text = record.AgentName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        nameBlock.SetResourceReference(TextBlock.ForegroundProperty, record.IsStale ? "SecondaryBrush" : "PrimaryBrush");
        Grid.SetColumn(nameBlock, 1);
        left.Children.Add(nameBlock);
        header.Children.Add(left);

        var badgeBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        badgeBorder.SetResourceReference(Border.BackgroundProperty, "ChromeBrush");
        bool freshRunningOrTesting = !record.IsStale && record.State is AgentState.Running or AgentState.Testing;
        bool freshWaiting = !record.IsStale && record.State == AgentState.Waiting;
        badgeBorder.SetResourceReference(Border.BorderBrushProperty,
            freshRunningOrTesting ? "ProgressBrush" : freshWaiting ? "FocusBrush" : "EdgeBrush");

        var badgeLabel = new TextBlock
        {
            Text = badgeText,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold
        };
        badgeLabel.SetResourceReference(TextBlock.ForegroundProperty,
            freshRunningOrTesting ? "ProgressBrush" :
            !record.IsStale && record.State is AgentState.Waiting or AgentState.Complete or AgentState.Failed ? "PrimaryBrush" :
            "SecondaryBrush");
        badgeBorder.Child = badgeLabel;
        Grid.SetColumn(badgeBorder, 1);
        header.Children.Add(badgeBorder);
        content.Children.Add(header);

        var taskBlock = new TextBlock
        {
            Text = record.Task,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        taskBlock.SetResourceReference(TextBlock.ForegroundProperty, record.IsStale ? "SecondaryBrush" : "PrimaryBrush");
        content.Children.Add(taskBlock);

        var providerBlock = new TextBlock
        {
            Text = providerModel,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        providerBlock.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryBrush");
        content.Children.Add(providerBlock);

        var timeBlock = new TextBlock
        {
            Text = freshnessLine,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        timeBlock.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryBrush");
        content.Children.Add(timeBlock);

        card.Child = content;
        var button = new Button
        {
            Style = (Style)FindResource("RowAction"),
            Content = card,
            Tag = record.AgentId,
            Margin = new Thickness(0, 0, 0, 5),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        System.Windows.Automation.AutomationProperties.SetName(button,
            $"{record.AgentName}, {badgeText}, {providerModel}, task {record.Task}, {freshnessLine}");
        return button;
    }

    private static FrameworkElement MakeAgentStateIndicator(AgentStatusRecord record)
    {
        var canvas = new Canvas { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        var ring = new Ellipse { Width = 11, Height = 11, StrokeThickness = 1.25 };
        if (record.IsStale)
        {
            ring.Fill = Brushes.Transparent;
            ring.SetResourceReference(Ellipse.StrokeProperty, "SecondaryBrush");
            canvas.Children.Add(ring);
            return canvas;
        }
        switch (record.State)
        {
            case AgentState.Running:
            case AgentState.Testing:
                ring.SetResourceReference(Ellipse.FillProperty, "ProgressBrush");
                ring.SetResourceReference(Ellipse.StrokeProperty, "ProgressBrush");
                canvas.Children.Add(ring);
                break;
            case AgentState.Waiting:
                ring.Fill = Brushes.Transparent;
                ring.SetResourceReference(Ellipse.StrokeProperty, "FocusBrush");
                canvas.Children.Add(ring);
                var dot = new Ellipse { Width = 5, Height = 5 };
                dot.SetResourceReference(Ellipse.FillProperty, "FocusBrush");
                Canvas.SetLeft(dot, 3);
                Canvas.SetTop(dot, 3);
                canvas.Children.Add(dot);
                break;
            case AgentState.Complete:
                ring.SetResourceReference(Ellipse.FillProperty, "SecondaryBrush");
                ring.SetResourceReference(Ellipse.StrokeProperty, "SecondaryBrush");
                canvas.Children.Add(ring);
                var check = new ShapePath
                {
                    Data = Geometry.Parse("M 0,3 L 2,5 6,0"),
                    StrokeThickness = 1.3,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                check.SetResourceReference(ShapePath.StrokeProperty, "CanvasBrush");
                Canvas.SetLeft(check, 2.5);
                Canvas.SetTop(check, 3);
                canvas.Children.Add(check);
                break;
            case AgentState.Failed:
                ring.Fill = Brushes.Transparent;
                ring.SetResourceReference(Ellipse.StrokeProperty, "PrimaryBrush");
                canvas.Children.Add(ring);
                var cross = new ShapePath
                {
                    Data = Geometry.Parse("M 0,0 L 4,4 M 4,0 L 0,4"),
                    StrokeThickness = 1.3,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                cross.SetResourceReference(ShapePath.StrokeProperty, "PrimaryBrush");
                Canvas.SetLeft(cross, 3.5);
                Canvas.SetTop(cross, 3.5);
                canvas.Children.Add(cross);
                break;
            default: // Queued
                ring.Fill = Brushes.Transparent;
                ring.SetResourceReference(Ellipse.StrokeProperty, "SecondaryBrush");
                canvas.Children.Add(ring);
                break;
        }
        return canvas;
    }

    private void ClearAgentDetails()
    {
        agentsRenderGeneration++;
        AgentsDetails.Children.Clear();
        AgentsDetailScroll.ScrollToTop();
        AgentsDetailScroll.Visibility = Visibility.Collapsed;
    }

    private void ToggleChecks(object sender, RoutedEventArgs e)
    {
        ChecksPanel.Visibility = ChecksPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (ChecksPanel.Visibility == Visibility.Visible) ChecksPanel.BringIntoView();
    }

    private async void ChooseLedger(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose an app status ledger", Filter = "Status ledger (*.tsv)|*.tsv", CheckFileExists = true };
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectProgress", "status");
        string bundled = Path.Combine(AppContext.BaseDirectory, "status");
        if (Directory.Exists(local)) dialog.InitialDirectory = local;
        else if (Directory.Exists(bundled)) dialog.InitialDirectory = bundled;
        if (dialog.ShowDialog(this) != true) return;
        await SelectLedger(dialog.FileName);
    }

    private async Task SelectLedger(string selection)
    {
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectProgress", "status");
        string bundled = Path.Combine(AppContext.BaseDirectory, "status");
        try
        {
            string path = DataBridge.LocalPath(selection);
            string? parent = Path.GetDirectoryName(path);
            if (!string.Equals(parent, Path.GetFullPath(local), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parent, Path.GetFullPath(bundled), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a ledger in the app's status folder.");
            ledgerPath = path; lastStamp = null;
            ClearCheckDetails();
            checkReadState = ReadState.Reading;
            ChecksText.Text = "Reading selected ledger.";
            await LoadChecks(); UpdateTimer();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            checksRequest++;
            ClearCheckDetails();
            checkReadState = ledgerPath is null ? ReadState.Unavailable : ReadState.Stale;
            ChecksText.Text = ledgerPath is null
                ? "Could not select that ledger. Choose a ledger in the app's status folder."
                : "Could not select that ledger. Previous ledger remains selected.";
        }
    }

#if QA_RENDER
    private Func<string, Task<ChecksResult>>? checksReaderForQa;
    internal Task LoadChecksForQa(string path, Func<string, Task<ChecksResult>> reader)
    {
        ledgerPath = path;
        lastStamp = null;
        checksReaderForQa = reader;
        return LoadChecks();
    }
    internal Task CheckLedgerStampForQa() => CheckLedgerStamp();
    internal Task ReloadChecksForQa() => LoadChecks();
    internal Task SelectLedgerForQa(string selection) => SelectLedger(selection);
    internal void ClearChecksForQa() => ResetChecks();
#endif

    private async Task LoadChecks()
    {
        string? path = ledgerPath;
        if (path is null) return;
        int request = ++checksRequest;
        checkReadState = ReadState.Reading;
        try
        {
            // The helper can read an older ledger before a replacement occurs. Record
            // the pre-read stamp so the next poll cannot mistake that result for the new file.
            long readStamp = File.GetLastWriteTimeUtc(path).Ticks;
#if QA_RENDER
            var result = await (checksReaderForQa ?? DataBridge.ChecksAsync)(path);
#else
            var result = await DataBridge.ChecksAsync(path);
#endif
            if (request != checksRequest) return;
            RenderCheckDetails(result);
            lastStamp = readStamp;
            ClearLedger.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { if (request == checksRequest) { lastStamp = null; ClearCheckDetails(); checkReadState = ReadState.Unavailable; ChecksText.Text = "Checks unavailable. " + ex.Message; ClearLedger.Visibility = Visibility.Visible; } }
    }

    private sealed record CheckDetail(string Milestone, string Title, string Status, string Evidence, string VerifiedAt);

    private void RenderCheckDetails(ChecksResult result)
    {
        static string Field(JsonElement row, string name)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var value) ||
                value.ValueKind != JsonValueKind.String)
                throw new JsonException("Invalid check details.");
            return value.GetString()!;
        }

        if (result.Checks.ValueKind != JsonValueKind.Array ||
            result.Checks.GetArrayLength() is < 1 or > 256)
            throw new JsonException("Invalid check details.");
        var details = new List<CheckDetail>();
        foreach (var check in result.Checks.EnumerateArray())
        {
            string milestone = Field(check, "milestone");
            string title = Field(check, "title");
            string status = Field(check, "status");
            if (string.IsNullOrWhiteSpace(milestone) || string.IsNullOrWhiteSpace(title) ||
                status is not ("active" or "planned" or "verified"))
                throw new JsonException("Invalid check details.");

            // Only show evidence labels returned as verified by the existing trusted reader.
            string evidence = status == "verified" ? Field(check, "evidence") : "";
            string verifiedAt = status == "verified" ? Field(check, "verified_at") : "";
            if (status == "verified" && (string.IsNullOrWhiteSpace(evidence) || string.IsNullOrWhiteSpace(verifiedAt)))
                throw new JsonException("Invalid verified check details.");
            details.Add(new(milestone, title, status, evidence, verifiedAt));
        }
        int verified = details.Count(check => check.Status == "verified");
        int active = details.Count(check => check.Status == "active");
        int planned = details.Count - verified - active;
        if (verified != result.Verified_Count || details.Count != result.Planned_Count)
            throw new JsonException("Inconsistent check counts.");

        // Keep the currently visible rows during a refresh until its current result is validated.
        var listOffset = ChecksDetailScroll.VerticalOffset;
        checkCounts = (verified, active, planned);
        checkReadState = ReadState.Current;
        ChecksText.Text = $"{verified} of {result.Planned_Count} checks verified · {active} active · {planned} planned" +
            (string.IsNullOrWhiteSpace(result.Updated_At) ? "" : $"\nUpdated {result.Updated_At}");
        ChecksDetails.Children.Clear();
        foreach (var group in details.GroupBy(row => row.Milestone, StringComparer.Ordinal))
        {
            var heading = Text(group.Key, 12, true, true);
            heading.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryBrush");
            heading.Margin = new Thickness(0, ChecksDetails.Children.Count == 0 ? 0 : 8, 0, 4);
            ChecksDetails.Children.Add(heading);
            // Put outstanding checks ahead of completed checks in each milestone.
            foreach (var detail in group.OrderBy(row => row.Status == "active" ? 0 : row.Status == "planned" ? 1 : 2))
            {
                string label = detail.Status == "verified" ? "Verified" : detail.Status == "active" ? "Active" : "Planned";
                var row = new StackPanel { Margin = new Thickness(0, 0, 0, 5) };
                var title = Text($"{label} · {detail.Title}", 13, false, true);
                title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
                row.Children.Add(title);
                if (detail.Status == "verified")
                {
                    var proof = Text($"{detail.Evidence} · {detail.VerifiedAt}", 12, true);
                    proof.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryBrush");
                    proof.Margin = new Thickness(0, 2, 0, 0);
                    row.Children.Add(proof);
                }
                ChecksDetails.Children.Add(row);
            }
        }
        ChecksDetailScroll.Visibility = Visibility.Visible;
        ChecksDetailScroll.ScrollToVerticalOffset(listOffset);
    }

    private void ClearCheckDetails()
    {
        ChecksDetails.Children.Clear();
        ChecksDetailScroll.ScrollToTop();
        ChecksDetailScroll.Visibility = Visibility.Collapsed;
    }

    private async Task CheckStamp()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        await CheckLedgerStamp();
    }

    private async Task CheckLedgerStamp()
    {
        if (ledgerPath is null) return;
        try
        {
            long stamp = File.GetLastWriteTimeUtc(ledgerPath).Ticks;
            if (stamp != lastStamp) await LoadChecks();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ClearCheckDetails(); checkReadState = ReadState.Unavailable; ChecksText.Text = "Checks unavailable. " + ex.Message; }
    }

    private void ClearChecks(object sender, RoutedEventArgs e) => ResetChecks();

    private void ResetChecks()
    {
        ledgerPath = null; lastStamp = null; checksRequest++;
        ClearCheckDetails();
        checkReadState = ReadState.Absent;
        ChecksText.Text = "No checks ledger configured.";
        ClearLedger.Visibility = Visibility.Collapsed; UpdateTimer();
    }

    private void UpdateTimer()
    {
        bool showing = IsVisible && WindowState != WindowState.Minimized;
        if (ledgerPath is not null && showing) timer.Start();
        else timer.Stop();
        if (projectPath is not null && showing) projectTimer.Start();
        else projectTimer.Stop();
        if (projectPath is not null && showing && AgentsPanel.Visibility == Visibility.Visible) agentTimer.Start();
        else agentTimer.Stop();
    }

    private void WindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MotionActive) { StopThemeMotion(); StopLayoutMotion(); }
        ApplyWidth(e.NewSize.Width);
    }

    internal void ApplyWidth(double width)
    {
        if (Track is null || Rows is null) return;
        bool next = width < 620;
        if (Brand is not null) Brand.Visibility = next ? Visibility.Collapsed : Visibility.Visible;
        Track.Width = width < 550 ? 105 : next ? 155 : 206;
        bool changed = compact != next;
        compact = next;
        if (changed && snapshot is not null) RenderRows();
    }

    private void ShowNotice(string text) { Notice.Text = text; Notice.Visibility = Visibility.Visible; }
    private static string FormatProgressSummary(ReadState milestones, int complete, int total, bool partial,
        ReadState checks, (int Verified, int Active, int Planned)? counts)
    {
        string milestoneLine = milestones switch
        {
            ReadState.Reading => "Milestones: reading.",
            ReadState.Current when total > 0 && partial => $"Milestones: {complete} of {total} read recorded complete (partial data; overall progress unknown).",
            ReadState.Current when total > 0 => $"Milestones: {complete} of {total} recorded complete.",
            _ => "Milestones: progress unknown."
        };
        string? checksLine = checks switch
        {
            ReadState.Current when counts is { } c => $"Checks: {c.Verified} of {c.Verified + c.Active + c.Planned} verified, {c.Active} active, {c.Planned} planned.",
            ReadState.Reading => "Checks: reading selected ledger.",
            ReadState.Stale => "Checks: replacement rejected. Previous ledger remains selected.",
            ReadState.Unavailable => "Checks: unavailable.",
            _ => null
        };
        return "Project progress\r\n" + milestoneLine + (checksLine is null ? "" : "\r\n" + checksLine);
    }

    private void CopySummary(object sender, RoutedEventArgs e)
    {
        var items = snapshot?.Milestones;
        string text = FormatProgressSummary(milestoneReadState, items?.Count(m => m.Verified) ?? 0,
            items?.Length ?? 0, snapshot?.Truncated == true, checkReadState, checkCounts);
        try
        {
#if QA_RENDER
            if (SummaryWriterForQa is { } writer) writer(text);
            else throw new InvalidOperationException("A fake clipboard writer is required in QA.");
#else
            Clipboard.SetText(text);
#endif
            CopySummaryFeedback.Text = "Summary copied.";
        }
        catch (ExternalException)
        {
            CopySummaryFeedback.Text = "Clipboard unavailable. Try again.";
        }
    }

    private void CopyPrompt(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(AgentPrompt); ShowNotice("Agent prompt copied."); }
        catch (COMException) { ShowNotice("Clipboard unavailable. Try again."); }
    }

    private void WindowHover(object sender, MouseEventArgs e)
    {
        if (sender is Button b) b.Background = BrushFor("SecondaryBrush");
    }
    private void WindowLeave(object sender, MouseEventArgs e) { if (sender is Button b) b.ClearValue(BackgroundProperty); }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void DragTitle(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current != sender)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase) return;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : null;
        }
        if (e.ClickCount == 2) { MaximizeWindow(sender, e); return; }
        if (e.LeftButton == MouseButtonState.Pressed)
            try { DragMove(); } catch (InvalidOperationException) { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    private void SourceReady(object? sender, EventArgs e)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        int preference = 2;
        _ = DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 33, ref preference, sizeof(int));
    }
}