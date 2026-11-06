# Test workload image

Minimal Docker image to use as a real workload when testing the MVP end-to-end (US 2.1-2.4, P.1,
R.1, R.6). A test fixture, not part of the Execution Controller itself - kept in this repo because it
exercises exactly the Execution Controller's checkpoint, pause/resume and progress behaviour. The
Execution Controller's own Dockerfile only copies `src/`, so this folder never ends up in its image.

## What it does

- Runs `TOTAL_STEPS` steps (default 60), sleeping `STEP_SECONDS` (default 2) between each - so a
  run takes ~2 minutes by default. The system passes no environment variables to a workload, so for a
  longer/shorter run build a separate tag with other defaults (`ENV` in the Dockerfile), or override
  them with `-e` when running the image locally.
- Logs one line per step to stdout, so you can watch progress via `docker logs` on the execution
  host (or wherever Backend API/Execution Controller surface container logs).
- Writes a checkpoint (`checkpoint.json`, the last finished step) to its output volume after every
  step, atomically (temporary file + rename), and resumes from it when started again on the same
  volume. The volume is mounted at the workload's `outputPath`, `/data/output` by default; set
  `OUTPUT_DIR` in a separate tag if you create the workload with another `outputPath`. This is what exercises R.6
  ("continue from the latest checkpoint when the system restarts it after an interruption") -
  pause/resume via `docker pause`/`unpause` (R.1) needs no handling from the workload itself (cgroup
  freezer), but an interruption and restart does, and this proves it round-trips.
- After every step it prints `CAWSS_PROGRESS=<0-100>` on stdout - the platform's progress
  convention (backend-api `contracts.md`). If the workload runs past its last planned window, the
  Execution Controller keeps it running and reports this progress, and Backend API re-estimates the
  finish time from it.
- When all steps are done it writes `result.txt` to the volume, so the output download (US 4.2) has
  a result next to the checkpoint.
- Handles SIGTERM (what `StopAsync` sends before the grace-period SIGKILL) by finishing the
  current step's checkpoint write and exiting cleanly instead of being killed mid-write.

## Build

```
docker build -t test-workload:latest test-workload
```

## Push to the self-hosted registry (KA-04)

Registry runs at `localhost:5000` in dev (`docker-compose.dev.yml`). Get your credential on the
registry page (the password is shown once, not persisted anywhere, see CLAUDE.md §8) and push into
your own namespace, which the page shows (e.g. `devuser-dev.test`); the registry's token
authentication refuses any other:

```
docker login localhost:5000 -u <your login email>
docker tag test-workload:latest localhost:5000/<your-namespace>/test-workload:latest
docker push localhost:5000/<your-namespace>/test-workload:latest
```

If you only have the bootstrap credential seeded in `docker-compose.dev.yml`
(`registry-htpasswd-init`), that's `registry-admin` / `registry1234`.

## Use it as a workload

In the "Create Workload" popup on `MonitorPage`, fill in:

- **Docker image**: pick `<your-namespace>/test-workload:latest` in the image picker (it adds the
  registry host, `VITE_DOCKER_REGISTRY_PUBLIC_URL`)
- **vCPU / RAM**: 1 vCPU and a small RAM value are enough - the image does no real CPU/memory work, it
  just sleeps and writes a tiny file. P.5 allows at most 2 vCPU and 2 GB per workload.
- **workloadType**: `ai-training` or `video-rendering` - either is fine, the image doesn't behave
  differently per type, only the Estimator's size does.
- **The type's fields**: required (CLAUDE.md §7), e.g. epochs 1 and dataset size 1 for `ai-training`.
  Use values no real calibration workload uses, so the test run doesn't end up in the Estimator's
  history next to them.
- **deadline**: far enough out that the Scheduler has room to place an execution window.

There is no request to pause or resume a workload directly: the Execution Controller does that at its
execution windows' boundaries. To test a stop, cancel the workload on `MonitorPage`.
