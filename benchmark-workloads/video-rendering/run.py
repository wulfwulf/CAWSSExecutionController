"""Benchmark workload for workloadType "video-rendering".

Renders DURATION_SECONDS of synthetic RESOLUTION video at FRAME_RATE with ffmpeg/libx264, so at a given
resolution its work is proportional to the Estimator's size for this type, durationSeconds x frameRate
(the frames); the Estimator compares a video only with runs at the same resolution.
The video is rendered in segments of SEGMENT_SECONDS; each finished segment in the output volume is
the checkpoint, so a restarted container renders only the segments that are missing.
"""

import json
import logging
import math
import os
import shutil
import signal
import subprocess
import sys
import time

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s", stream=sys.stdout)
log = logging.getLogger("video-rendering")

DURATION_SECONDS = int(os.environ["DURATION_SECONDS"])
FRAME_RATE = int(os.environ["FRAME_RATE"])
RESOLUTION = os.environ.get("RESOLUTION", "1280x720")
WIDTH, HEIGHT = (int(part) for part in RESOLUTION.split("x"))
PRESET = os.environ.get("PRESET", "medium")
CRF = os.environ.get("CRF", "23")
# Caps the bitrate: the noise is incompressible, and without a cap 1 minute of 720p is ~190 MB. "auto"
# keeps the bits per pixel of 2 Mbit/s at 720p, so every resolution gets the same encoding work per pixel.
MAX_BITRATE = os.environ.get("MAX_BITRATE", "auto")
if MAX_BITRATE == "auto":
    MAX_BITRATE = f"{round(2000 * WIDTH * HEIGHT / (1280 * 720))}k"
SEGMENT_SECONDS = int(os.environ.get("SEGMENT_SECONDS", "10"))
# The workload's output volume (US 4.7); /data/output unless the workload was created with another outputPath.
OUTPUT_DIR = os.environ.get("OUTPUT_DIR", "/data/output")
SEGMENT_DIR = os.path.join(OUTPUT_DIR, "segments")
RESULT_PATH = os.path.join(OUTPUT_DIR, "result.json")
VIDEO_PATH = os.path.join(OUTPUT_DIR, "render.mp4")

TOTAL_FRAMES = DURATION_SECONDS * FRAME_RATE

_current_ffmpeg = None


def _handle_sigterm(signum, frame):
    # A stop (SIGTERM) ends the running segment's ffmpeg; its unfinished .tmp file is never renamed,
    # so the finished segments stay the checkpoint.
    log.info("received SIGTERM - stopping ffmpeg, finished segments are kept")
    if _current_ffmpeg is not None:
        _current_ffmpeg.terminate()
    sys.exit(143)


signal.signal(signal.SIGTERM, _handle_sigterm)


def _cpu_limit():
    """vCPUs the container may use (its cgroup quota), so ffmpeg doesn't start a thread per host core."""
    try:
        with open("/sys/fs/cgroup/cpu.max", encoding="utf-8") as cpu_max:
            quota, period = cpu_max.read().split()
        if quota != "max":
            return max(1, math.ceil(int(quota) / int(period)))
    except (OSError, ValueError):
        pass
    return os.cpu_count() or 1


def _segments():
    """(index, start second, length in seconds) for every segment of the video."""
    count = math.ceil(DURATION_SECONDS / SEGMENT_SECONDS)
    return [
        (index, index * SEGMENT_SECONDS, min(SEGMENT_SECONDS, DURATION_SECONDS - index * SEGMENT_SECONDS))
        for index in range(count)
    ]


def _segment_path(index):
    return os.path.join(SEGMENT_DIR, f"segment_{index:05d}.mp4")


class _Progress:
    """Prints CAWSS_PROGRESS=<0-100> (backend-api workload-conventions.md) whenever the percentage changes."""

    def __init__(self):
        self._last = -1

    def report(self, frames_done):
        percent = min(100, 100 * frames_done // TOTAL_FRAMES)
        if percent != self._last:
            self._last = percent
            print(f"CAWSS_PROGRESS={percent}", flush=True)


def _render_segment(index, start, length, threads, frames_before, progress):
    global _current_ffmpeg
    # testsrc2 with temporal noise doesn't compress trivially, so encoding stays realistically heavy.
    # The hue rotation is offset by the segment's start, so consecutive segments differ.
    source = f"testsrc2=size={WIDTH}x{HEIGHT}:rate={FRAME_RATE}:duration={length}"
    video_filter = f"noise=alls=20:allf=t+u,hue=H=2*PI*(t+{start})/10"
    temporary_path = _segment_path(index) + ".tmp"
    command = [
        "ffmpeg", "-hide_banner", "-loglevel", "error", "-nostats", "-y",
        "-f", "lavfi", "-i", source,
        "-vf", video_filter,
        "-c:v", "libx264", "-preset", PRESET, "-crf", CRF, "-maxrate", MAX_BITRATE, "-bufsize", MAX_BITRATE,
        "-pix_fmt", "yuv420p",
        "-threads", str(threads),
        "-progress", "pipe:1",
        "-f", "mp4", temporary_path,
    ]
    _current_ffmpeg = subprocess.Popen(command, stdout=subprocess.PIPE, text=True)
    for line in _current_ffmpeg.stdout:
        if line.startswith("frame="):
            progress.report(frames_before + int(line.split("=", 1)[1]))
    exit_code = _current_ffmpeg.wait()
    _current_ffmpeg = None
    if exit_code != 0:
        raise RuntimeError(f"ffmpeg failed for segment {index} with exit code {exit_code}")
    # Renamed only when complete, so a crash mid-segment never leaves a half segment as finished.
    os.replace(temporary_path, _segment_path(index))


def _concatenate(segments):
    list_path = os.path.join(SEGMENT_DIR, "segments.txt")
    with open(list_path, "w", encoding="utf-8") as segment_list:
        for index, _, _ in segments:
            segment_list.write(f"file '{_segment_path(index)}'\n")
    temporary_path = VIDEO_PATH + ".tmp"
    subprocess.run(
        ["ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0",
         "-i", list_path, "-c", "copy", "-movflags", "+faststart", "-f", "mp4", temporary_path],
        check=True,
    )
    os.replace(temporary_path, VIDEO_PATH)


def main():
    if os.path.exists(RESULT_PATH):
        log.info("result.json already exists - the render finished in an earlier run")
        print("CAWSS_PROGRESS=100", flush=True)
        return

    os.makedirs(SEGMENT_DIR, exist_ok=True)
    threads = _cpu_limit()
    segments = _segments()
    log.info(
        "video-rendering: duration=%ss frameRate=%s frames=%s resolution=%s preset=%s crf=%s maxBitrate=%s segments=%s threads=%s",
        DURATION_SECONDS, FRAME_RATE, TOTAL_FRAMES, RESOLUTION, PRESET, CRF, MAX_BITRATE, len(segments), threads,
    )

    progress = _Progress()
    started = time.monotonic()
    frames_before = 0
    rendered_now = 0
    for index, start, length in segments:
        segment_frames = length * FRAME_RATE
        if os.path.exists(_segment_path(index)):
            frames_before += segment_frames
            continue
        _render_segment(index, start, length, threads, frames_before, progress)
        frames_before += segment_frames
        rendered_now += 1
        progress.report(frames_before)
    if rendered_now < len(segments):
        log.info("resumed from checkpoint: %s of %s segments were already rendered", len(segments) - rendered_now, len(segments))

    _concatenate(segments)
    shutil.rmtree(SEGMENT_DIR)
    wall_seconds = round(time.monotonic() - started, 1)

    result = {
        "workloadType": "video-rendering",
        "fields": {"durationSeconds": DURATION_SECONDS, "frameRate": FRAME_RATE, "width": WIDTH, "height": HEIGHT},
        "size": TOTAL_FRAMES,
        "resolution": RESOLUTION,
        "preset": PRESET,
        "crf": CRF,
        "maxBitrate": MAX_BITRATE,
        "threads": threads,
        "segmentsRenderedThisRun": rendered_now,
        "wallSecondsThisRun": wall_seconds,
    }
    temporary_path = RESULT_PATH + ".tmp"
    with open(temporary_path, "w", encoding="utf-8") as result_file:
        json.dump(result, result_file, indent=2)
    os.replace(temporary_path, RESULT_PATH)
    print("CAWSS_PROGRESS=100", flush=True)
    log.info("render finished in %ss: %s", wall_seconds, VIDEO_PATH)
    print(json.dumps(result), flush=True)


if __name__ == "__main__":
    main()
