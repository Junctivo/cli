using System.Net;

namespace Junctivo.Cli.Tests;

/// <summary>
/// The CLI's exit-code contract (0 pass / 1 fail / 2 error) and the
/// remediation-verbatim guarantee, driven end-to-end against <see cref="FakePortal"/>.
/// These are the DoD's "CLI e2e against a seeded suite (pass and fail exit codes)"
/// as a deterministic unit — the genuinely-seeded run lives in the dogfood workflow.
/// </summary>
public sealed class JunctivoCliRunnerTests
{
    private static HttpClient ClientFor(FakePortal portal) =>
        new(portal) { BaseAddress = new Uri("https://portal.test") };

    private static async Task<(int Code, string Output)> RunAsync(FakePortal portal, params string[] args)
    {
        using HttpClient client = ClientFor(portal);
        var writer = new StringWriter();
        int code = await JunctivoCliRunner.RunAsync(args, client, writer, TestContext.Current.CancellationToken);
        return (code, writer.ToString());
    }

    [Fact]
    public async Task Run_Wait_Certified_ExitsPass()
    {
        var portal = new FakePortal { StatusState = "certified", Earned = 100, Threshold = 90 };
        (int code, string output) = await RunAsync(portal, "run", "--suite", "channelrush-pms", "--wait");
        Assert.Equal(JunctivoCliRunner.ExitPass, code);
        Assert.Contains("PASS", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_Wait_UsesPercentage_NotRawPoints()
    {
        var portal = new FakePortal { StatusState = "certified", Earned = 9, Possible = 10, Threshold = 90 };
        (int code, _) = await RunAsync(portal, "run", "--suite", "channelrush-pms", "--wait");
        Assert.Equal(JunctivoCliRunner.ExitPass, code);
    }

    [Fact]
    public async Task Run_Wait_Failed_ExitsFail()
    {
        var portal = new FakePortal { StatusState = "failed", Earned = 40, Threshold = 90 };
        (int code, string output) = await RunAsync(portal, "run", "--suite", "channelrush-pms", "--wait");
        Assert.Equal(JunctivoCliRunner.ExitFail, code);
        Assert.Contains("FAIL", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_Wait_FailedLargePointSuite_ExitsFail()
    {
        var portal = new FakePortal { StatusState = "failed", Earned = 120, Possible = 200, Threshold = 90 };
        (int code, _) = await RunAsync(portal, "run", "--suite", "channelrush-pms", "--wait");
        Assert.Equal(JunctivoCliRunner.ExitFail, code);
    }

    [Fact]
    public async Task Run_UnknownOption_ExitsErrorWithoutStartingSession()
    {
        var portal = new FakePortal();
        (int code, string output) = await RunAsync(portal, "run", "--suite", "channelrush-pms", "--waait");
        Assert.Equal(JunctivoCliRunner.ExitError, code);
        Assert.Contains("unknown option", output, StringComparison.Ordinal);
        Assert.Empty(portal.Requests);
    }

    [Theory]
    [InlineData("timeout", "0")]
    [InlineData("poll-interval", "nope")]
    public async Task Run_InvalidPositiveInteger_ExitsError(string option, string value)
    {
        var portal = new FakePortal();
        (int code, _) = await RunAsync(portal, "run", "--suite", "channelrush-pms", $"--{option}", value);
        Assert.Equal(JunctivoCliRunner.ExitError, code);
        Assert.Empty(portal.Requests);
    }

    [Fact]
    public async Task Run_MalformedSuccessResponse_ExitsError()
    {
        var portal = new FakePortal
        {
            ForcedFailure = ("/sessions", HttpStatusCode.Created, "not-json"),
        };
        (int code, string output) = await RunAsync(portal, "run", "--suite", "channelrush-pms");
        Assert.Equal(JunctivoCliRunner.ExitError, code);
        Assert.Contains("malformed JSON", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_MissingSuite_ExitsError()
    {
        (int code, string output) = await RunAsync(new FakePortal(), "run", "--wait");
        Assert.Equal(JunctivoCliRunner.ExitError, code);
        Assert.Contains("--suite", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_Unauthorized_ExitsError()
    {
        var portal = new FakePortal
        {
            ForcedFailure = ("/sessions", HttpStatusCode.Forbidden, """{"error":"insufficient_scope"}"""),
        };
        (int code, string output) = await RunAsync(portal, "run", "--suite", "channelrush-pms", "--wait");
        Assert.Equal(JunctivoCliRunner.ExitError, code);
        Assert.Contains("insufficient_scope", output, StringComparison.Ordinal);
        Assert.Contains("sessions:write", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_UnknownSuite_ExitsError()
    {
        var portal = new FakePortal
        {
            ForcedFailure = ("/sessions", HttpStatusCode.NotFound, """{"error":"unknown_suite"}"""),
        };
        (int code, string output) = await RunAsync(portal, "run", "--suite", "nope", "--wait");
        Assert.Equal(JunctivoCliRunner.ExitError, code);
        Assert.Contains("unknown_suite", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_SendsIdempotencyKeyOnCreate()
    {
        var portal = new FakePortal();
        await RunAsync(portal, "run", "--suite", "channelrush-pms", "--idempotency-key", "commit-abc", "--wait");

        HttpRequestMessage create = portal.Requests.Single(
            r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/sessions");
        Assert.True(create.Headers.TryGetValues("Idempotency-Key", out var values));
        Assert.Equal("commit-abc", Assert.Single(values!));
    }

    [Fact]
    public async Task Run_WithoutWait_ExitsPassAfterStart()
    {
        var portal = new FakePortal { StatusState = "active" };
        (int code, string output) = await RunAsync(portal, "run", "--suite", "channelrush-pms");
        Assert.Equal(JunctivoCliRunner.ExitPass, code);
        Assert.Contains("started", output, StringComparison.Ordinal);
        Assert.DoesNotContain(portal.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Remediation_PrintsMarkdownVerbatim_WithMarkdownAccept()
    {
        var portal = new FakePortal
        {
            RemediationMarkdown = "# Remediation report — session x\n\n## Changes to make\n\n1. Set successful=true.\n",
        };
        (int code, string output) = await RunAsync(portal, "remediation", "--session", portal.SessionId.ToString());

        Assert.Equal(JunctivoCliRunner.ExitPass, code);
        // Verbatim: the exact bytes the platform rendered, no re-rendering.
        Assert.Equal(portal.RemediationMarkdown, output);

        HttpRequestMessage fetch = portal.Requests.Single(
            r => r.RequestUri!.AbsolutePath.EndsWith("/remediation", StringComparison.Ordinal));
        Assert.Contains("text/markdown", fetch.Headers.Accept.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remediation_NoSession_ExitsError()
    {
        (int code, string output) = await RunAsync(new FakePortal(), "remediation");
        Assert.Equal(JunctivoCliRunner.ExitError, code);
        Assert.Contains("--session", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownVerb_ExitsError()
    {
        (int code, _) = await RunAsync(new FakePortal(), "frobnicate");
        Assert.Equal(JunctivoCliRunner.ExitError, code);
    }

    [Fact]
    public async Task Help_ExitsPass()
    {
        (int code, string output) = await RunAsync(new FakePortal(), "help");
        Assert.Equal(JunctivoCliRunner.ExitPass, code);
        Assert.Contains("Exit codes", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoArgs_ExitsError()
    {
        (int code, _) = await RunAsync(new FakePortal());
        Assert.Equal(JunctivoCliRunner.ExitError, code);
    }
}
