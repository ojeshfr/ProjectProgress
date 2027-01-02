using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProjectProgress;

internal enum AgentState
{
    Queued,
    Running,
    Testing,
    Waiting,
    Complete,
    Failed
}

internal enum AgentFeedKind
{
    NoProject,
    Reading,
    NoFeed,
    EmptyFeed,
    Loaded,
    Unavailable
}

internal sealed record AgentStatusRecord(
    string AgentId,
    string AgentName,
    string Provider,
    string Model,
    string Task,
    AgentState State,
    string StateDetail,
    DateTime ObservedAtUtc,
    string ObservedAtText,
    string Source,
    bool IsStale,
    bool IsTerminal);

internal sealed record AgentFeedWarning(string FileName, string Reason);

internal sealed record AgentFeedSnapshot(
    AgentFeedKind Kind,
    string FeedDirectory,
    string Summary,
    string Detail,
    AgentStatusRecord[] Records,
    AgentFeedWarning[] Warnings,
    DateTime EvaluatedAtUtc);

internal static class AgentStatusStore
{
    internal const int MaxFilesScanned = 64;
    internal const int MaxAgentFiles = 32;
    internal const int MaxFileBytes = 8192;
    internal const int MaxAgentIdLength = 64;
    internal const int MaxAgentNameLength = 64;
    internal const int MaxProviderLength = 40;
    internal const int MaxModelLength = 64;
    internal const int MaxTaskLength = 120;
    internal const int MaxStateDetailLength = 60;
    internal const int MaxSourceLength = 64;
    internal const int MaxProjectPathLength = 1024;
    internal static readonly TimeSpan StaleThreshold = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan FutureSkewTolerance = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> AllowedJsonProperties = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "projectPath",
        "projectHash",
        "agentId",
        "agentName",
        "provider",
        "model",
        "task",
        "state",
        "stateDetail",
        "observedAt",
        "source"
    };

    internal static string DefaultAgentsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ProjectProgress",
        "agents");

    internal static string CanonicalProjectPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxProjectPathLength || HasControlChars(path))
            throw new IOException("Invalid or oversized project path.");
        string full = DataBridge.LocalPath(path);
        ValidateDriveLetterRoot(full);
        if (full.Length > MaxProjectPathLength)
            throw new IOException("Project path exceeds maximum length.");
        var attrs = File.GetAttributes(full);
        if ((attrs & FileAttributes.Directory) == 0)
            throw new IOException("Choose a local project directory.");
        return TrimTrailingSeparatorsExceptRoot(full);
    }

    internal static string ComputeProjectHash(string canonicalProjectPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalProjectPath))
            throw new IOException("Project path is empty.");
        string upper = TrimTrailingSeparatorsExceptRoot(canonicalProjectPath).ToUpperInvariant();
        byte[] utf8 = Encoding.UTF8.GetBytes(upper);
        return Convert.ToHexString(SHA256.HashData(utf8)).ToLowerInvariant();
    }

    internal static string ResolveFeedDirectory(string projectPath, string? agentsRootOverride = null)
    {
        string canonicalProject = CanonicalProjectPath(projectPath);
        string hash = ComputeProjectHash(canonicalProject);
        string root = string.IsNullOrWhiteSpace(agentsRootOverride) ? DefaultAgentsRoot : agentsRootOverride;
        string safeRoot = ValidateLocalPathAllowMissingTail(root);
        string feedDir = ValidateLocalPathAllowMissingTail(Path.Combine(safeRoot, hash));
        if (File.Exists(feedDir))
            throw new IOException("Agent status feed path is a file instead of a directory.");
        return feedDir;
    }

    internal static bool IsSafeAgentId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxAgentIdLength)
            return false;
        if (!char.IsAsciiLetterOrDigit(id[0]))
            return false;
        if (id.EndsWith('.'))
            return false;
        if (id.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (char c in id)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                return false;
        }
        int dot = id.IndexOf('.');
        string baseName = dot >= 0 ? id[..dot] : id;
        return !ReservedDeviceNames.Contains(baseName);
    }

    internal static string AgentFeedFingerprint(string projectPath, string? agentsRootOverride = null)
    {
        string feedDir;
        try
        {
            feedDir = ResolveFeedDirectory(projectPath, agentsRootOverride);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "unavailable:" + ex.GetType().Name;
        }

        if (!Directory.Exists(feedDir))
            return "missing";

        try
        {
            var dirInfo = new DirectoryInfo(feedDir);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                return "link";

            var bounded = Directory.EnumerateFileSystemEntries(feedDir)
                .Take(MaxFilesScanned + 1)
                .ToList();
            if (bounded.Count > MaxFilesScanned)
                return "overflow";

            var stamps = new List<string>(bounded.Count);
            var candidates = new List<(int Index, string Path, long Length, long LastWrite, long Creation)>();
            int jsonCount = 0;
            foreach (string entry in bounded)
            {
                string name = Path.GetFileName(entry);
                var info = new FileInfo(entry);
                FileAttributes attrs = info.Attributes;
                if ((int)attrs == -1)
                {
                    stamps.Add($"missing:{name}");
                    continue;
                }
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    stamps.Add($"link:{name}");
                    continue;
                }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    stamps.Add($"dir:{name}");
                    continue;
                }
                if (IsTempFileName(name))
                    continue;
                long length = info.Length;
                long lastWriteTicks = info.LastWriteTimeUtc.Ticks;
                long creationTicks = info.CreationTimeUtc.Ticks;
                string metaStamp = $"file:{name}:{length}:{lastWriteTicks}:{creationTicks}";
                if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    jsonCount++;
                stamps.Add(metaStamp);
                if ((attrs & FileAttributes.Device) == 0 &&
                    length > 0 && length <= MaxFileBytes &&
                    IsConsumableAgentFileName(name))
                {
                    candidates.Add((stamps.Count - 1, entry, length, lastWriteTicks, creationTicks));
                }
            }
            // ReadFeed rejects a feed with too many JSON files without consuming their contents.
            if (jsonCount <= MaxAgentFiles && candidates.Count != 0)
            {
                dirInfo.Refresh();
                if ((dirInfo.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                    return "unavailable:DirectoryChanged";
                byte[] buffer = new byte[MaxFileBytes + 1];
                foreach (var candidate in candidates)
                {
                    stamps[candidate.Index] = ComputeBoundedFileStamp(candidate.Path, stamps[candidate.Index],
                        candidate.Length, candidate.LastWrite, candidate.Creation, buffer);
                }
                dirInfo.Refresh();
                FileAttributes postDirAttrs = dirInfo.Attributes;
                if ((int)postDirAttrs == -1)
                    return "missing";
                if ((postDirAttrs & FileAttributes.ReparsePoint) != 0)
                    return "link";
                if ((postDirAttrs & FileAttributes.Directory) == 0)
                    return "unavailable:DirectoryChanged";
            }
            stamps.Sort(StringComparer.Ordinal);
            return string.Join("|", stamps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unavailable:" + ex.GetType().Name;
        }
    }

    private static bool IsConsumableAgentFileName(string name) =>
        string.Equals(Path.GetExtension(name), ".json", StringComparison.OrdinalIgnoreCase) &&
        IsSafeAgentId(Path.GetFileNameWithoutExtension(name));

    private static bool MatchesRegularFileSnapshot(
        string entry,
        long expectedLength,
        long expectedLastWriteTicks,
        long expectedCreationTicks)
    {
        var info = new FileInfo(entry);
        FileAttributes attrs = info.Attributes;
        return (int)attrs != -1 &&
               (attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) == 0 &&
               info.Length == expectedLength &&
               info.LastWriteTimeUtc.Ticks == expectedLastWriteTicks &&
               info.CreationTimeUtc.Ticks == expectedCreationTicks;
    }

    private static string ComputeBoundedFileStamp(
        string entry,
        string metaStamp,
        long expectedLength,
        long expectedLastWriteTicks,
        long expectedCreationTicks,
        byte[] buffer)
    {
        try
        {
            if (!MatchesRegularFileSnapshot(entry, expectedLength, expectedLastWriteTicks, expectedCreationTicks))
                return $"{metaStamp}:unavailable:ChangedDuringRead";
            using var stream = new FileStream(
                entry,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1);
            if (!MatchesRegularFileSnapshot(entry, expectedLength, expectedLastWriteTicks, expectedCreationTicks))
                return $"{metaStamp}:unavailable:ChangedDuringRead";
            if (!stream.CanSeek)
                return $"{metaStamp}:unavailable:NonSeekable";
            long preReadLength = stream.Length;
            if (preReadLength > MaxFileBytes)
                return $"{metaStamp}:oversize";
            if (preReadLength != expectedLength)
                return $"{metaStamp}:unavailable:ChangedDuringRead";

            int maxToRead = (int)expectedLength + 1;
            int total = 0;
            while (total < maxToRead)
            {
                int read = stream.Read(buffer, total, maxToRead - total);
                if (read == 0)
                    break;
                total += read;
            }
            if (total > MaxFileBytes)
                return $"{metaStamp}:oversize";
            long postReadLength = stream.Length;
            if (postReadLength > MaxFileBytes)
                return $"{metaStamp}:oversize";
            if (total != expectedLength || postReadLength != expectedLength)
                return $"{metaStamp}:unavailable:ChangedDuringRead";
            if (!MatchesRegularFileSnapshot(entry, expectedLength, expectedLastWriteTicks, expectedCreationTicks))
                return $"{metaStamp}:unavailable:ChangedDuringRead";

            byte[] hash = System.Security.Cryptography.SHA256.HashData(buffer.AsSpan(0, total));
            return $"{metaStamp}:sha256:{Convert.ToHexString(hash)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{metaStamp}:unavailable:{ex.GetType().Name}";
        }
    }

    internal static AgentFeedSnapshot ReadFeed(string projectPath, DateTime nowUtc, string? agentsRootOverride = null)
    {
        string canonicalProject;
        string expectedHash;
        string feedDir;
        try
        {
            canonicalProject = CanonicalProjectPath(projectPath);
            expectedHash = ComputeProjectHash(canonicalProject);
            string root = string.IsNullOrWhiteSpace(agentsRootOverride) ? DefaultAgentsRoot : agentsRootOverride;
            string safeRoot = ValidateLocalPathAllowMissingTail(root);
            feedDir = ValidateLocalPathAllowMissingTail(Path.Combine(safeRoot, expectedHash));
            if (File.Exists(feedDir))
                throw new IOException("Agent status feed path is a file instead of a directory.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new AgentFeedSnapshot(
                AgentFeedKind.Unavailable,
                "",
                "Agent status unavailable.",
                ex.Message,
                Array.Empty<AgentStatusRecord>(),
                Array.Empty<AgentFeedWarning>(),
                nowUtc);
        }

        if (!Directory.Exists(feedDir))
        {
            return new AgentFeedSnapshot(
                AgentFeedKind.NoFeed,
                feedDir,
                "No agent status data connected.",
                $"No local agent feed found for this project ({ShortHash(expectedHash)}). No automatic discovery is performed.",
                Array.Empty<AgentStatusRecord>(),
                Array.Empty<AgentFeedWarning>(),
                nowUtc);
        }

        var warnings = new List<AgentFeedWarning>();
        var jsonPaths = new List<string>();
        try
        {
            var boundedEntries = Directory.EnumerateFileSystemEntries(feedDir)
                .Take(MaxFilesScanned + 1)
                .ToList();
            if (boundedEntries.Count > MaxFilesScanned)
            {
                warnings.Add(new AgentFeedWarning("(directory)", $"Feed exceeds {MaxFilesScanned} directory entries; no current claim."));
                return new AgentFeedSnapshot(
                    AgentFeedKind.Unavailable,
                    feedDir,
                    "Agent status unavailable · no current claim.",
                    $"Agent feed exceeds {MaxFilesScanned} directory entries; no current claim can be made.",
                    Array.Empty<AgentStatusRecord>(),
                    warnings.ToArray(),
                    nowUtc);
            }
            boundedEntries.Sort((a, b) => StringComparer.Ordinal.Compare(Path.GetFileName(a), Path.GetFileName(b)));

            foreach (string entry in boundedEntries)
            {
                string name = Path.GetFileName(entry);
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    warnings.Add(new AgentFeedWarning(name, "Linked paths are not supported."));
                    continue;
                }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if (!name.Equals(".completed-archive", StringComparison.OrdinalIgnoreCase))
                        warnings.Add(new AgentFeedWarning(name, "Unexpected subdirectory ignored."));
                    continue;
                }
                if (IsTempFileName(name))
                    continue;
                if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add(new AgentFeedWarning(name, "Non-JSON file ignored."));
                    continue;
                }
                if (jsonPaths.Count >= MaxAgentFiles)
                {
                    warnings.Add(new AgentFeedWarning(name, $"Feed exceeds {MaxAgentFiles} agent files; no current claim."));
                    return new AgentFeedSnapshot(
                        AgentFeedKind.Unavailable,
                        feedDir,
                        "Agent status unavailable · no current claim.",
                        $"Agent feed exceeds {MaxAgentFiles} agent files; no current claim can be made.",
                        Array.Empty<AgentStatusRecord>(),
                        warnings.ToArray(),
                        nowUtc);
                }
                jsonPaths.Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AgentFeedSnapshot(
                AgentFeedKind.Unavailable,
                feedDir,
                "Agent status unavailable.",
                ex.Message,
                Array.Empty<AgentStatusRecord>(),
                Array.Empty<AgentFeedWarning>(),
                nowUtc);
        }

        var records = new List<AgentStatusRecord>();
        foreach (string filePath in jsonPaths)
        {
            string fileName = Path.GetFileName(filePath);
            if (TryReadAgentFile(filePath, canonicalProject, expectedHash, nowUtc, out var record, out string? error))
                records.Add(record!);
            else
                warnings.Add(new AgentFeedWarning(fileName, error ?? "Invalid agent status file."));
        }

        if (records.Count == 0 && warnings.Count == 0)
        {
            return new AgentFeedSnapshot(
                AgentFeedKind.EmptyFeed,
                feedDir,
                "Agent status feed connected · 0 agents recorded.",
                $"Connected feed ({ShortHash(expectedHash)}) has no active or historical agent files.",
                Array.Empty<AgentStatusRecord>(),
                Array.Empty<AgentFeedWarning>(),
                nowUtc);
        }

        if (records.Count == 0)
        {
            string firstReason = warnings[0].FileName + ": " + warnings[0].Reason;
            return new AgentFeedSnapshot(
                AgentFeedKind.Unavailable,
                feedDir,
                "Agent status unavailable.",
                warnings.Count == 1
                    ? $"Rejected malformed status file ({firstReason})."
                    : $"Rejected all {warnings.Count} status files (first: {firstReason}).",
                Array.Empty<AgentStatusRecord>(),
                warnings.ToArray(),
                nowUtc);
        }

        return BuildLoadedSnapshot(feedDir, records, warnings.ToArray(), nowUtc);
    }

    internal static AgentFeedSnapshot ReevaluateFreshness(AgentFeedSnapshot snapshot, DateTime nowUtc)
    {
        if (snapshot.Kind != AgentFeedKind.Loaded || snapshot.Records.Length == 0)
            return snapshot with { EvaluatedAtUtc = nowUtc };

        var updated = new List<AgentStatusRecord>(snapshot.Records.Length);
        foreach (var r in snapshot.Records)
            updated.Add(WithFreshness(r, nowUtc));
        return BuildLoadedSnapshot(snapshot.FeedDirectory, updated, snapshot.Warnings, nowUtc);
    }

    internal static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        if (age.TotalSeconds < 60) return $"{(int)age.TotalSeconds}s";
        if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes}m";
        if (age.TotalHours < 48) return $"{(int)age.TotalHours}h";
        return $"{(int)age.TotalDays}d";
    }

    internal static string DisplayStateBadge(AgentStatusRecord record)
    {
        if (record.IsStale)
            return "Stale · no current claim";
        return record.State switch
        {
            AgentState.Queued => "Queued",
            AgentState.Running => "Running",
            AgentState.Testing => "Testing",
            AgentState.Waiting => string.IsNullOrWhiteSpace(record.StateDetail)
                ? "Waiting"
                : $"Waiting ({record.StateDetail})",
            AgentState.Complete => "Complete",
            AgentState.Failed => "Failed",
            _ => "Unknown"
        };
    }

    internal static string DisplayFreshnessLine(AgentStatusRecord record, DateTime nowUtc)
    {
        string age = FormatAge(nowUtc - record.ObservedAtUtc);
        string stateWord = record.State switch
        {
            AgentState.Queued => "queued",
            AgentState.Running => "running",
            AgentState.Testing => "testing",
            AgentState.Waiting => string.IsNullOrWhiteSpace(record.StateDetail)
                ? "waiting"
                : $"waiting ({record.StateDetail})",
            AgentState.Complete => "complete",
            AgentState.Failed => "failed",
            _ => "unknown"
        };

        if (record.IsStale)
            return $"Last observed as {stateWord} · {age} ago · {record.ObservedAtText} · source: {record.Source}";
        if (record.IsTerminal)
            return $"Historical · {age} ago · {record.ObservedAtText} · source: {record.Source}";
        return $"Fresh · {age} ago · {record.ObservedAtText} · source: {record.Source}";
    }

    private static AgentFeedSnapshot BuildLoadedSnapshot(
        string feedDir,
        List<AgentStatusRecord> records,
        AgentFeedWarning[] warnings,
        DateTime nowUtc)
    {
        var sorted = records
            .Select(r => WithFreshness(r, nowUtc))
            .OrderBy(r => r.IsTerminal ? 2 : r.IsStale ? 1 : 0)
            .ThenByDescending(r => r.ObservedAtUtc)
            .ThenBy(r => r.AgentName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.AgentId, StringComparer.Ordinal)
            .ToArray();

        int running = sorted.Count(r => !r.IsStale && r.State == AgentState.Running);
        int testing = sorted.Count(r => !r.IsStale && r.State == AgentState.Testing);
        int waiting = sorted.Count(r => !r.IsStale && r.State == AgentState.Waiting);
        int queued = sorted.Count(r => !r.IsStale && r.State == AgentState.Queued);
        int stale = sorted.Count(r => r.IsStale);
        int complete = sorted.Count(r => r.State == AgentState.Complete);
        int failed = sorted.Count(r => r.State == AgentState.Failed);

        var parts = new List<string>();
        int freshTotal = running + testing + waiting + queued;
        if (freshTotal == 0 && stale > 0)
            parts.Add("0 current");
        if (running > 0) parts.Add($"{running} running");
        if (testing > 0) parts.Add($"{testing} testing");
        if (waiting > 0) parts.Add($"{waiting} waiting");
        if (queued > 0) parts.Add($"{queued} queued");
        if (stale > 0) parts.Add($"{stale} stale (no current claim)");
        if (failed > 0) parts.Add($"{failed} failed");
        if (complete > 0) parts.Add($"{complete} complete");

        string summary = parts.Count > 0 ? string.Join(" · ", parts) : "0 current";
        var latest = sorted.MaxBy(r => r.ObservedAtUtc)!;
        string latestAge = FormatAge(nowUtc - latest.ObservedAtUtc);
        string[] sources = sorted.Select(r => r.Source).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        string detail = $"Latest observation {latest.ObservedAtText} ({latestAge} ago) · source: {string.Join(", ", sources)}";

        return new AgentFeedSnapshot(
            AgentFeedKind.Loaded,
            feedDir,
            summary,
            detail,
            sorted,
            warnings,
            nowUtc);
    }

    private static AgentStatusRecord WithFreshness(AgentStatusRecord record, DateTime nowUtc)
    {
        bool terminal = record.State is AgentState.Complete or AgentState.Failed;
        bool stale = !terminal && (nowUtc - record.ObservedAtUtc) > StaleThreshold;
        return record with { IsStale = stale, IsTerminal = terminal };
    }

    private static bool TryReadAgentFile(
        string filePath,
        string expectedCanonicalProject,
        string expectedHash,
        DateTime nowUtc,
        out AgentStatusRecord? record,
        out string? error)
    {
        record = null;
        error = null;
        string fileName = Path.GetFileName(filePath);
        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (!IsSafeAgentId(stem))
        {
            error = "Unsafe agent filename.";
            return false;
        }

        byte[] bytes;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                error = "File missing.";
                return false;
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || (info.Attributes & FileAttributes.Directory) != 0)
            {
                error = "Linked or directory entry rejected.";
                return false;
            }
            if (info.Length > MaxFileBytes)
            {
                error = $"File exceeds {MaxFileBytes} bytes.";
                return false;
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] buffer = new byte[MaxFileBytes + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            if (total > MaxFileBytes)
            {
                error = $"File exceeds {MaxFileBytes} bytes.";
                return false;
            }
            bytes = buffer.AsSpan(0, total).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "Could not read file.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "JSON root must be an object.";
                return false;
            }

            int propCount = 0;
            var seenProps = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
            {
                string propertyName;
                try { propertyName = prop.Name; }
                catch (InvalidOperationException)
                {
                    error = "Malformed Unicode in property name.";
                    return false;
                }
                if (++propCount > 16 || !AllowedJsonProperties.Contains(propertyName))
                {
                    error = $"Unexpected property '{propertyName}'.";
                    return false;
                }
                if (!seenProps.Add(propertyName))
                {
                    error = $"Duplicate property '{propertyName}'.";
                    return false;
                }
            }

            if (!root.TryGetProperty("schemaVersion", out var versionEl) ||
                versionEl.ValueKind != JsonValueKind.Number ||
                !versionEl.TryGetInt32(out int version) ||
                version != 1)
            {
                error = "Unsupported schemaVersion.";
                return false;
            }

            if (!TryRequiredString(root, "projectHash", 64, allowWhitespaceOnly: false, out string projectHash, out error) ||
                !IsLowerHexSha256(projectHash) ||
                !string.Equals(projectHash, expectedHash, StringComparison.Ordinal))
            {
                error ??= "Mismatched projectHash.";
                return false;
            }

            if (!TryRequiredString(root, "projectPath", MaxProjectPathLength, allowWhitespaceOnly: false, out string rawProjectPath, out error))
                return false;

            if (!TryCanonicalizeSyntacticLocalPath(rawProjectPath, out string syntacticCanonical) ||
                !string.Equals(syntacticCanonical, expectedCanonicalProject, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ComputeProjectHash(syntacticCanonical), expectedHash, StringComparison.Ordinal))
            {
                error = "Mismatched or invalid projectPath.";
                return false;
            }

            if (!TryRequiredString(root, "agentId", MaxAgentIdLength, allowWhitespaceOnly: false, out string agentId, out error) ||
                !IsSafeAgentId(agentId) ||
                !string.Equals(agentId, stem, StringComparison.Ordinal))
            {
                error ??= "Mismatched or invalid agentId.";
                return false;
            }

            if (!TryRequiredString(root, "agentName", MaxAgentNameLength, allowWhitespaceOnly: false, out string agentName, out error))
                return false;

            if (!TryRequiredString(root, "provider", MaxProviderLength, allowWhitespaceOnly: false, out string provider, out error))
                return false;

            if (!TryRequiredString(root, "model", MaxModelLength, allowWhitespaceOnly: true, out string model, out error))
                return false;

            if (!TryRequiredString(root, "task", MaxTaskLength, allowWhitespaceOnly: false, out string task, out error))
                return false;

            if (!TryRequiredString(root, "state", 16, allowWhitespaceOnly: false, out string rawState, out error) ||
                !TryParseState(rawState, out var state))
            {
                error ??= "Invalid agent state enum.";
                return false;
            }

            if (!TryOptionalString(root, "stateDetail", MaxStateDetailLength, out string stateDetail, out error))
                return false;

            if (!TryRequiredString(root, "observedAt", 20, allowWhitespaceOnly: false, out string observedAtText, out error) ||
                !TryParseUtcTimestamp(observedAtText, out DateTime observedAtUtc))
            {
                error ??= "Invalid observedAt UTC timestamp.";
                return false;
            }

            if (observedAtUtc > nowUtc + FutureSkewTolerance)
            {
                error = "Future observedAt timestamp rejected.";
                return false;
            }

            if (!TryRequiredString(root, "source", MaxSourceLength, allowWhitespaceOnly: false, out string source, out error))
                return false;

            record = WithFreshness(new AgentStatusRecord(
                agentId,
                agentName.Trim(),
                provider.Trim(),
                model.Trim(),
                task.Trim(),
                state,
                stateDetail.Trim(),
                observedAtUtc,
                observedAtText,
                source.Trim(),
                IsStale: false,
                IsTerminal: false), nowUtc);
            return true;
        }
        catch (JsonException)
        {
            error = "Malformed JSON.";
            return false;
        }
    }

    private static bool TryRequiredString(
        JsonElement root,
        string propertyName,
        int maxLength,
        bool allowWhitespaceOnly,
        out string value,
        out string? error)
    {
        value = "";
        error = null;
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = $"Missing or non-string '{propertyName}'.";
            return false;
        }
        string raw;
        try { raw = element.GetString()!; }
        catch (InvalidOperationException)
        {
            error = $"Malformed Unicode in '{propertyName}'.";
            return false;
        }
        if (raw.Length > maxLength || (!allowWhitespaceOnly && string.IsNullOrWhiteSpace(raw)) || HasControlChars(raw))
        {
            error = $"Invalid or oversized '{propertyName}'.";
            return false;
        }
        value = raw;
        return true;
    }

    private static bool TryOptionalString(
        JsonElement root,
        string propertyName,
        int maxLength,
        out string value,
        out string? error)
    {
        value = "";
        error = null;
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"Non-string '{propertyName}'.";
            return false;
        }
        string raw;
        try { raw = element.GetString()!; }
        catch (InvalidOperationException)
        {
            error = $"Malformed Unicode in '{propertyName}'.";
            return false;
        }
        if (raw.Length > maxLength || HasControlChars(raw))
        {
            error = $"Invalid or oversized '{propertyName}'.";
            return false;
        }
        value = raw;
        return true;
    }

    private static bool HasControlChars(string text)
    {
        foreach (char c in text)
        {
            if (char.IsControl(c))
                return true;
        }
        return false;
    }

    private static bool TryParseState(string raw, out AgentState state)
    {
        switch (raw)
        {
            case "queued": state = AgentState.Queued; return true;
            case "running": state = AgentState.Running; return true;
            case "testing": state = AgentState.Testing; return true;
            case "waiting": state = AgentState.Waiting; return true;
            case "complete": state = AgentState.Complete; return true;
            case "failed": state = AgentState.Failed; return true;
            default: state = default; return false;
        }
    }

    private static bool TryParseUtcTimestamp(string raw, out DateTime utc)
    {
        utc = default;
        if (raw.Length != 20)
            return false;
        for (int i = 0; i < 20; i++)
        {
            char c = raw[i];
            bool ok = i switch
            {
                4 or 7 => c == '-',
                10 => c == 'T',
                13 or 16 => c == ':',
                19 => c == 'Z',
                _ => c is >= '0' and <= '9'
            };
            if (!ok)
                return false;
        }
        return DateTime.TryParseExact(
            raw,
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out utc);
    }

    private static bool IsLowerHexSha256(string value)
    {
        if (value.Length != 64)
            return false;
        foreach (char c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }
        return true;
    }

    private static bool TryCanonicalizeSyntacticLocalPath(string raw, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(raw))
            return false;
        if (raw.Length < 3 || !char.IsAsciiLetter(raw[0]) || raw[1] != ':' || !(raw[2] is '\\' or '/'))
            return false;
        foreach (string segment in raw.Split('\\', '/'))
        {
            if (segment is "." or "..")
                return false;
        }
        try
        {
            string full = Path.GetFullPath(raw);
            if (!Path.IsPathFullyQualified(full) || full.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            ValidateDriveLetterRoot(full);
            canonical = TrimTrailingSeparatorsExceptRoot(full);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return false;
        }
    }

    private static string ValidateLocalPathAllowMissingTail(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxProjectPathLength || HasControlChars(path) ||
            !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Choose a local drive path.");
        string full = Path.GetFullPath(path);
        if (full.Length > MaxProjectPathLength)
            throw new IOException("Path exceeds maximum length.");
        ValidateDriveLetterRoot(full);
        var drive = new DriveInfo(Path.GetPathRoot(full)!);
        if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable)
            throw new IOException("Network paths are not supported.");

        for (string? part = full; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
        {
            var info = new FileInfo(part);
            if ((int)info.Attributes != -1 && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked paths are not supported.");
            if (Path.GetDirectoryName(part) == part)
                break;
        }
        return TrimTrailingSeparatorsExceptRoot(full);
    }

    private static void ValidateDriveLetterRoot(string full)
    {
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
            throw new IOException("Choose a local drive path.");
    }

    private static string TrimTrailingSeparatorsExceptRoot(string full) =>
        full.Length > 3 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;

    private static bool IsTempFileName(string name) =>
        name.StartsWith(".", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    private static string ShortHash(string hash) =>
        hash.Length >= 12 ? hash[..12] : hash;
}
