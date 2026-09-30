# Test workload image

Minimal Docker image to use as a real workload when testing the MVP end-to-end (US 2.1-2.4, P.1,
R.1). A test fixture, not part of the Execution Controller itself - kept in this repo because it
exercises exactly the Execution Controller's checkpoint, pause/resume and progress behaviour. The
Execution Controller's own Dockerfile only copies `src/`, so this folder never ends up in its image.

## What it does

- Runs `TOTAL_STEPS` steps (default 60), sleeping `STEP_SECONDS` (default 2) between each - so a
  run takes ~2 minutes by default. Override both via `-e` at workload-creation time if you need a
  longer/shorter run to test a specific deadline/schedule.
- Logs one line per step to stdout, so you can watch progress via `docker logs` on the execution
  host (or wherever Backend API/Execution Controller surface container logs).
- If `EXECUTION_DB_URL` is set (Execution Controller injects this automatically - see
  `DockerWorkloadExecutor.StartAsync`; falls back to `EXECUTION_DB_CONNECTION_STRING`, which is
  .NET/Npgsql format and rejected by psycopg2), it writes a checkpoint row to a `checkpoints` table
  after every step, and resumes from the last saved step on restart. The workload container must be
  on the network in `EXECUTION_WORKLOAD_NETWORK` to reach Postgres at all (the compose files set this
  up).
- After every step it also writes `percent_complete` to a `progress` table - the platform's
  progress convention (backend-api `contracts.md`). If the workload runs past its last planned
  window, the Execution Controller keeps it running and reports this progress, and Backend API
  re-estimates the finish time from it. This is what actually
  exercises R.1 ("stopping/resuming must never change or corrupt the workload's output or
  persistent data") - pause/resume via `docker pause`/`unpause` needs no handling from the
  workload itself (cgroup freezer), but a real stop+restart does, and this proves it round-trips.
- Handles SIGTERM (what `StopAsync` sends before the grace-period SIGKILL) by finishing the
  current step's checkpoint write and exiting cleanly instead of being killed mid-write.

## Build

```
docker build -t test-workload:latest test-workload
```

## Push to the self-hosted registry (KA-04)

Registry runs at `localhost:5000` in dev (`docker-compose.dev.yml`). Log in with your per-user
credentials (the password shown once in your `docker login` command when the account was issued -
not persisted anywhere, see CLAUDE.md §8):

```
docker login localhost:5000 -u <your-registry-username>
docker tag test-workload:latest localhost:5000/test-workload:latest
docker push localhost:5000/test-workload:latest
```

If you only have the bootstrap credential seeded in `docker-compose.dev.yml`
(`registry-htpasswd-init`), that's `registry-admin` / `registry1234`.

## Use it as a workload

In the "opret workload"-popup on `MonitorPage`, fill in:

- **Docker image**: `localhost:5000/test-workload:latest` (or whatever host:port the registry is
  reachable at from Backend API/Execution Controller - `DOCKER_REGISTRY_URL`)
- **vCPU / RAM**: any small values are enough - the image does no real CPU/memory work, it just
  sleeps and does a tiny DB write. Respect P.3's 1 GB/workload cap.
- **workloadType**: `ai-training` or `video-rendering` - either is fine, the image doesn't behave
  differently per type, only the Estimator's `sizeHint` normalization does.
- **sizeHint**: optional, per §7 (e.g. `{ "epochs": 1, "datasetSizeSamples": 1 }` for
  `ai-training`) - fine to omit for a first smoke test.
- **deadline**: far enough out that the Scheduler has room to place an execution window.

To specifically test pause/resume/stop without waiting for the scheduler, use whatever
admin/debug path already exists to trigger those calls directly against a running workload's
container.
