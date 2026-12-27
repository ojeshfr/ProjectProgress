using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ProjectProgress;

public sealed record Milestone(string Id, string Title, string Status, string Evidence, bool Verified);
public sealed record Snapshot(string Title, string Source, Milestone[] Milestones, bool Truncated = false);
public sealed record ChecksResult(string Updated_At, JsonElement Checks, int Verified_Count, int Planned_Count);

internal static class DataBridge
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    internal static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Choose a local drive path.");
        string full = Path.GetFullPath(path);
        var drive = new DriveInfo(Path.GetPathRoot(full)!);
        if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable)
            throw new IOException("Network paths are not supported.");
        for (string? part = full; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
        {
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked paths are not supported.");
            if (Path.GetDirectoryName(part) == part) break;
        }
        return full;
    }

    internal static async Task<Snapshot> SnapshotAsync(string path) =>
        await Read<Snapshot>("snapshot", LocalPath(path));

    internal static async Task<ChecksResult> ChecksAsync(string path)
    {
        string full = LocalPath(path);
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectProgress", "status");
        string bundled = Path.Combine(AppContext.BaseDirectory, "status");
        string? parent = Path.GetDirectoryName(full);
        if (!string.Equals(parent, Path.GetFullPath(local), StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parent, Path.GetFullPath(bundled), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a ledger in the app's status folder.");
        return await Read<ChecksResult>("checks", full);
    }

    internal static string FailureMessage(string operation) => operation == "snapshot"
        ? "Project data is unavailable. Check access to the project notes, then select Refresh."
        : "The local data helper could not read the selection.";

    internal static string SnapshotFailureMessage(Exception error) =>
        error is OperationCanceledException
            ? "The local read timed out. Try Refresh."
            : FailureMessage("snapshot");

    private static async Task<T> Read<T>(string operation, string path)
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "ProjectProgressData.exe");
        if (!File.Exists(helper)) throw new IOException("The local data helper is missing.");
        var info = new ProcessStartInfo(helper)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory
        };
        info.ArgumentList.Add(operation);
        info.ArgumentList.Add(path);
        using var process = Process.Start(info) ?? throw new IOException("The local data helper could not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var stdout = ReadBounded(process.StandardOutput, 262144, timeout.Token);
            var stderr = ReadBounded(process.StandardError, 8192, timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0) throw new IOException(FailureMessage(operation));
            using var json = JsonDocument.Parse(await stdout);
            if (json.RootElement.TryGetProperty("error", out var error))
                throw new IOException(FailureMessage(operation));
            return JsonSerializer.Deserialize<T>(await stdout, Options) ?? throw new IOException("Invalid helper response.");
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private static async Task<string> ReadBounded(StreamReader reader, int limit, CancellationToken token)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (text.Length + count > limit) throw new IOException("The helper returned too much data.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }
}