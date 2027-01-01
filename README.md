# junctivo

**Certify your API integration in CI.** `junctivo` runs a [Junctivo](https://junctivo.com)
certification session against a suite, waits for the verdict, and — when it fails —
prints the exact changes to make. Wire it into your pipeline and every release
re-certifies, so an integration can't silently drift out of conformance.

```console
$ junctivo run --suite channelrush-pms --wait
session 0c3e… started against suite 'channelrush-pms'.
…active; polling again in 5s
…evaluating; polling again in 5s
FAIL — 60% (threshold 90%). Run `junctivo remediation` for the fix list.

$ echo $?
1

$ junctivo remediation
# Remediation report — session 0c3e…

## Changes to make

1. **simple-rate-update / rate-update — blocking · attempt 2 · 15 pts at stake**
   - Failed assertion: `$.successful` expected `true`, observed `false`
   - Change: set `"successful": true` in the ARI update response …
```

The remediation report is the platform's own markdown, printed **verbatim** — the same
text the portal and the MCP agent tools return. Paste it into a coding agent, or read it
in the failing build log.

## Install

Download the self-contained binary for your platform from the
[latest release](https://github.com/Junctivo/cli/releases/latest) — no .NET runtime
required:

```console
# Linux x64 — replace v2.0.1 with the immutable release you selected
curl -sSLf -O https://github.com/Junctivo/cli/releases/download/v2.0.1/junctivo-linux-x64.tar.gz
curl -sSLf -O https://github.com/Junctivo/cli/releases/download/v2.0.1/junctivo-linux-x64.tar.gz.sha256
sha256sum -c junctivo-linux-x64.tar.gz.sha256
tar -xzf junctivo-linux-x64.tar.gz
sudo mv junctivo /usr/local/bin/
```

Binaries are published for x64 and arm64 on Linux, macOS, and Windows. Release
publication fails unless GitHub reports the release immutable.

## Configure

Two environment variables:

| Variable | Purpose |
|---|---|
| `JUNCTIVO_URL` | Portal API base URL (default `https://api.junctivo.com`) |
| `JUNCTIVO_PAT` | A partner access token (`jnp_pat_…`) with the **`sessions:write`** scope |

Create the token in the Junctivo partner portal under **Settings → Access tokens**. Grant
it `sessions:write` (to start sessions) and `sessions:read` (to read status and
remediation). Store it as a CI secret — never commit it.

## Commands

### `junctivo run --suite <slug> [--wait]`

Starts a session against the suite's latest published version, then (with `--wait`)
polls until it is graded and exits by the verdict.

| Flag | Default | Meaning |
|---|---|---|
| `--wait` | off | Block until the session is graded, then exit by verdict |
| `--capability name=value` | — | Declare a required integration mode (repeatable) |
| `--timeout <seconds>` | `900` | Max wait for a verdict |
| `--poll-interval <seconds>` | `5` | Status poll cadence |
| `--idempotency-key <key>` | derived | Dedup key so a retried run reuses one session |
| `--json` | off | Also print the raw status JSON |

Without `--idempotency-key`, a GitHub Actions run derives a stable key from
`GITHUB_RUN_ID`/`GITHUB_RUN_ATTEMPT`, so re-running a job reuses the same session
instead of opening a second one.

### `junctivo remediation [--session <id>] [--scenario <name>]`

Prints the remediation report for a session as markdown (or JSON with `--json`).
Defaults to the session from the most recent `run` when `JUNCTIVO_STATE_FILE` is set
(the Action sets it); otherwise pass `--session`.

## Exit codes

The contract your pipeline branches on:

| Code | Meaning |
|---|---|
| `0` | **pass** — certified, or graded at/above the pass threshold |
| `1` | **fail** — graded below threshold, or a `must_pass` scenario missed |
| `2` | **error** — network, auth/scope, usage, unknown suite, timeout, or no verdict |

## In GitHub Actions

The easiest path is [`Junctivo/certify-action`](https://github.com/Junctivo/certify-action),
which wraps this CLI and posts the remediation report to the build summary on failure:

```yaml
- uses: Junctivo/certify-action@v2.0.1
  with:
    suite: channelrush-pms-core
    pat: ${{ secrets.JUNCTIVO_PAT }}
    cli-version: v2.0.1
```

Or call the binary directly — the exit code fails the step for you.

## How it works

`junctivo` is a thin HTTP client over the Junctivo portal API. `run` POSTs to create and
start a session (idempotency-keyed), GETs status until a verdict, and exits by pass/fail;
`remediation` GETs the pre-rendered report. No local state, no magic — the platform owns
every decision.

## License

Apache-2.0.
