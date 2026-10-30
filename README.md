# Execution Controller

.NET service (generic host, no web server) for the Cost-Aware Workload Scheduling System. Instantiates
workloads with an output volume each, follows their computed execution plan, reports status back to
Backend API, and serves each workload's output and logs to Backend API, all over one SignalR connection
(WebSockets only, no negotiate request) it opens to Backend API's `/hubs/execution-status` hub
(`src/ExecutionController/Transport/SignalRTransportAdapter.cs`; protocol in `contracts.md`). It reconnects
itself rather than using SignalR's automatic reconnect, and only drops a status event from its outbox once
the hub's `ReportStatus` call has completed. The project keeps the Web SDK, which brings the hosting libraries
with the ASP.NET Core shared framework; the Worker SDK would need them as a new NuGet package. Moved into its own repository 16/09/2026 for independent scaling — see the main project's
`backend-api` repo for the authoritative spec.

**Read `../backend-api/CLAUDE.md` before doing any work here** — it is the single source of truth for
the whole system (this repo has no CLAUDE.md of its own). Also relevant:
`../backend-api/docs/architecture/execution-controller-component-design.md` and `contracts.md`.

`.claude/agents/` is a copy of `backend-api`'s role-agent definitions, kept here so Claude Code sessions
opened directly in this repo have access to them. Keep it in sync manually if the source in `backend-api`
changes — there is no automated sync.

## Structure

```
src/ExecutionController/   Main service
src/Contracts/             Vendored copy of backend-api/contracts — the shared DTOs
                            (StartCommand, StatusChangedEvent, etc.) exchanged with Backend API.
                            No cross-repo package feed exists, so this is a manual copy, not a
                            reference — keep both copies identical by hand when either changes.
tests/ExecutionController.Tests/  xUnit tests, mirroring src/ExecutionController/ (Execution/,
                                 Logging/, Transport/)
```

## Build & test

```
dotnet build
dotnet test
```

## Deployment

See `../backend-api/docs/architecture/deployment.md` for the CI/CD pipeline and deployment process
(GitLab CI builds/tags/pushes this repo's Docker image; the dedicated server pulls and runs it via
Docker Compose, defined in `backend-api`).
