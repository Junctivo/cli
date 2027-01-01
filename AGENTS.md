# AGENTS.md — repo conventions for the `junctivo` CLI

`junctivo` is the **public certification CLI** for the [Junctivo](https://junctivo.com)
partner-certification platform. It starts a certification session against a suite,
waits for the verdict, and prints the remediation report — so an API integration can
be certified as a step in CI, not just once at onboarding. The GitHub Action
[`Junctivo/certify-action`](https://github.com/Junctivo/certify-action) wraps this binary.

This repo is public and Apache-2.0. It is a **marketing surface**: the README quality
is a deliverable, and there must be **no platform-internal references, no tenant or
test data, no secrets** anywhere in it.

## The one rule that governs this repo

**The CLI is a thin HTTP client over the Junctivo portal API — nothing else.** It holds
no database, no business logic, no second copy of anything the platform owns. It POSTs
to create/start a session, GETs status until a verdict, and GETs the remediation
report **which it prints verbatim** — the platform renders that markdown (the CLI must
never re-render or reformat it). If a change would add domain logic or a data store,
it belongs in the platform, not here.

## Stack rules (non-negotiable)

- **.NET 10**, C# only. `net10.0`, pinned by `global.json`.
- **BCL only — zero runtime NuGet dependencies.** `System.Net.Http.Json` and
  `System.Text.Json`, nothing more. **No `System.CommandLine`** — the flag parser is
  hand-rolled (`CliArgs`), matching the platform's `junctivoctl`. Any new dependency must
  be justified in the PR; the bar is: could the BCL do it?
- **Warnings are errors** (`Directory.Build.props`): analyzers at `latest-recommended`,
  `EnforceCodeStyleInBuild`. Fix the warning; never suppress without a reviewed comment.
- Config is **environment-only**: `JUNCTIVO_URL`, `JUNCTIVO_PAT`. The runner never reads the
  environment for its own logic — `Program.cs` maps env → `HttpClient`, and the runner is
  a pure function of `(args, HttpClient, TextWriter)`.

## The exit-code contract (do not change without a major version)

CI depends on these; they are the whole point of the tool:

| Code | Meaning | When |
|---|---|---|
| `0` | pass | session certified, or graded at/above the pass threshold |
| `1` | fail | graded below threshold, or a `must_pass` scenario missed |
| `2` | error | network, auth/scope, usage, unknown suite, timeout, no verdict |

Every verb returns one of these. `run --wait` decides by the graded verdict;
`remediation` returns `0` on a successful fetch, `2` on any error.

## Layout

```
src/Junctivo.Cli/         the CLI (AssemblyName `junctivo`)
  Program.cs            env → HttpClient, then hands off to the runner
  JunctivoCliRunner.cs    the whole CLI as a pure (args, client, out) → int function
  CliArgs.cs            hand-rolled --key value / --flag parser
tests/Junctivo.Cli.Tests/ xunit v3; drives the runner against an in-memory FakePortal
.github/workflows/      ci.yml (build + test), release.yml (per-OS single-file binaries)
```

## Testing

- **xunit v3.** Tests drive `JunctivoCliRunner.RunAsync` against `FakePortal` (an
  in-memory `HttpMessageHandler` with scripted pass/fail fixtures) — deterministic, no
  network, no Docker, no platform. Every exit code and the remediation-verbatim
  guarantee is covered.
- Naming: `MethodOrBehavior_Condition_ExpectedOutcome`.

## Distribution

Releases publish one **self-contained single-file** binary per runner OS/arch
(`release.yml`) — a partner's runner needs no .NET installed. `PublishSingleFile` /
`SelfContained` are **publish flags, not build properties** (baking them in breaks the
test project's reference — NETSDK1151).

## PR hygiene

- One logical change per PR. Keep the README current — it is the product's front door.
- Never commit secrets or a real PAT. The example workflows use `${{ secrets.JUNCTIVO_PAT }}`.
