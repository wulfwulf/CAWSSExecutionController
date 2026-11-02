# Benchmark workloads

Real workloads of both workload types, for calibrating the Backend API's Estimator: running them on
the production server gives it completed workloads to learn runtimes from. Like `test-workload`, a
fixture next to the Execution Controller, not part of its image (its Dockerfile only copies `src/`).

| Folder | workloadType | What it does | Size the Estimator uses |
|---|---|---|---|
| `video-rendering/` | `video-rendering` | Renders synthetic video (`RESOLUTION`, 1280x720 by default) with ffmpeg/libx264 (preset medium, CRF 23, at most 2 Mbit/s per 720p's pixel count) | `durationSeconds` × `frameRate` (frames), compared only with renders at the same `width` × `height` |
| `ai-training/` | `ai-training` | Trains a small CNN on CPU with PyTorch on a synthetic 10-class 32x32 image dataset | `epochs` × `datasetSizeSamples` |

Both follow backend-api's `docs/architecture/workload-conventions.md`:

- Output goes to the output volume (`/data/output`): `render.mp4` and `result.json`, or `model.pt`,
  `metrics.json` and `result.json`.
- Checkpoints: the video is rendered in 10-second segments, and each finished segment is kept; the
  training saves model, optimizer and position every 60 seconds and after every epoch. Both are written
  atomically, and a restarted container continues from them. A stop (SIGTERM) exits with 143, so it
  counts as an interruption and the workload is started again.
- `CAWSS_PROGRESS=<0-100>` on stdout whenever the percentage changes.
- They use as many threads as the container's vCPU quota (`/sys/fs/cgroup/cpu.max`), not one per host
  core.

## How the Estimator learns from them

The Backend API's `EstimatorAlgorithm`:

- It estimates from history only (backend-api CLAUDE.md §7): the median of `actual runtime / size` over
  the last 100 completed workloads of the same type, times the new size, from the first matching run.
  Without a matching run there is no estimate, and the workload runs straight away without pauses.
- For video, only runs at the same resolution (`width` × `height`, required for every video) match, since
  runtime per frame isn't proportional to the pixels (backend-api backlog #28).
- The actual runtime is the time the container ran, excluding pauses, rounded to whole minutes.

Four consequences for calibration runs:

1. **The size is baked into the image.** The system passes no parameters to a workload's container
   (the StartCommand carries only image, vCPU, RAM and output path), so each size is its own image tag,
   built with `--build-arg`. The workload's fields (`durationSeconds`, `frameRate`, `width`, `height`, or
   `epochs`, `datasetSizeSamples`) must match its tag, or the Estimator learns from wrong numbers.
2. **Calibrate each vCPU separately.** vCPU is 1 or 2, and the Estimator only compares a workload with
   runs at the same vCPU (backend-api decision log, 30/10/2026), so every vCPU needs its own history.
   The sizes below are chosen for 2 vCPU; at 1 vCPU a run takes about 1.5× as long.
3. **Give a video enough RAM for its resolution.** x264 peaks at about 260 MB at 720p, 510 MB at 1080p,
   860 MB at 1440p and 1.9-2 GB at 4K, at the 2 GB a workload may have (P.3); with less it slows
   down or is killed. The training peaks at about 260 MB.
4. **Runs should take minutes, not seconds.** Rounding to whole minutes makes a 2-minute run up to 25 %
   off; the sizes below take 7-40 minutes.

## Measured on the production server (2 vCPU)

Single runs, 17/10/2026 (1 GB):

| Workload | Size | Runtime | Throughput |
|---|---|---|---|
| video-rendering 720p | 1440 frames (60 s × 24 fps) | 38 s | 38 frames/s |
| video-rendering 720p | 7200 frames (300 s × 24 fps) | 272 s | 26 frames/s |
| ai-training | 20 000 (2 × 10 000) | 19 s | ~1370 samples/s per epoch |
| ai-training | 500 000 (10 × 50 000) | 447 s | 1120 samples/s |

Runtime is linear in size within a resolution (twice the frames, twice the time), and 1440 frames take
about as long at 24 as at 30 fps. But the two longer runs ran at the same time and were 25-30 % slower
than the short ones alone, most likely from the laptop's power profile and heat under sustained load.
Throughput therefore depends on what else runs on the server; that noise ends up in the Estimator's
history, and the median keeps single outliers from dominating it.

Per resolution, 20/10/2026 (1 GB, 60 s at 24 fps; 30 s at 1440p and 15 s at 4K):

| Resolution | Megapixels | Seconds per frame × megapixel | Peak RAM |
|---|---|---|---|
| 480p (854×480) | 0.41 | 0.037 | 135 MB |
| 720p (1280×720) | 0.92 | 0.028 | 259 MB |
| 1080p (1920×1080) | 2.07 | 0.029 | 514 MB |
| 1440p (2560×1440) | 3.69 | 0.042 | 856 MB |
| 4K (3840×2160) | 8.29 | 0.059 | 1024 MB |

The cost per pixel isn't constant: at 1440p a pixel costs about 1.5× and at 4K about 2× as much as at
720p (partly because x264 uses the whole 1 GB there), and 480p costs more per pixel too (a fixed cost per
frame). That's why the Estimator compares a video only with runs at its own resolution: over the 10
calibration runs that estimated each run within 5.8 % on average, against 18.5 % for frames × megapixels
and 150 % for frames across resolutions (backend-api backlog #28, which also says how many runs a type
and resolution need).

## Calibration runs

`build_and_push.py` builds 16 video and 8 training variants (about 7-40 minutes each at the
throughput above). The video tags end in the resolution's height; RAM is 512 MB up to 720p, 1024 MB at
1080p and 1440p, and 2048 MB at 4K.

| video-rendering tag | `durationSeconds`, `frameRate`, `width`×`height` | RAM |
|---|---|---|
| `d600-f24-720p`, `d600-f30-720p`, `d900-f24-720p`, `d900-f30-720p` | 600/900 s, 24/30 fps, 1280×720 | 512 MB |
| `d1200-f24-720p`, `d1200-f30-720p`, `d1800-f24-720p`, `d2400-f24-720p` | 1200-2400 s, 24/30 fps, 1280×720 | 512 MB |
| `d1200-f24-480p`, `d1800-f30-480p` | 1200/1800 s, 24/30 fps, 854×480 | 512 MB |
| `d300-f30-1080p`, `d600-f24-1080p` | 300/600 s, 30/24 fps, 1920×1080 | 1024 MB |
| `d150-f24-1440p`, `d240-f24-1440p` | 150/240 s, 24 fps, 2560×1440 | 1024 MB |
| `d60-f24-2160p`, `d90-f24-2160p` | 60/90 s, 24 fps, 3840×2160 | 2048 MB |

| ai-training tag | `epochs` × `datasetSizeSamples` |
|---|---|
| `e5-n100000`, `e10-n50000` | 5 × 100 000, 10 × 50 000 |
| `e10-n100000`, `e20-n50000` | 10 × 100 000, 20 × 50 000 |
| `e15-n100000`, `e20-n100000` | 15 × 100 000, 20 × 100 000 |
| `e10-n250000`, `e25-n100000` | 10 × 250 000, 25 × 100 000 |

1. In the web app, open the registry page, get your registry credential and run its `docker login`.
2. Build and push (from this folder; Python 3 and Docker on your own machine):

   ```
   python build_and_push.py --registry <PUBLIC_HOSTNAME>:5443 --email <your login email>
   ```

   It prints the dockerImage, RAM and fields for every variant. `--type video-rendering` or
   `--type ai-training` builds only one type, `--no-push` only builds.
3. Create one workload per variant: its `dockerImage`, RAM and fields from the output, its
   workloadType and vCPU 2, and start it.
   - The first run of a type (and resolution) has no estimate and runs straight away; every later one is
     estimated from the runs before it.
   - The Scheduler places a workload in the cheapest windows before its deadline, so a deadline a few
     hours out makes a run start soon.
   - A user can have 3 active workloads at a time, so the runs are spread over several batches.
4. Compare each workload's actual and expected plan in the web app: the deviation should shrink as
   history builds up.

Output: about 15 MB per minute of 720p video, scaled by the pixel count (the bitrate cap is), so ≈2.4 GB
for the eight 720p runs; a training run leaves under 1 MB. Like all output, it is deleted
`OUTPUT_RETENTION_DAYS` (default 7) after the workload finished.

## Run one locally

```
docker build -t video-rendering:d60-f24-1080p --build-arg DURATION_SECONDS=60 --build-arg FRAME_RATE=24 --build-arg RESOLUTION=1920x1080 video-rendering
docker run --rm --cpus 2 --memory 1g -v bench-output:/data/output video-rendering:d60-f24-1080p
```

`ai-training` the same way, with `EPOCHS` and `DATASET_SIZE_SAMPLES`. A `-e` overrides the baked-in size
when testing locally; the system itself can't.
