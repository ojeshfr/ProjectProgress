using System.Net;
using System.Text;
using ProjectProgress;
static string Json(string tag, bool draft = false, bool pre = false) =>
    System.Text.Json.JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease = pre, html_url = "https://bad.invalid" });
static string? VersionTest(string json, string current="1.0.1") => ReleaseCheck.NewerTag(Encoding.UTF8.GetBytes(json),current);
static void Is(bool x, string description) { if (!x) throw new Exception(description); Console.WriteLine("PASS " + description); }
Is(VersionTest(Json("v1.10.0")) == "v1.10.0", "newer numeric tag");
Is(VersionTest(Json("v1.0.1")) is null && VersionTest(Json("v1.0.0")) is null, "equal and downgrade");
Is(VersionTest(Json("v2.0.0", draft:true)) is null && VersionTest(Json("v2.0.0", pre:true)) is null, "draft and prerelease flag");
Is(VersionTest(Json("v2.0.0-beta.2")) is null && VersionTest(Json("v02.0.0")) is null, "noncanonical stable versions ignored");
Is(VersionTest("{") is null && VersionTest("{\"tag_name\":\"v2.0.0\"}") is null, "broken or incomplete metadata");
Is(VersionTest(Json("v2.0.0"), "1.0.1-beta") is null, "unrecognized installed version");
foreach (var row in new[] {
    """{"draft":true,"draft":false,"prerelease":false,"tag_name":"v2.0.0"}""",
    """{"draft":false,"draft":false,"prerelease":false,"tag_name":"v2.0.0"}""",
    """{"draft":false,"prerelease":false,"prerelease":false,"tag_name":"v2.0.0"}""",
    """{"draft":false,"prerelease":true,"prerelease":false,"tag_name":"v2.0.0"}""",
    """{"draft":false,"prerelease":false,"tag_name":"v1.0.0","tag_name":"v2.0.0"}""",
    """{"draft":false,"prerelease":false,"tag_name":"v2.0.0","tag_name":"v2.0.0"}""",
    """{"\u0064raft":false,"draft":false,"prerelease":false,"tag_name":"v2.0.0"}""",
    """{"draft":false,"pre\u0072elease":true,"prerelease":false,"tag_name":"v2.0.0"}""",
    """{"draft":false,"prerelease":false,"tag\u005fname":"v2.0.0","tag_name":"v2.0.0"}"""
}) Is(VersionTest(row) is null, "ambiguous root release metadata rejected");
Is(VersionTest("""{"\u0064raft":false,"\u0070rerelease":false,"tag\u005fname":"v2.0.0"}""") == "v2.0.0", "single escaped property names accepted");
Is(VersionTest("""{"draft":false,"prerelease":false,"tag_name":"v2.0.0","Draft":true,"body":"a","body":"b","meta":{"draft":true,"draft":false}}""") == "v2.0.0", "unrelated and nested metadata unchanged");
Is(VersionTest("""{"Draft":false,"prerelease":false,"tag_name":"v2.0.0"}""") is null, "property names remain case-sensitive");
string unavailable = DataBridge.FailureMessage("snapshot");
Is(unavailable.Contains("project notes", StringComparison.OrdinalIgnoreCase) &&
   unavailable.Contains("Refresh", StringComparison.Ordinal) &&
   !unavailable.Contains(":\\", StringComparison.Ordinal), "project read failure gives a safe retry");
Is(DataBridge.FailureMessage("checks").Contains("selection", StringComparison.Ordinal), "other helper failures remain generic");
string hiddenPath = @"C:\synthetic-private\notes.md";
string safeFailure = DataBridge.SnapshotFailureMessage(new IOException("Cannot read " + hiddenPath));
Is(safeFailure == DataBridge.FailureMessage("snapshot") && !safeFailure.Contains(hiddenPath, StringComparison.Ordinal), "snapshot exception does not reveal a path");
Is(DataBridge.SnapshotFailureMessage(new OperationCanceledException()) == "The local read timed out. Try Refresh.", "snapshot timeout remains distinct");
using var fixedResponse = new HttpClient(new Handler(HttpStatusCode.OK, Json("v2.0.0")));
Is(await ReleaseCheck.CheckAsync(fixedResponse,"1.0.1", default) == "v2.0.0", "fixed endpoint and response path");
foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.MovedPermanently, HttpStatusCode.ServiceUnavailable })
{
 using var client = new HttpClient(new Handler(status, Json("v2.0.0")));
 Is(await ReleaseCheck.CheckAsync(client,"1.0.1", default) is null, $"HTTP {status} ignored");
}
using var huge = new HttpClient(new Handler(HttpStatusCode.OK, new string('x', 131073)));
Is(await ReleaseCheck.CheckAsync(huge,"1.0.1", default) is null, "bounded body");
using var slow = new HttpClient(new Handler(HttpStatusCode.OK, ""));
try { await ReleaseCheck.CheckAsync(slow,"1.0.1",default); throw new Exception("missing timeout"); }
catch (OperationCanceledException) { Is(true,"network operation cancellation deadline"); }
AgentFeedFingerprintTests.Run();
sealed class Handler(HttpStatusCode status,string payload): HttpMessageHandler {
 protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
 {
  if(request.RequestUri?.AbsoluteUri != ReleaseCheck.Latest || request.Method != HttpMethod.Get ||
    request.Headers.Authorization is not null || !request.Headers.UserAgent.Any()) throw new Exception("request mismatch");
  if(payload.Length==0) await Task.Delay(Timeout.Infinite,token);
  return new HttpResponseMessage(status) {Content=new StringContent(payload)};
 }
}