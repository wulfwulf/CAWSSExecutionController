"""Benchmark workload for workloadType "ai-training".

Trains a small CNN on CPU with PyTorch for EPOCHS epochs over a synthetic image dataset of
DATASET_SIZE_SAMPLES samples, so its work is proportional to the Estimator's size for this type,
epochs x datasetSizeSamples. The dataset is generated batch by batch from a seed instead of being held
in memory, so any dataset size fits in the 1 GB per workload (P.3). A checkpoint (model, optimizer and
position) is saved to the output volume every CHECKPOINT_EVERY_SECONDS and after every epoch, and a
restarted container continues from it.
"""

import json
import logging
import math
import os
import signal
import sys
import time

import torch
from torch import nn

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s", stream=sys.stdout)
log = logging.getLogger("ai-training")

EPOCHS = int(os.environ["EPOCHS"])
DATASET_SIZE_SAMPLES = int(os.environ["DATASET_SIZE_SAMPLES"])
BATCH_SIZE = int(os.environ.get("BATCH_SIZE", "64"))
LEARNING_RATE = float(os.environ.get("LEARNING_RATE", "0.01"))
CHECKPOINT_EVERY_SECONDS = float(os.environ.get("CHECKPOINT_EVERY_SECONDS", "60"))
SEED = int(os.environ.get("SEED", "42"))
# The workload's output volume (US 4.7); /data/output unless the workload was created with another outputPath.
OUTPUT_DIR = os.environ.get("OUTPUT_DIR", "/data/output")
CHECKPOINT_PATH = os.path.join(OUTPUT_DIR, "checkpoint", "checkpoint.pt")
MODEL_PATH = os.path.join(OUTPUT_DIR, "model.pt")
METRICS_PATH = os.path.join(OUTPUT_DIR, "metrics.json")
RESULT_PATH = os.path.join(OUTPUT_DIR, "result.json")

NUM_CLASSES = 10
IMAGE_SHAPE = (3, 32, 32)
BATCHES_PER_EPOCH = math.ceil(DATASET_SIZE_SAMPLES / BATCH_SIZE)
TOTAL_BATCHES = EPOCHS * BATCHES_PER_EPOCH

_stop_requested = False


def _handle_sigterm(signum, frame):
    # Finishes the current batch, saves a checkpoint and exits 143, so the stop is treated as an
    # interruption (backend-api workload-conventions.md "Restart behaviour").
    global _stop_requested
    log.info("received SIGTERM - saving a checkpoint after the current batch")
    _stop_requested = True


signal.signal(signal.SIGTERM, _handle_sigterm)


def _cpu_limit():
    """vCPUs the container may use (its cgroup quota), so PyTorch doesn't start a thread per host core."""
    try:
        with open("/sys/fs/cgroup/cpu.max", encoding="utf-8") as cpu_max:
            quota, period = cpu_max.read().split()
        if quota != "max":
            return max(1, math.ceil(int(quota) / int(period)))
    except (OSError, ValueError):
        pass
    return os.cpu_count() or 1


class SyntheticImages:
    """A deterministic 10-class dataset: each class is a smooth random pattern, each sample that
    pattern plus noise. Batch b always holds the same samples, so the dataset is identical every epoch."""

    def __init__(self):
        generator = torch.Generator().manual_seed(SEED)
        patterns = torch.randn(NUM_CLASSES, *IMAGE_SHAPE, generator=generator)
        self._prototypes = nn.functional.avg_pool2d(patterns, kernel_size=5, stride=1, padding=2)

    def batch(self, batch_index):
        start = batch_index * BATCH_SIZE
        size = min(BATCH_SIZE, DATASET_SIZE_SAMPLES - start)
        generator = torch.Generator().manual_seed(SEED * 1_000_003 + batch_index)
        labels = torch.randint(0, NUM_CLASSES, (size,), generator=generator)
        noise = torch.randn(size, *IMAGE_SHAPE, generator=generator)
        return self._prototypes[labels] + 1.5 * noise, labels


def _model():
    return nn.Sequential(
        nn.Conv2d(3, 32, 3, padding=1), nn.BatchNorm2d(32), nn.ReLU(), nn.MaxPool2d(2),
        nn.Conv2d(32, 64, 3, padding=1), nn.BatchNorm2d(64), nn.ReLU(), nn.MaxPool2d(2),
        nn.Conv2d(64, 128, 3, padding=1), nn.BatchNorm2d(128), nn.ReLU(), nn.AdaptiveAvgPool2d(1),
        nn.Flatten(), nn.Linear(128, NUM_CLASSES),
    )


def _batch_order(epoch):
    """The order the batches are visited in, shuffled per epoch and reproducible on resume."""
    return torch.randperm(BATCHES_PER_EPOCH, generator=torch.Generator().manual_seed(SEED + epoch)).tolist()


def _save_atomically(state, path):
    # Saved to a temporary file and renamed, so a crash mid-write never leaves a half-written file.
    os.makedirs(os.path.dirname(path), exist_ok=True)
    temporary_path = path + ".tmp"
    torch.save(state, temporary_path)
    os.replace(temporary_path, path)


def _write_json(data, path):
    temporary_path = path + ".tmp"
    with open(temporary_path, "w", encoding="utf-8") as json_file:
        json.dump(data, json_file, indent=2)
    os.replace(temporary_path, path)


class _Progress:
    """Prints CAWSS_PROGRESS=<0-100> (backend-api workload-conventions.md) whenever the percentage changes."""

    def __init__(self):
        self._last = -1

    def report(self, batches_done):
        percent = min(100, 100 * batches_done // TOTAL_BATCHES)
        if percent != self._last:
            self._last = percent
            print(f"CAWSS_PROGRESS={percent}", flush=True)


def main():
    if os.path.exists(RESULT_PATH):
        log.info("result.json already exists - the training finished in an earlier run")
        print("CAWSS_PROGRESS=100", flush=True)
        return

    threads = _cpu_limit()
    torch.set_num_threads(threads)
    torch.set_num_interop_threads(1)
    torch.manual_seed(SEED)

    dataset = SyntheticImages()
    model = _model()
    optimizer = torch.optim.SGD(model.parameters(), lr=LEARNING_RATE, momentum=0.9)
    loss_function = nn.CrossEntropyLoss()

    epoch, position, metrics = 0, 0, []
    epoch_loss, epoch_correct, epoch_samples = 0.0, 0, 0
    if os.path.exists(CHECKPOINT_PATH):
        checkpoint = torch.load(CHECKPOINT_PATH, weights_only=False)
        model.load_state_dict(checkpoint["model"])
        optimizer.load_state_dict(checkpoint["optimizer"])
        epoch, position, metrics = checkpoint["epoch"], checkpoint["position"], checkpoint["metrics"]
        epoch_loss, epoch_correct, epoch_samples = checkpoint["epochTotals"]
        log.info("resuming from checkpoint at epoch %s, batch %s of %s", epoch + 1, position, BATCHES_PER_EPOCH)

    log.info(
        "ai-training: epochs=%s datasetSizeSamples=%s batchSize=%s batchesPerEpoch=%s threads=%s",
        EPOCHS, DATASET_SIZE_SAMPLES, BATCH_SIZE, BATCHES_PER_EPOCH, threads,
    )

    def save_checkpoint():
        _save_atomically({
            "model": model.state_dict(), "optimizer": optimizer.state_dict(),
            "epoch": epoch, "position": position, "metrics": metrics,
            "epochTotals": (epoch_loss, epoch_correct, epoch_samples),
        }, CHECKPOINT_PATH)

    progress = _Progress()
    started = time.monotonic()
    last_checkpoint = started
    epoch_started = started
    model.train()
    while epoch < EPOCHS:
        order = _batch_order(epoch)
        while position < BATCHES_PER_EPOCH:
            images, labels = dataset.batch(order[position])
            optimizer.zero_grad()
            outputs = model(images)
            loss = loss_function(outputs, labels)
            loss.backward()
            optimizer.step()

            epoch_loss += loss.item() * labels.size(0)
            epoch_correct += (outputs.argmax(dim=1) == labels).sum().item()
            epoch_samples += labels.size(0)
            position += 1
            progress.report(epoch * BATCHES_PER_EPOCH + position)

            if _stop_requested:
                save_checkpoint()
                log.info("checkpoint saved at epoch %s, batch %s - exiting", epoch + 1, position)
                sys.exit(143)
            if time.monotonic() - last_checkpoint >= CHECKPOINT_EVERY_SECONDS:
                save_checkpoint()
                last_checkpoint = time.monotonic()

        epoch_seconds = round(time.monotonic() - epoch_started, 1)
        metrics.append({
            "epoch": epoch + 1,
            "loss": round(epoch_loss / epoch_samples, 4),
            "accuracy": round(epoch_correct / epoch_samples, 4),
            "seconds": epoch_seconds,
        })
        log.info("epoch %s/%s: loss=%.4f accuracy=%.4f (%ss)", epoch + 1, EPOCHS,
                 metrics[-1]["loss"], metrics[-1]["accuracy"], epoch_seconds)
        epoch, position = epoch + 1, 0
        epoch_loss, epoch_correct, epoch_samples = 0.0, 0, 0
        epoch_started = time.monotonic()
        save_checkpoint()
        last_checkpoint = time.monotonic()

    _save_atomically(model.state_dict(), MODEL_PATH)
    _write_json(metrics, METRICS_PATH)
    result = {
        "workloadType": "ai-training",
        "sizeHint": {"epochs": EPOCHS, "datasetSizeSamples": DATASET_SIZE_SAMPLES},
        "size": EPOCHS * DATASET_SIZE_SAMPLES,
        "batchSize": BATCH_SIZE,
        "threads": threads,
        "finalAccuracy": metrics[-1]["accuracy"] if metrics else None,
        "wallSecondsThisRun": round(time.monotonic() - started, 1),
    }
    _write_json(result, RESULT_PATH)
    os.remove(CHECKPOINT_PATH)
    os.rmdir(os.path.dirname(CHECKPOINT_PATH))
    print("CAWSS_PROGRESS=100", flush=True)
    log.info("training finished: %s", MODEL_PATH)
    print(json.dumps(result), flush=True)


if __name__ == "__main__":
    main()
