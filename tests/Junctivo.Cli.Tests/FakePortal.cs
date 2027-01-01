using System.Net;
using System.Text;
using System.Text.Json;

namespace Junctivo.Cli.Tests;

/// <summary>
/// An in-memory stand-in for the Junctivo portal API: it answers the exact routes
/// the CLI drives (create → start → status → remediation) with scripted responses,
/// so the runner's exit-code contract is proven deterministically with no network,
/// no platform, and no Docker. Requests are recorded for header/verbatim assertions.
/// </summary>
public sealed class FakePortal : HttpMessageHandler
{
    public Guid SessionId { get; } = Guid.NewGuid();

    /// <summary>The state GET /status reports (drives the verdict). Set to
    /// "certified", "failed", "graded", etc.</summary>
    public string StatusState { get; set; } = "certified";

    public int Earned { get; set; } = 100;

    public int Possible { get; set; } = 100;

    public int Threshold { get; set; } = 90;

    public string RemediationMarkdown { get; set; } =
        "# Remediation report\n\n## Changes to make\n\n1. Fix the thing.\n";

    /// <summary>When set, every request to this exact path returns this status
    /// (used to script auth failures / unknown suites).</summary>
    public (string Path, HttpStatusCode Status, string Body)? ForcedFailure { get; set; }

    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> RequestBodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        string path = request.RequestUri!.AbsolutePath;
        RequestBodies.Add(request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken));

        if (ForcedFailure is { } forced && forced.Path == path)
        {
            return new HttpResponseMessage(forced.Status)
            {
                Content = new StringContent(forced.Body, Encoding.UTF8, "application/json"),
            };
        }

        if (request.Method == HttpMethod.Post && path == "/sessions")
        {
            return Json(HttpStatusCode.Created, new { session_id = SessionId, state = "created" });
        }

        if (request.Method == HttpMethod.Post && path == $"/sessions/{SessionId}/start")
        {
            return Json(HttpStatusCode.OK, new { session_id = SessionId, state = "active" });
        }

        if (request.Method == HttpMethod.Post && path == $"/sessions/{SessionId}/abandon")
        {
            return Json(HttpStatusCode.OK, new { session_id = SessionId, state = "cancelled" });
        }

        if (request.Method == HttpMethod.Get && path == $"/v1/sessions/{SessionId}/status")
        {
            return Json(HttpStatusCode.OK, new
            {
                session_id = SessionId,
                state = StatusState,
                score = new
                {
                    earned = Earned,
                    possible = Possible,
                    pass_threshold = Threshold,
                    final_score = Possible > 0 ? Earned * 100m / Possible : 0,
                },
            });
        }

        if (request.Method == HttpMethod.Get && path == $"/v1/sessions/{SessionId}/remediation")
        {
            return Markdown(RemediationMarkdown);
        }

        return Json(HttpStatusCode.NotFound, new { error = "unmapped_route" });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage Markdown(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/markdown") };
}
