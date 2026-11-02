"""Builds the benchmark workloads in every calibration size and pushes them to the system's registry.

Usage (after `docker login <registry>` with the credential from the web app's registry page):

    python build_and_push.py --registry <host>:5443 --email <your login email>

Prints the dockerImage and fields to create each workload with. The variants of a workload share all
layers, so only the first push of each uploads anything.
"""

import argparse
import json
import pathlib
import re
import subprocess

HERE = pathlib.Path(__file__).resolve().parent

# Sizes for the calibration runs, chosen to take roughly 5-40 minutes each on 2 vCPU (README.md).
# (durationSeconds, frameRate, width, height)
VIDEO_RENDERING_SIZES = [
    (600, 24, 1280, 720), (600, 30, 1280, 720), (900, 24, 1280, 720), (900, 30, 1280, 720),
    (1200, 24, 1280, 720), (1200, 30, 1280, 720), (1800, 24, 1280, 720), (2400, 24, 1280, 720),
    (1200, 24, 854, 480), (1800, 30, 854, 480),
    (300, 30, 1920, 1080), (600, 24, 1920, 1080),
    (150, 24, 2560, 1440), (240, 24, 2560, 1440),
    (60, 24, 3840, 2160), (90, 24, 3840, 2160),
]
AI_TRAINING_SIZES = [
    (5, 100_000), (10, 50_000), (10, 100_000), (20, 50_000), (15, 100_000), (20, 100_000),
    (10, 250_000), (25, 100_000),
]


def namespace_for(email):
    """The user's registry namespace: must match the Backend API's RegistryImageOwnership.NamespaceFor."""
    slug = re.sub(r"[^a-z0-9._-]+", "-", email.lower()).strip("-._")
    return slug or "user"


def run(*command):
    print("+", " ".join(command), flush=True)
    subprocess.run(command, check=True)


def variants(registry, namespace):
    for duration_seconds, frame_rate, width, height in VIDEO_RENDERING_SIZES:
        yield {
            "folder": "video-rendering",
            "image": f"{registry}/{namespace}/video-rendering:d{duration_seconds}-f{frame_rate}-{height}p",
            "buildArgs": {"DURATION_SECONDS": duration_seconds, "FRAME_RATE": frame_rate, "RESOLUTION": f"{width}x{height}"},
            "workloadType": "video-rendering",
            "fields": {"durationSeconds": duration_seconds, "frameRate": frame_rate, "width": width, "height": height},
            # x264 needs ~500 MB at 1080p, ~850 MB at 1440p and 1.9-2 GB at 4K.
            "ramMb": 512 if width * height <= 1280 * 720 else 1024 if width * height <= 2560 * 1440 else 2048,
        }
    for epochs, dataset_size_samples in AI_TRAINING_SIZES:
        yield {
            "folder": "ai-training",
            "image": f"{registry}/{namespace}/ai-training:e{epochs}-n{dataset_size_samples}",
            "buildArgs": {"EPOCHS": epochs, "DATASET_SIZE_SAMPLES": dataset_size_samples},
            "workloadType": "ai-training",
            "fields": {"epochs": epochs, "datasetSizeSamples": dataset_size_samples},
            "ramMb": 512,
        }


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--registry", required=True, help="registry host:port, e.g. <server>.ts.net:5443")
    parser.add_argument("--email", required=True, help="the email you log in with; decides your namespace")
    parser.add_argument("--type", choices=["video-rendering", "ai-training"], help="only build this workload type")
    parser.add_argument("--no-push", action="store_true", help="build and tag only")
    arguments = parser.parse_args()

    registry = re.sub(r"^https?://", "", arguments.registry).rstrip("/")
    selected = [variant for variant in variants(registry, namespace_for(arguments.email))
                if arguments.type in (None, variant["workloadType"])]

    for variant in selected:
        build_args = [part for name, value in variant["buildArgs"].items() for part in ("--build-arg", f"{name}={value}")]
        run("docker", "build", "-t", variant["image"], *build_args, str(HERE / variant["folder"]))
        if not arguments.no_push:
            run("docker", "push", variant["image"])

    print("\nCreate one workload per line (vCPU 2):")
    for variant in selected:
        print(f"{variant['workloadType']:16} {variant['image']}  RAM {variant['ramMb']} MB  "
              f"fields {json.dumps(variant['fields'])}")


if __name__ == "__main__":
    main()
