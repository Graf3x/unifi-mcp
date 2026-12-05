# Contributing

Thanks for helping. Bug reports, fixes, new diagnostics and better docs are all welcome.

## Before you start

- For anything bigger than a small fix, open an issue first so we can agree on the approach.
- Never paste real network data, API keys, certificate files or sign-in codes into issues, commits or test fixtures.
  Test data is synthetic; use `example.com` hosts and `192.168.1.x` addresses.
- Security problems go through [SECURITY.md](SECURITY.md), not public issues.

## Build and test

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```sh
dotnet test unifi-mcp.slnx
```

Tests run against a fake UniFi handler; nothing talks to a real console. To try the server against your own console,
follow [guide 1](README.md#guide-1-quick-local-setup) in the README.

## Where things live

| Path | What it is |
|---|---|
| `src/UnifiMcp/ApiTool.cs`, `ReadOperationTool.cs`, `OpenApiCatalog.cs` | Tools generated from an API document (OpenAPI) |
| `openapi/network/` | The bundled API documents, upstream's exact bytes, and `manifest.json`: where each came from, which console versions it serves, and lists generated from them |
| `src/UnifiMcp/BundledDocuments.cs`, `ConsoleVersion.cs` | The bundle as the server reads it, which document fits a console version, and the console's version as last read |
| `tools/ApiDocuments/` | The intake and check tool for `openapi/network/`: `add <version>`, `verify` (CI runs it), `regenerate`, `readme`. Never part of the server |
| `src/UnifiMcp/WriteApproval.cs` | Whether a write may run: the owner's confirmation form, or the `confirm` fallback where the owner opted in |
| `src/UnifiMcp/McpHost.cs`, `SseKeepAlive.cs`, `CallerAuth.cs` (`SessionBinding`) | The MCP transport: stateless for 2026-07-28, sessions for initialize clients with their idle limits, the keep-alive on held streams, and whom a session belongs to |
| `src/UnifiMcp/FaqTools.cs`, `DiagnosticTools.cs`, `DiagnosticTools.Devices.cs` | The task-oriented and diagnostics tools |
| `src/UnifiMcp/DeviceReading.cs` | The device reading: every rule about a console device record, for the text answers and the view alike |
| `src/UnifiMcp/Answer.cs`, `ConsoleJson.cs` | A composite tool's answer (steps, failure lines, tables, the cap, the view) and reading the console's JSON by field name |
| `src/UnifiMcp/ViewResources.cs`, `Views/`, `DeviceViewModel.cs` | Interactive views (MCP Apps): one embedded HTML file per view, and the data a tool hands it in `_meta` |
| `src/UnifiMcp/Redaction.cs` | The credentials redacted from every console answer and error before it reaches the client |
| `src/UnifiMcp/ConsoleTransport.cs` | The only code that talks to the console: the key, certificate trust (pin or CA), scrubbing, and each request's turn, deadline and byte limit |
| `src/UnifiMcp/UpstreamBudget.cs` | What one composite answer may ask of the console in all, and why it stopped early |
| `src/UnifiMcp/UnifiClient.cs` | The console's two APIs over that transport: the write gate, paging, finding a site |
| `src/UnifiMcp/ConsoleReads.cs` | The console's internal API: one named read per endpoint, cached and throttled |
| `src/UnifiMcp/Listeners.cs`, `RouteTable.cs`, `Connector/PublicGate.cs` | Which listener a request came in on, which paths each listener serves, and the gate that refuses the rest |
| `src/UnifiMcp/Connector/Clients.cs` | The Client module: resolving and registering a client, and its redirect rules |
| `src/UnifiMcp/Connector/` | The Claude connector: OAuth, sign-in pages, token issuing |
| `src/UnifiMcp/Setup/` | The setup page: its checks, its markup, script and styles, and the README guide it renders |
| `tests/UnifiMcp.Tests/` | xUnit tests; `ToolContractTests` checks every tool against Claude's tool rules |
| `tests/view-host/` | A development-only page that plays the host for a view, with sample answers |
| `tools/make-diagrams.mjs` | Draws the README diagrams in `docs/images/` |
| `tools/image-gate.sh` | Starts a built image as Compose runs it and checks it before CI publishes it (Linux, Docker) |
| `.claude-plugin/marketplace.json`, `plugins/` | The Claude Code plugin marketplace: two plugins and their shared `getting-started` skill. `claude plugin validate --strict .` checks them; `DistributionTests` checks they agree with each other and the README |
| `unraid/` | The Unraid template and its icon; `tools/unraid-gate.sh` starts it in CI as Unraid would |
| `docs/adr/` | Decisions worth knowing the reasons for, such as the no-domain route and sessions for initialize clients |
| `deploy/` | The maintainer's own deployment bundle; you can ignore it |

## Conventions

- **Tools:** snake_case names, a title, read-only or destructive hints, a description that starts with its `[Category]`,
  and a description on every parameter. `ToolContractTests` fails if one is missing. Writes must stay behind
  `UNIFI_ALLOW_WRITES` and `WriteApproval`: the owner's form, showing the whole change, sends it only when its required
  `approve` field comes back as the JSON `true`. A write tool asks through `WriteApproval.DecideAsync`, which returns
  the form in the result for a 2026-07-28 request and sends it as `elicitation/create` on a session, under a request id
  of its own (ADR 0003), so a tool never calls `ElicitAsync` itself. A client that cannot show it is refused, unless the owner set
  `UNIFI_ALLOW_CONFIRM_FALLBACK=true`; only then does `confirm` run a write.
- **Composite tools:** write the answer through `Answer`: put every read the answer can do without in `a.Step`, so its
  failure is reported and the rest still runs, and read the console's JSON through `ConsoleJson`.
- **Devices:** a rule about a console device record (online, its state, a port's flags or look, what is plugged in
  where) goes in `DeviceReading`, and the text and the view render the records it returns. Neither the tools nor the
  view page decide such a thing themselves; `DeviceReadingTests` tests each rule over one record.
- **Clients:** whether a client or a redirect address is acceptable is decided in `Clients.cs`, for registrations and
  metadata documents alike; the OAuth endpoints only translate to and from HTTP. `OAuthClientsTests` tests the rules
  through `Clients`, with no HTTP.
- **Routes:** give every new route an entry in `RouteTable`, with the listeners that serve it. A path with no entry
  is a 404 on every listener before authentication, and `RouteTableTests` fails on a mapped route with no entry, or an
  entry with no route.
- **The console's internal API:** add a read as a named method on `ConsoleSite` in `ConsoleReads.cs`, never a way to
  send a path of the caller's choosing, and return chosen fields, never the raw JSON (it carries secrets).
- **Secrets:** console JSON that reaches the client whole (an operation's answer, an error body) goes through
  `Redaction` first. It hides every field any bundled document marks secret (the manifest lists them per operation).
  A new credential field the name rule misses fails `RedactionTests` when a document marks it; add it to the rule
  there. A field a document marks only because its description mentions a password goes in the manifest's
  `redactionExceptions`, with the reason, after review. `verify` fails when a newer document drops a marking, and `add`
  fails when the copy it keeps out or replaces marked a field that nothing now hides: extend the name rule, or review
  the document.
- **API documents:** a new UniFi Network version comes in through a pull request, never automatically. From the repo
  root, with a GitHub token for the API's rate limit, run
  `GITHUB_TOKEN=$(gh auth token) dotnet run --project tools/ApiDocuments -- add <version>`. It prefers an official copy
  (developer.ui.com, then apidoc-cdn.ui.com) and falls back to the community mirror, pinned to a commit. It keeps one
  document per contract (official over community, then the newest), maps the version, regenerates the manifest's
  lists, runs `verify` and prints a draft CHANGELOG line and the README's write tools table. Review the document's
  prose before it reaches the model: descriptions go to Claude through `describe_operation` and `search_operations`.
  The server never fetches a document itself; nothing under `src/` may name a source (`DocumentBundleTests`).
- **Docs:** if you change setup steps or settings, update the README and `.env.example` together. The setup page renders
  the README's Setup section, and a test checks that every heading it links to still exists. A new API document can
  change the README's table of write tools; `WriteToolsReadmeTests` then fails and prints the new block to paste
  (`dotnet run --project tools/ApiDocuments -- readme` prints it too). After editing
  `tools/make-diagrams.mjs`, run `node tools/make-diagrams.mjs` and commit the regenerated SVGs.
- **Checksums:** `deploy/SHA256SUMS` covers `src/UnifiMcp/` and `openapi/network/`, for the owner's Fleet build, which
  deploys only release commits. CI checks on every pull request that it lists exactly the tracked files there, so if you
  add, rename or delete one, regenerate it from the repo root:
  `sha256sum -b $(git ls-files src/UnifiMcp openapi/network | LC_ALL=C sort) > deploy/SHA256SUMS`. The hashes themselves are checked
  only on release commits, and `tools/release.sh` regenerates them with the same command.
- **Dependabot:** a NuGet update needs nothing done to `deploy/SHA256SUMS` (see the header of `.github/dependabot.yml`).
  Merge a .NET image update before the `dotnet-runtime` package update that needs it.
- **Releases:** from a clean, current `main`, run `tools/release.sh X.Y.Z` in Git Bash. It turns the Unreleased
  section into `## X.Y.Z` (refusing an empty one; a patch needs only fixes), sets the version in the csproj (its one
  source), `deploy/compose.yaml`, `server.json`, the Dockerfile label and each plugin's `plugin.json`, regenerates `deploy/SHA256SUMS`, and commits
  `chore: vX.Y.Z` on `release/vX.Y.Z`. It pushes nothing. Push it, merge its pull request, then tag the merge commit
  `vX.Y.Z`: the tag builds, gates, tags and attests the image, makes the GitHub release from that CHANGELOG section and
  lists `server.json` in the MCP Registry. `ReleaseTests` fail when the versions disagree.
- **Commits:** short imperative subject with a type prefix, e.g. `fix(diagnostics): ...` or `docs: ...`.

## Pull requests

Keep each one to a single change, make sure `dotnet test` passes, and add a line to `CHANGELOG.md` under Unreleased.
