using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProjectProgress;

internal static class ReleaseCheck
{
    internal const string Latest = "https://api.github.com/repos/ojeshfr/ProjectProgress/releases/latest";
    internal const string Releases = "https://github.com/ojeshfr/ProjectProgress/releases";
    private const int MaxBytes = 128 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static async Task<string?> GetAsync(string current, CancellationToken cancellation)
    {
        try { return await CheckAsync(Http, current, cancellation).ConfigureAwait(false); }
        catch (HttpRequestException) { return null; }
        catch (OperationCanceledException) { return null; }
        catch (IOException) { return null; }
    }

    internal static async Task<string?> CheckAsync(HttpClient client, string current, CancellationToken cancellation)
    {
        if (StableVersion(current) is null) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.UserAgent.ParseAdd("ProjectProgress-Flux");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes) return null;
        using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        byte[] buffer = new byte[MaxBytes + 1];
        int used = 0;
        while (used < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(used), limit.Token).ConfigureAwait(false);
            if (read == 0) break;
            used += read;
        }
        return used <= MaxBytes ? NewerTag(buffer.AsMemory(0, used), current) : null;
    }

    internal static string? NewerTag(ReadOnlyMemory<byte> json, string current)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            bool hasDraft = false, hasPre = false, hasTag = false;
            JsonElement tag = default;
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("draft"))
                {
                    if (hasDraft || property.Value.ValueKind != JsonValueKind.False) return null;
                    hasDraft = true;
                }
                else if (property.NameEquals("prerelease"))
                {
                    if (hasPre || property.Value.ValueKind != JsonValueKind.False) return null;
                    hasPre = true;
                }
                else if (property.NameEquals("tag_name"))
                {
                    if (hasTag || property.Value.ValueKind != JsonValueKind.String) return null;
                    hasTag = true;
                    tag = property.Value;
                }
            }
            if (!hasDraft || !hasPre || !hasTag) return null;
            string? name = tag.GetString();
            Version? version = StableVersion(name);
            Version? installed = StableVersion(current);
            return version is not null && installed is not null && version > installed ? name : null;
        }
        catch (JsonException) { return null; }
    }

    private static Version? StableVersion(string? value)
    {
        if (value is null || value.Length > 34 ||
            !Regex.IsMatch(value, @"\Av?(?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8})){2}\z", RegexOptions.CultureInvariant))
            return null;
        return Version.TryParse(value.TrimStart('v'), out var version) ? version : null;
    }
}
