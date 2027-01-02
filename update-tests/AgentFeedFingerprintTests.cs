using System.Globalization;
using System.Text.Json;
using ProjectProgress;

internal static class AgentFeedFingerprintTests
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("projectprogress-stamp-");
        try
        {
            string project = root.CreateSubdirectory("project").FullName;
            string agents = root.CreateSubdirectory("agents").FullName;
            string canonical = AgentStatusStore.CanonicalProjectPath(project);
            string hash = AgentStatusStore.ComputeProjectHash(canonical);
            string feed = Directory.CreateDirectory(Path.Combine(agents, hash)).FullName;
            DateTime now = DateTime.UtcNow;
            string Json(string state) => JsonSerializer.Serialize(new
            {
                schemaVersion = 1, projectPath = canonical, projectHash = hash,
                agentId = "worker", agentName = "Synthetic worker",
                provider = "qa", model = "", task = "Synthetic task", state,
                observedAt = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                source = "qa"
            });
            string FileInFeed(string name) => Path.Combine(feed, name);
            string Fingerprint() => AgentStatusStore.AgentFeedFingerprint(project, agents);
            void Check(bool pass, string name)
            {
                if (!pass) throw new Exception(name);
                Console.WriteLine("PASS " + name);
            }

            string path = FileInFeed("worker.json");
            File.WriteAllText(path, Json("queued"));
            DateTime modified = File.GetLastWriteTimeUtc(path), created = File.GetCreationTimeUtc(path);
            long length = new FileInfo(path).Length;
            string queued = Fingerprint();
            Check(queued == Fingerprint(), "stable unchanged feed fingerprint");
            Check(AgentStatusStore.ReadFeed(project, now, agents).Records.Single().State == AgentState.Queued,
                "synthetic queued state is valid");
            File.WriteAllText(path, Json("failed"));
            File.SetLastWriteTimeUtc(path, modified);
            File.SetCreationTimeUtc(path, created);
            Check(new FileInfo(path).Length == length && File.GetLastWriteTimeUtc(path) == modified
                && File.GetCreationTimeUtc(path) == created, "same size and timestamps restored");
            string failed = Fingerprint();
            Check(queued != failed && failed.Contains(":sha256:", StringComparison.Ordinal)
                && !failed.Contains("Synthetic task", StringComparison.Ordinal),
                "same-metadata agent change alters digest without raw content");
            Check(AgentStatusStore.ReadFeed(project, now, agents).Records.Single().State == AgentState.Failed,
                "fresh feed accurately reports changed state");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(Fingerprint().Contains(":unavailable:IOException", StringComparison.Ordinal),
                    "transient locked agent file is not mistaken for healthy");
            Check(Fingerprint() == failed, "agent fingerprint recovers after lock");

            File.WriteAllText(FileInFeed("notes.txt"), "ignored");
            File.WriteAllText(FileInFeed("bad name.json"), "{}");
            File.WriteAllBytes(FileInFeed("oversize.json"), new byte[AgentStatusStore.MaxFileBytes + 1]);
            File.WriteAllBytes(FileInFeed("atmax.json"), new byte[AgentStatusStore.MaxFileBytes]);
            File.WriteAllText(FileInFeed(".worker.json.tmp"), "{}");
            Directory.CreateDirectory(FileInFeed("directory.json"));
            string bounded = Fingerprint();
            Check(bounded.Split('|').Any(s => s.StartsWith("file:atmax.json:", StringComparison.Ordinal)
                && s.Contains(":sha256:", StringComparison.Ordinal)), "exact max-sized agent file is hashed");
            foreach (string ignored in new[] { "notes.txt", "bad name.json", "oversize.json" })
            {
                using var exclusive = new FileStream(FileInFeed(ignored), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Check(Fingerprint() == bounded, "ignored file not read: " + ignored);
            }
            Check(!bounded.Contains(".worker.json.tmp", StringComparison.Ordinal)
                && bounded.Contains("dir:directory.json", StringComparison.Ordinal), "temp and directory behavior preserved");

            // Reparse points are tested only on systems that permit creating a synthetic symlink.
            string target = Path.Combine(root.FullName, "synthetic-target.json");
            string linked = FileInFeed("linked.json");
            File.WriteAllText(target, "{}");
            try
            {
                File.CreateSymbolicLink(linked, target);
                string before = Fingerprint();
                File.WriteAllText(target, "{\"different\":true}");
                Check(before == Fingerprint() && before.Contains("link:linked.json", StringComparison.Ordinal),
                    "linked agent entry does not read its target");
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                Console.WriteLine("SKIP synthetic symlink unavailable on this system");
            }
            // Never leave a test symlink behind or traverse it during directory cleanup.
            if (new FileInfo(linked).LinkTarget is not null) File.Delete(linked);

            for (int i = 0; i < AgentStatusStore.MaxAgentFiles; i++)
                File.WriteAllText(FileInFeed($"extra-{i}.json"), "{}");
            Check(!Fingerprint().Contains(":sha256:", StringComparison.Ordinal),
                "over-limit agent count keeps metadata only");
            for (int i = 0; i < AgentStatusStore.MaxFilesScanned; i++)
                File.WriteAllText(FileInFeed($"overflow-{i}.txt"), "ignored");
            Check(Fingerprint() == "overflow", "directory scan cap preserved");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
