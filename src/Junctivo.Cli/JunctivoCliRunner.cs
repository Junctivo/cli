using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Junctivo.Cli;

/// <summary>
/// The whole CLI as a pure function of (args, HttpClient, output): no static
/// state, no sockets of its own — <see cref="Program"/> wires the base URL and PAT
/// onto the client, tests drive it against an in-memory handler. The return value
/// IS the process exit code, and the exit code is the contract CI relies on:
/// <list type="bullet">
///   <item><c>0</c> — pass (the session certified).</item>
///   <item><c>1</c> — fail (the session reached the failed terminal state).</item>
///   <item><c>2</c> — error (network, auth/scope, usage, unknown suite, timeout, or a
///     session that never reached a verdict).</item>
/// </list>
/// </summary>
public static class JunctivoCliRunner
{
    public const int ExitPass = 0;
    public const int ExitFail = 1;
    public const int ExitError = 2;

    private static readonly JsonSerializerOptions SnakeCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // Session states that carry a verdict (the poll loop stops here). Grading
    // states (grace/evaluating) and active are transient — keep polling.
    private static bool IsTerminal(string state) =>
        state is "certified" or "failed" or "expired" or "cancelled";

    public static async Task<int> RunAsync(
        string[] args, HttpClient client, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(output);

        if (args.Length == 0)
        {
            PrintUsage(output);
            return ExitError;
        }

        try
        {
            return args[0] switch
            {
                "run" => await RunCommandAsync(args, client, output, cancellationToken),
                "remediation" => await RemediationCommandAsync(args, client, output, cancellationToken),
                "help" or "--help" or "-h" => Help(output),
                "version" or "--version" => Version(output),
                _ => Unknown(args[0], output),
            };
        }
        catch (HttpRequestException exception)
        {
            output.WriteLine($"error: could not reach the Junctivo API — {exception.Message}");
            return ExitError;
        }
        catch (TaskCanceledException)
        {
            output.WriteLine("error: the request timed out.");
            return ExitError;
        }
        catch (JsonException exception)
        {
            output.WriteLine($"error: the Junctivo API returned malformed JSON — {exception.Message}");
            return ExitError;
        }
        catch (InvalidOperationException exception)
        {
            output.WriteLine($"error: the Junctivo API returned an invalid response — {exception.Message}");
            return ExitError;
        }
    }

    // -------------------------------------------------------------------- run

    private static async Task<int> RunCommandAsync(
        string[] args, HttpClient client, TextWriter output, CancellationToken cancellationToken)
    {
        if (!ValidateArguments(
                args.AsSpan(1),
                valueOptions: ["suite", "capability", "timeout", "poll-interval", "idempotency-key"],
                flagOptions: ["wait", "json"],
                repeatableOptions: ["capability"],
                output))
        {
            return ExitError;
        }

        CliArgs parsed = CliArgs.Parse(args.AsSpan(1));
        if (parsed.Get("suite") is not { Length: > 0 } suite)
        {
            output.WriteLine("error: --suite <slug> is required.");
            return ExitError;
        }

        Dictionary<string, string>? capabilities = ParseCapabilities(parsed.GetAll("capability"), output);
        if (capabilities is null && parsed.GetAll("capability").Count > 0)
        {
            return ExitError; // the parse error was already printed
        }

        if (!TryPositiveInt(parsed.Get("poll-interval"), 5, "--poll-interval", output, out _)
            || !TryPositiveInt(parsed.Get("timeout"), 900, "--timeout", output, out _))
        {
            return ExitError;
        }

        string idempotencyKey = ResolveIdempotencyKey(parsed);

        // Create (by suite slug — the API resolves its latest published version).
        string createBody = JsonSerializer.Serialize(new { suite }, SnakeCase);
        (HttpStatusCode createStatus, string createResponse) =
            await SendAsync(client, HttpMethod.Post, "/sessions", createBody, idempotencyKey, cancellationToken);
        if (createStatus is not HttpStatusCode.Created)
        {
            return HttpError("start the session", createStatus, createResponse, output);
        }

        Guid sessionId = ReadSessionId(createResponse);

        // Start (opens the window; declares capabilities).
        string startBody = JsonSerializer.Serialize(new { capabilities }, SnakeCase);
        (HttpStatusCode startStatus, string startResponse) = await SendAsync(
            client, HttpMethod.Post, $"/sessions/{sessionId}/start", startBody, idempotencyKey, cancellationToken);
        if (startStatus is not HttpStatusCode.OK)
        {
            return HttpError("start the session", startStatus, startResponse, output);
        }

        WriteSessionState(sessionId);
        output.WriteLine($"session {sessionId} started against suite '{suite}'.");

        if (!parsed.Has("wait"))
        {
            // Fire-and-forget: started cleanly, no verdict requested.
            output.WriteLine("not waiting for a verdict (pass --wait to block until graded).");
            return ExitPass;
        }

        return await PollToVerdictAsync(parsed, client, sessionId, output, cancellationToken);
    }

    private static async Task<int> PollToVerdictAsync(
        CliArgs parsed, HttpClient client, Guid sessionId, TextWriter output, CancellationToken cancellationToken)
    {
        _ = TryPositiveInt(parsed.Get("poll-interval"), 5, "--poll-interval", output, out int pollSeconds);
        _ = TryPositiveInt(parsed.Get("timeout"), 900, "--timeout", output, out int timeoutSeconds);
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);

        while (true)
        {
            (HttpStatusCode status, string body) = await SendAsync(
                client, HttpMethod.Get, $"/v1/sessions/{sessionId}/status", body: null, idempotencyKey: null, cancellationToken);
            if (status is not HttpStatusCode.OK)
            {
                return HttpError("read session status", status, body, output);
            }

            using JsonDocument document = JsonDocument.Parse(body);
            string state = document.RootElement.GetProperty("state").GetString() ?? "unknown";
            if (IsTerminal(state))
            {
                return Verdict(state, document.RootElement, parsed.Has("json"), body, output);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                output.WriteLine(
                    $"error: session {sessionId} did not reach a verdict within {timeoutSeconds}s (last state: {state}).");
                return ExitError;
            }

            output.WriteLine($"…{state}; polling again in {pollSeconds}s");
            await Task.Delay(TimeSpan.FromSeconds(pollSeconds), cancellationToken);
        }
    }

    private static int Verdict(
        string state, JsonElement status, bool json, string rawBody, TextWriter output)
    {
        if (json)
        {
            output.WriteLine(rawBody);
        }

        (decimal score, int earned, int possible, int threshold) = ReadScore(status);
        switch (state)
        {
            case "certified":
                output.WriteLine($"PASS — certified ({score:0.##}%, {earned}/{possible} points, threshold {threshold}%).");
                return ExitPass;
            case "failed":
                output.WriteLine($"FAIL — {score:0.##}% ({earned}/{possible} points, threshold {threshold}%). Run `junctivo remediation` for the fix list.");
                return ExitFail;
            default:
                // expired / cancelled: no clean verdict — an error, not a fail.
                output.WriteLine($"error: session ended '{state}' without a grading verdict.");
                return ExitError;
        }
    }

    // ------------------------------------------------------------ remediation

    private static async Task<int> RemediationCommandAsync(
        string[] args, HttpClient client, TextWriter output, CancellationToken cancellationToken)
    {
        if (!ValidateArguments(
                args.AsSpan(1),
                valueOptions: ["session", "scenario"],
                flagOptions: ["json"],
                repeatableOptions: [],
                output))
        {
            return ExitError;
        }

        CliArgs parsed = CliArgs.Parse(args.AsSpan(1));
        if (ResolveSessionId(parsed) is not Guid sessionId)
        {
            output.WriteLine("error: no session — pass --session <id> (or run `junctivo run` first).");
            return ExitError;
        }

        string path = $"/v1/sessions/{sessionId}/remediation";
        if (parsed.Get("scenario") is { Length: > 0 } scenario)
        {
            path += $"?scenario={Uri.EscapeDataString(scenario)}";
        }

        // The failing build's output: the S4.1 markdown report, printed verbatim
        // (Accept: text/markdown). No re-rendering — the platform owns the format.
        string accept = parsed.Has("json") ? "application/json" : "text/markdown";
        (HttpStatusCode status, string body) = await SendAsync(
            client, HttpMethod.Get, path, body: null, idempotencyKey: null, cancellationToken, accept);
        if (status is not HttpStatusCode.OK)
        {
            return HttpError("fetch the remediation report", status, body, output);
        }

        output.Write(body);
        if (!body.EndsWith('\n'))
        {
            output.WriteLine();
        }

        return ExitPass;
    }

    // ------------------------------------------------------------- http plumbing

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpClient client, HttpMethod method, string path, string? body, string? idempotencyKey,
        CancellationToken cancellationToken, string accept = "application/json")
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.StatusCode, text);
    }

    private static int HttpError(string action, HttpStatusCode status, string body, TextWriter output)
    {
        string detail = ReadErrorCode(body) ?? Trim(body);
        string hint = (int)status switch
        {
            401 => " — the PAT is unknown, expired, or revoked (set JUNCTIVO_PAT to a valid token).",
            403 => " — the PAT lacks the sessions:write scope, or the resource belongs to another partner.",
            404 => " — no such suite or session is visible to this PAT.",
            _ => string.Empty,
        };
        output.WriteLine($"error: could not {action} (HTTP {(int)status}: {detail}){hint}");
        return ExitError;
    }

    // ------------------------------------------------------------------ helpers

    private static Dictionary<string, string>? ParseCapabilities(
        IReadOnlyList<string> raw, TextWriter output)
    {
        if (raw.Count == 0)
        {
            return null;
        }

        var capabilities = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string entry in raw)
        {
            int split = entry.IndexOf('=', StringComparison.Ordinal);
            if (split <= 0)
            {
                output.WriteLine($"error: --capability must be name=value, not \"{entry}\".");
                return null;
            }

            capabilities[entry[..split]] = entry[(split + 1)..];
        }

        return capabilities;
    }

    private static string ResolveIdempotencyKey(CliArgs parsed)
    {
        if (parsed.Get("idempotency-key") is { Length: > 0 } explicitKey)
        {
            return explicitKey;
        }

        if (Environment.GetEnvironmentVariable("JUNCTIVO_IDEMPOTENCY_KEY") is { Length: > 0 } envKey)
        {
            return envKey;
        }

        // A GitHub Actions run has a stable identity: reuse it so a re-run of the
        // same attempt dedups rather than opening a second session.
        if (Environment.GetEnvironmentVariable("GITHUB_RUN_ID") is { Length: > 0 } runId)
        {
            string attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") ?? "1";
            return $"gha-{runId}-{attempt}";
        }

        return Guid.NewGuid().ToString("N");
    }

    private static Guid? ResolveSessionId(CliArgs parsed)
    {
        if (parsed.Get("session") is { Length: > 0 } explicitId && Guid.TryParse(explicitId, out Guid parsedId))
        {
            return parsedId;
        }

        if (Environment.GetEnvironmentVariable("JUNCTIVO_SESSION") is { Length: > 0 } envId
            && Guid.TryParse(envId, out Guid envParsed))
        {
            return envParsed;
        }

        try
        {
            if (StateFilePath() is { } file
                && File.Exists(file)
                && Guid.TryParse(File.ReadAllText(file).Trim(), out Guid stored))
            {
                return stored;
            }
        }
        catch (IOException)
        {
            // No usable state file — fall through to the "no session" error.
        }

        return null;
    }

    private static void WriteSessionState(Guid sessionId)
    {
        try
        {
            if (StateFilePath() is not { } file)
            {
                return;
            }

            if (Path.GetDirectoryName(file) is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(file, sessionId.ToString());
        }
        catch (IOException)
        {
            // Best-effort convenience only; --session always works without it.
        }
    }

    /// <summary>The session-handoff file between <c>run</c> and <c>remediation</c>,
    /// opt-in via <c>JUNCTIVO_STATE_FILE</c> (the Action sets it to a per-job path).
    /// Unset means no implicit handoff — pass <c>--session</c> explicitly — which
    /// keeps the CLI stateless by default (no surprise files in a working tree).</summary>
    private static string? StateFilePath() =>
        Environment.GetEnvironmentVariable("JUNCTIVO_STATE_FILE") is { Length: > 0 } path ? path : null;

    private static Guid ReadSessionId(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("session_id").GetGuid();
    }

    private static (decimal Score, int Earned, int Possible, int Threshold) ReadScore(JsonElement status)
    {
        if (status.TryGetProperty("score", out JsonElement score))
        {
            int earned = score.TryGetProperty("earned", out JsonElement e) ? e.GetInt32() : 0;
            int possible = score.TryGetProperty("possible", out JsonElement p) ? p.GetInt32() : 0;
            int threshold = score.TryGetProperty("pass_threshold", out JsonElement t) ? t.GetInt32() : 100;
            decimal finalScore = score.TryGetProperty("final_score", out JsonElement f)
                && f.ValueKind == JsonValueKind.Number
                ? f.GetDecimal()
                : possible > 0 ? earned * 100m / possible : 0;
            return (finalScore, earned, possible, threshold);
        }

        return (0, 0, 0, 100);
    }

    private static string? ReadErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || body[0] != '{')
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out JsonElement error)
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryPositiveInt(
        string? raw, int fallback, string option, TextWriter output, out int value)
    {
        if (raw is null)
        {
            value = fallback;
            return true;
        }

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0)
        {
            return true;
        }

        output.WriteLine($"error: {option} must be a positive integer, not \"{raw}\".");
        return false;
    }

    private static bool ValidateArguments(
        ReadOnlySpan<string> tokens,
        string[] valueOptions,
        string[] flagOptions,
        string[] repeatableOptions,
        TextWriter output)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length == 2)
            {
                output.WriteLine($"error: unexpected argument \"{token}\".");
                return false;
            }

            string key = token[2..];
            if (!valueOptions.Contains(key) && !flagOptions.Contains(key))
            {
                output.WriteLine($"error: unknown option --{key}.");
                return false;
            }

            if (!repeatableOptions.Contains(key) && !seen.Add(key))
            {
                output.WriteLine($"error: --{key} may only be specified once.");
                return false;
            }

            if (flagOptions.Contains(key))
            {
                if (i + 1 < tokens.Length && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    output.WriteLine($"error: --{key} does not take a value.");
                    return false;
                }
                continue;
            }

            if (i + 1 >= tokens.Length || tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                output.WriteLine($"error: --{key} requires a value.");
                return false;
            }
            i++;
        }

        return true;
    }

    private static string Trim(string body) =>
        body.Length > 200 ? body[..200] + "…" : body;

    private static int Help(TextWriter output)
    {
        PrintUsage(output);
        return ExitPass;
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine(
            """
            junctivo — certify an API integration against a Junctivo suite.

            Usage:
              junctivo run --suite <slug> [--wait] [options]   start a session, optionally block for a verdict
              junctivo remediation [--session <id>]            print the remediation report (the fix list)
              junctivo version
              junctivo help

            Environment:
              JUNCTIVO_URL   portal API base URL (default https://api.junctivo.com)
              JUNCTIVO_PAT   partner access token (jnp_pat_…) with the sessions:write scope

            run options:
              --wait                    poll until the session is graded, then exit by verdict
              --capability name=value   declare a required integration mode (repeatable)
              --timeout <seconds>       max wait for a verdict (default 900)
              --poll-interval <seconds> status poll cadence (default 5)
              --idempotency-key <key>   dedup key so a retried run reuses one session
              --json                    also print the raw status JSON

            Exit codes (the CI contract):
              0  pass    session certified
              1  fail    session failed (threshold or must_pass verdict)
              2  error   network, auth/scope, usage, unknown suite, timeout, no verdict
            """);
    }

    private static int Version(TextWriter output)
    {
        string version = typeof(JunctivoCliRunner).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        output.WriteLine($"junctivo {version}");
        return ExitPass;
    }

    private static int Unknown(string verb, TextWriter output)
    {
        output.WriteLine($"error: unknown command \"{verb}\". Run `junctivo help`.");
        return ExitError;
    }
}
