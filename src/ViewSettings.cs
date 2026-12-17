using System.IO;
using System.Text.Json;

namespace ProjectProgress;

internal enum LayoutMode { Focus = 1, Ledger, Split, Timeline, Board }

internal sealed record ViewSettings(int Theme, LayoutMode Layout)
{
    internal static ViewSettings Default => new(1, LayoutMode.Focus);
}

internal static class SettingsStore
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectProgress", "StudioView.json");

    internal static ViewSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return ViewSettings.Default;
            var value = JsonSerializer.Deserialize<ViewSettings>(File.ReadAllText(path));
            return value is not null && value.Theme is >= 1 and <= 5 && Enum.IsDefined(value.Layout)
                ? value : ViewSettings.Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return ViewSettings.Default; }
    }

    internal static bool Save(string path, ViewSettings value)
    {
        string? temporary = null;
        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(directory);
            temporary = Path.Combine(directory, $".studio-view-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}