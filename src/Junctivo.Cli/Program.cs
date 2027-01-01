using System.Net.Http.Headers;
using Junctivo.Cli;

// Config is environment-only (12-factor; the GitHub Action maps its inputs to
// these): JUNCTIVO_URL is the portal origin, JUNCTIVO_PAT the partner token. The
// runner never reads them itself — it is a pure function of (args, client, out) —
// so tests drive it with an in-memory handler and no environment at all.
string? configuredUrl = Environment.GetEnvironmentVariable("JUNCTIVO_URL");
string baseUrl = string.IsNullOrWhiteSpace(configuredUrl) ? "https://api.junctivo.com" : configuredUrl;

if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? portalUri)
    || (portalUri.Scheme != Uri.UriSchemeHttps
        && !(portalUri.Scheme == Uri.UriSchemeHttp && portalUri.IsLoopback)))
{
    Console.Error.WriteLine("error: JUNCTIVO_URL must be an absolute HTTPS URL (HTTP is allowed only for loopback development).");
    return JunctivoCliRunner.ExitError;
}

using var client = new HttpClient { BaseAddress = portalUri };
if (Environment.GetEnvironmentVariable("JUNCTIVO_PAT") is { Length: > 0 } pat)
{
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pat);
}

return await JunctivoCliRunner.RunAsync(args, client, Console.Out);
