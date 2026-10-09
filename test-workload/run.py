import json
import logging
import os
import signal
import sys
import time

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s", stream=sys.stdout)
log = logging.getLogger("test-workload")

TOTAL_STEPS = int(os.environ.get("TOTAL_STEPS", "60"))
STEP_SECONDS = float(os.environ.get("STEP_SECONDS", "2"))
# The workload's output volume (US 4.7); /data/output unless the workload was created with another outputPath.
OUTPUT_DIR = os.environ.get("OUTPUT_DIR", "/data/output")
CHECKPOINT_PATH = os.path.join(OUTPUT_DIR, "checkpoint.json")
RESULT_PATH = os.path.join(OUTPUT_DIR, "result.txt")

# Docker pause/resume freezes the process, so only SIGTERM (StopAsync) needs handling, so the last
# checkpoint can be verified as consistent (R.1).
_shutdown = False


def _handle_sigterm(signum, frame):
    global _shutdown
    log.info("received SIGTERM - finishing current step, then exiting")
    _shutdown = True


signal.signal(signal.SIGTERM, _handle_sigterm)


def _load_checkpoint():
    try:
        with open(CHECKPOINT_PATH, encoding="utf-8") as checkpoint:
            return json.load(checkpoint)["step"]
    except FileNotFoundError:
        return 0


def _save_checkpoint(step):
    # Written to a temporary file and renamed, so a crash mid-write never leaves a half-written checkpoint.
    temporary_path = CHECKPOINT_PATH + ".tmp"
    with open(temporary_path, "w", encoding="utf-8") as checkpoint:
        json.dump({"step": step, "totalSteps": TOTAL_STEPS}, checkpoint)
        checkpoint.flush()
        os.fsync(checkpoint.fileno())
    os.replace(temporary_path, CHECKPOINT_PATH)


def _report_progress(step):
    # Progress convention (backend-api contracts.md): read by the Execution Controller from stdout.
    print(f"CAWSS_PROGRESS={100 * step // TOTAL_STEPS}", flush=True)


def main():
    os.makedirs(OUTPUT_DIR, exist_ok=True)
    log.info("test workload starting: TOTAL_STEPS=%s STEP_SECONDS=%s OUTPUT_DIR=%s", TOTAL_STEPS, STEP_SECONDS, OUTPUT_DIR)

    start_step = _load_checkpoint()
    if start_step:
        log.info("resuming from checkpoint at step %s (proves stop/resume kept state intact)", start_step)

    finished = True
    for step in range(start_step + 1, TOTAL_STEPS + 1):
        if _shutdown:
            log.info("stopping before step %s (last saved checkpoint stays authoritative)", step)
            finished = False
            break
        time.sleep(STEP_SECONDS)
        log.info("step %s/%s complete", step, TOTAL_STEPS)
        _save_checkpoint(step)
        _report_progress(step)

    if finished:
        with open(RESULT_PATH, "w", encoding="utf-8") as result:
            result.write(f"completed {TOTAL_STEPS} steps\n")
        log.info("all %s steps complete - workload finished, result in %s", TOTAL_STEPS, RESULT_PATH)


if __name__ == "__main__":
    main()
