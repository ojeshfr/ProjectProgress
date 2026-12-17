using System.Windows;
using System.Windows.Media;

namespace ProjectProgress;

internal sealed record ThemePalette(string Name, string Description, string[] Colors);

internal static class Themes
{
    internal static readonly string[] Keys = { "CanvasBrush", "ChromeBrush", "SelectionBrush", "RuleBrush", "EdgeBrush",
        "PrimaryBrush", "SecondaryBrush", "ProgressBrush", "FocusBrush", "ThumbBrush", "WindowDotBrush" };

    internal static readonly ThemePalette[] All =
    {
        new("Obsidian", "Near-black with green", new[] { "#08090B", "#111216", "#1B1D21", "#25282D", "#34373C", "#F1F2F4", "#B3B6BE", "#A4D97C", "#E0E3E8", "#50545B", "#484B52" }),
        new("Graphite", "Cool graphite with ice blue", new[] { "#202226", "#292C31", "#34383E", "#30343A", "#41464E", "#ECEFF3", "#B6BDC7", "#93B8E7", "#D5DCE5", "#555B63", "#50565E" }),
        new("Midnight", "Deep navy with azure", new[] { "#101C2D", "#172538", "#21344A", "#293B52", "#354A62", "#EAF2FB", "#ACC1D5", "#70B6F5", "#BFD9F2", "#465D74", "#40566F" }),
        new("Porcelain", "Warm light with steel blue", new[] { "#F4F2EF", "#E9E6E1", "#E2DFDA", "#D3CFC9", "#C2BDB5", "#25282C", "#51565E", "#386A9F", "#384555", "#A9A39A", "#B0AAA1" }),
        new("Plum", "Muted plum with lilac", new[] { "#1F1826", "#2B2233", "#382D42", "#403348", "#51425C", "#F2EAF5", "#C4B5CB", "#C5A6E3", "#E4D7EC", "#625469", "#5A4D62" })
    };

    internal static SolidColorBrush[] Create(int number, bool freeze)
    {
        var palette = All[Math.Clamp(number, 1, All.Length) - 1];
        bool contrast = SystemParameters.HighContrast;
        Color[] systemColors = {
            SystemColors.WindowColor, SystemColors.WindowColor, SystemColors.ControlColor,
            SystemColors.WindowTextColor, SystemColors.WindowTextColor, SystemColors.WindowTextColor,
            SystemColors.WindowTextColor, SystemColors.HighlightColor, SystemColors.HighlightColor,
            SystemColors.WindowTextColor, SystemColors.WindowTextColor
        };
        var brushes = new SolidColorBrush[Keys.Length];
        for (int i = 0; i < Keys.Length; i++)
        {
            var color = contrast ? systemColors[i] : (Color)ColorConverter.ConvertFromString(palette.Colors[i])!;
            brushes[i] = new SolidColorBrush(color);
            if (freeze) brushes[i].Freeze();
        }
        return brushes;
    }

    internal static void Publish(SolidColorBrush[] brushes)
    {
        for (int i = 0; i < Keys.Length; i++) Application.Current.Resources[Keys[i]] = brushes[i];
    }

    internal static void Apply(int number) => Publish(Create(number, freeze: true));
}