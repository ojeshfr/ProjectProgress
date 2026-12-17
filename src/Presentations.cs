using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ProjectProgress;

public partial class Desk
{
    private ViewSettings viewSettings = ViewSettings.Default;
    private readonly string settingsPath;
    private bool updatingChoices;
    private Button? selectedButton;

    private void InitializeSwitcher()
    {
        for (int i = 0; i < Themes.All.Length; i++)
        {
            int theme = i + 1;
            var choice = new RadioButton { Content = Themes.All[i].Name, GroupName = "ThemeChoices", Style = (Style)FindResource("ChoiceButton") };
            AutomationProperties.SetName(choice, "Theme " + Themes.All[i].Name);
            choice.Checked += (_, _) => { if (!updatingChoices) ChangeTheme(theme); };
            ThemeChoices.Children.Add(choice);
        }
        foreach (LayoutMode layout in Enum.GetValues<LayoutMode>())
        {
            var choice = new RadioButton { Content = layout.ToString(), GroupName = "LayoutChoices", Style = (Style)FindResource("ChoiceButton") };
            AutomationProperties.SetName(choice, "Layout " + layout);
            choice.Checked += (_, _) => { if (!updatingChoices) ChangeLayout(layout); };
            LayoutChoices.Children.Add(choice);
        }
        UpdateChoices();
    }

    private void UpdateChoices()
    {
        updatingChoices = true;
        try
        {
            for (int i = 0; i < ThemeChoices.Children.Count; i++)
                ((RadioButton)ThemeChoices.Children[i]).IsChecked = viewSettings.Theme == i + 1;
            for (int i = 0; i < LayoutChoices.Children.Count; i++)
                ((RadioButton)LayoutChoices.Children[i]).IsChecked = (int)viewSettings.Layout == i + 1;
        }
        finally { updatingChoices = false; }
    }

    private void ChangeTheme(int theme)
    {
        if (viewSettings.Theme == theme) return;
        viewSettings = viewSettings with { Theme = theme };
        AnimateTheme(theme);
        if (snapshot is not null)
        {
            DrawTrack(snapshot.Milestones.Count(m => m.Verified), snapshot.Milestones.Length);
            RenderRows();
        }
        UpdateChoices();
        SaveSettings();
    }

    private void ChangeLayout(LayoutMode layout)
    {
        if (viewSettings.Layout == layout) return;
        var positions = CaptureLayoutPositions();
        StopThemeMotion(); StopLayoutMotion();
        viewSettings = viewSettings with { Layout = layout };
        if (layout != LayoutMode.Focus && selected < 0 && snapshot?.Milestones.Length > 0) selected = 0;
        RenderRows();
        AnimateLayout(positions);
        UpdateChoices();
        SaveSettings();
    }

    private void SaveSettings()
    {
        if (!SettingsStore.Save(settingsPath, viewSettings))
            ShowNotice("View settings could not be saved on this device.");
        else if (Notice.Visibility == Visibility.Visible)
            Notice.Visibility = Visibility.Collapsed;
    }

    private void ToggleSwitcher(object sender, RoutedEventArgs e) => SetSwitcher(SwitcherPanel.Visibility != Visibility.Visible);
    private void CloseSwitcher(object sender, RoutedEventArgs e) => SetSwitcher(false);

    internal void SetSwitcher(bool open, bool focus = true)
    {
        SwitcherPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!focus) return;
        if (open && ThemeChoices.Children.Count > 0)
            ((RadioButton)ThemeChoices.Children[viewSettings.Theme - 1]).Focus();
        else if (!open) ViewControl.Focus();
    }

    private void HandleViewKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SwitcherPanel.Visibility == Visibility.Visible)
        {
            SetSwitcher(false);
            e.Handled = true;
        }
    }

    private TextBlock Text(string value, double size = 13, bool muted = false, bool strong = false) => new()
    {
        Text = value, FontSize = size, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = BrushFor(muted ? "SecondaryBrush" : "PrimaryBrush"), TextWrapping = TextWrapping.Wrap
    };

    private Button Selectable(int index, FrameworkElement content, double minHeight = 36)
    {
        var item = snapshot!.Milestones[index];
        var button = new Button
        {
            Style = (Style)FindResource("RowAction"), Content = content, MinHeight = minHeight,
            Background = selected == index ? BrushFor("SelectionBrush") : Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        RegisterLayoutItem(index, button);
        AutomationProperties.SetName(button, $"{item.Title}, {(item.Verified ? "Verified" : item.Status)}");
        button.Click += (_, _) =>
        {
            bool focused = button.IsKeyboardFocusWithin;
            SelectRow(index);
            if (focused && selectedButton is not null)
                Dispatcher.BeginInvoke(new Action(() => selectedButton?.Focus()));
        };
        if (selected == index) selectedButton = button;
        return button;
    }

    private Button ListItem(int index, bool numbered, bool showStatus)
    {
        var m = snapshot!.Milestones[index];
        var grid = new Grid { Margin = new Thickness(9, 3, 8, 3), MinHeight = 31 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(numbered ? 35 : 26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        if (showStatus) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = numbered ? new GridLength(90) : GridLength.Auto });
        if (numbered)
        {
            var number = Text((index + 1).ToString("D2"), 12, true);
            number.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(number);
        }
        else
        {
            var icon = MakeStatusIcon(m.Verified, m.Status);
            icon.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(icon);
        }
        var name = Text(m.Title, 14, false, true);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(name, 1); grid.Children.Add(name);
        if (showStatus)
        {
            var status = Text(m.Verified ? "Verified" : m.Status, 12, true);
            status.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(status, 2); grid.Children.Add(status);
        }
        return Selectable(index, grid);
    }

    private Border Rule(double top = 0, double bottom = 0) => new()
    {
        Height = 1, Background = BrushFor("RuleBrush"), Margin = new Thickness(0, top, 0, bottom)
    };

    private Border EvidenceBlock(bool showTitle = true)
    {
        var panel = new StackPanel();
        if (snapshot is null || selected < 0 || selected >= snapshot.Milestones.Length)
            panel.Children.Add(Text("Select a milestone to read its evidence.", 13, true));
        else
        {
            var m = snapshot.Milestones[selected];
            if (showTitle) {
            panel.Children.Add(Text(m.Title, 17, false, true));
            panel.Children.Add(Text(m.Verified ? "Verified" : m.Status, 12, true));
            }
            panel.Children.Add(Rule(9, 9));
            panel.Children.Add(Text("Evidence", 12, true, true));
            var evidence = Text(string.IsNullOrWhiteSpace(m.Evidence) ? "No evidence recorded for this milestone." : m.Evidence, 14);
            evidence.LineHeight = 21; evidence.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(evidence);
        }
        return new Border
        {
            Background = BrushFor("SelectionBrush"), BorderBrush = BrushFor("EdgeBrush"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Child = panel
        };
    }

    private void RenderLedger()
    {
        var header = new Grid { Margin = new Thickness(10, 0, 10, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(35) });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        var n = Text("No.", 12, true, true); header.Children.Add(n);
        var title = Text("Milestone", 12, true, true); Grid.SetColumn(title, 1); header.Children.Add(title);
        var status = Text("Status", 12, true, true); Grid.SetColumn(status, 2); header.Children.Add(status);
        Rows.Children.Add(header); Rows.Children.Add(Rule());
        var list = new StackPanel();
        for (int i = 0; i < snapshot!.Milestones.Length; i++)
        {
            list.Children.Add(ListItem(i, true, true));
            list.Children.Add(Rule());
        }
        Rows.Children.Add(new ScrollViewer
        {
            Content = list, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Style = (Style)FindResource("DeskScroll")
        });
        var evidence = EvidenceBlock(); evidence.Margin = new Thickness(0, 14, 0, 0); Rows.Children.Add(evidence);
    }
    private void RenderSplit()
    {
        var list = new StackPanel();
        for (int i = 0; i < snapshot!.Milestones.Length; i++)
        {
            list.Children.Add(ListItem(i, false, false));
            list.Children.Add(Rule());
        }
        var evidence = EvidenceBlock();
        if (compact)
        {
            Rows.Children.Add(evidence); Rows.Children.Add(Rule(12, 8)); Rows.Children.Add(list);
            return;
        }
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(225) });
        split.ColumnDefinitions.Add(new ColumnDefinition());
        split.Children.Add(list);
        evidence.Margin = new Thickness(16, 0, 0, 0);
        evidence.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(evidence, 1); split.Children.Add(evidence);
        Rows.Children.Add(split);
    }

    private void RenderTimeline()
    {
        for (int i = 0; i < snapshot!.Milestones.Length; i++)
        {
            var m = snapshot.Milestones[i];
            var grid = new Grid { MinHeight = 43 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var rail = new Border
            {
                Width = 1, Background = BrushFor("EdgeBrush"), HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 18, 0, i == snapshot.Milestones.Length - 1 ? 18 : 0)
            };
            grid.Children.Add(rail);
            var icon = MakeStatusIcon(m.Verified, m.Status);
            icon.HorizontalAlignment = HorizontalAlignment.Center; icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Margin = new Thickness(0, 10, 0, 0); grid.Children.Add(icon);
            var body = new StackPanel();
            var label = new StackPanel { Margin = new Thickness(8, 5, 8, 5) };
            label.Children.Add(Text(m.Title, 14, false, true));
            label.Children.Add(Text(m.Verified ? "Verified" : m.Status, 12, true));
            body.Children.Add(Selectable(i, label, 40));
            if (selected == i)
            {
                var evidence = EvidenceBlock(false); evidence.Margin = new Thickness(0, 4, 0, 10); body.Children.Add(evidence);
            }
            Grid.SetColumn(body, 1); grid.Children.Add(body); Rows.Children.Add(grid);
        }
    }

    private void RenderBoard()
    {
        var groups = new[] { "Verified", "In progress", "Planned", "Other" };
        var lanes = new List<FrameworkElement>();
        foreach (string group in groups)
        {
            var indices = Enumerable.Range(0, snapshot!.Milestones.Length).Where(i =>
            {
                var m = snapshot.Milestones[i];
                string state = m.Verified ? "Verified" :
                    string.Equals(m.Status, "In progress", StringComparison.OrdinalIgnoreCase) ? "In progress" :
                    string.Equals(m.Status, "Planned", StringComparison.OrdinalIgnoreCase) ? "Planned" : "Other";
                return state == group;
            }).ToArray();
            if (group == "Other" && indices.Length == 0) continue;
            var lane = new StackPanel { Margin = new Thickness(0, 0, 8, 10) };
            lane.Children.Add(Text($"{group}  ·  {indices.Length}", 13, true, true));
            lane.Children.Add(Rule(5, 6));
            foreach (int i in indices)
            {
                var item = new StackPanel { Margin = new Thickness(9, 7, 9, 7) };
                item.Children.Add(Text(snapshot.Milestones[i].Title, 14, false, true));
                if (selected == i)
                {
                    item.Children.Add(Rule(6, 5));
                    item.Children.Add(Text("Evidence", 12, true, true));
                    var evidence = Text(string.IsNullOrWhiteSpace(snapshot.Milestones[i].Evidence)
                        ? "No evidence recorded." : snapshot.Milestones[i].Evidence, 13);
                    evidence.Margin = new Thickness(0, 3, 0, 0);
                    item.Children.Add(evidence);
                }
                var button = Selectable(i, item, 36);
                button.Background = BrushFor(selected == i ? "SelectionBrush" : "ChromeBrush");
                button.Margin = new Thickness(0, 0, 0, 5);
                lane.Children.Add(button);
            }
            lanes.Add(lane);
        }
        if (compact)
            foreach (var lane in lanes) Rows.Children.Add(lane);
        else
        {
            var board = new Grid();
            for (int i = 0; i < lanes.Count; i++) board.ColumnDefinitions.Add(new ColumnDefinition());
            for (int i = 0; i < lanes.Count; i++) { Grid.SetColumn(lanes[i], i); board.Children.Add(lanes[i]); }
            Rows.Children.Add(board);
        }
    }
}