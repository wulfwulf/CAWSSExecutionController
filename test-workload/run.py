import logging
import os
import signal
import sys
import time

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s", stream=sys.stdout)
log = logging.getLogger("test-workload")

TOTAL_STEPS = int(os.environ.get("TOTAL_STEPS", "60"))
STEP_SECONDS = float(os.environ.get("STEP_SECONDS", "2"))
# EXECUTION_DB_URL is a standard postgresql:// URL psycopg2 accepts directly; the older
# EXECUTION_DB_CONNECTION_STRING is .NET/Npgsql keyword format, which psycopg2 rejects ("invalid dsn").
DB_CONN = os.environ.get("EXECUTION_DB_URL") or os.environ.get("EXECUTION_DB_CONNECTION_STRING")

# Docker's pause/resume (used by Execution Controller's PauseAsync/ResumeAsync) freezes the
# process at the cgroup level - nothing to handle here. Only a real stop (SIGTERM, sent by
# StopAsync before the grace-period SIGKILL) needs explicit handling, so the checkpoint written
# just before this fires can be verified as the last consistent state (R.1).
_shutdown = False


def _handle_sigterm(signum, frame):
    global _shutdown
    log.info("received SIGTERM - finishing current step, then exiting")
    _shutdown = True


signal.signal(signal.SIGTERM, _handle_sigterm)


def _get_db_conn():
    if not DB_CONN:
        log.info("no EXECUTION_DB_CONNECTION_STRING set - running without checkpointing")
        return None
    try:
        import psycopg2
        return psycopg2.connect(DB_CONN)
    except Exception as exc:
        log.warning("could not connect to execution database: %s", exc)
        return None


def _ensure_schema(conn):
    with conn, conn.cursor() as cur:
        cur.execute(
            """
            CREATE TABLE IF NOT EXISTS checkpoints (
                id INTEGER PRIMARY KEY,
                step INTEGER NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
            )
            """
        )
        # Platform progress convention (backend-api contracts.md): Execution Controller reads the newest
        # percent_complete from here when a workload runs past its planned windows, and Backend API
        # re-estimates the finish time from it. Optional for workloads; this one reports it.
        cur.execute(
            """
            CREATE TABLE IF NOT EXISTS progress (
                id INTEGER PRIMARY KEY,
                percent_complete NUMERIC(5, 2) NOT NULL,
                updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
            )
            """
        )


def _load_checkpoint(conn):
    with conn, conn.cursor() as cur:
        cur.execute("SELECT step FROM checkpoints WHERE id = 1")
        row = cur.fetchone()
        return row[0] if row else 0


def _save_checkpoint(conn, step):
    with conn, conn.cursor() as cur:
        cur.execute(
            """
            INSERT INTO checkpoints (id, step, updated_at) VALUES (1, %s, now())
            ON CONFLICT (id) DO UPDATE SET step = EXCLUDED.step, updated_at = EXCLUDED.updated_at
            """,
            (step,),
        )
        cur.execute(
            """
            INSERT INTO progress (id, percent_complete, updated_at) VALUES (1, %s, now())
            ON CONFLICT (id) DO UPDATE SET percent_complete = EXCLUDED.percent_complete, updated_at = EXCLUDED.updated_at
            """,
            (round(100.0 * step / TOTAL_STEPS, 2),),
        )


def main():
    log.info(
        "test workload starting: TOTAL_STEPS=%s STEP_SECONDS=%s db=%s",
        TOTAL_STEPS, STEP_SECONDS, "connected" if DB_CONN else "none",
    )

    conn = _get_db_conn()
    start_step = 0
    if conn:
        _ensure_schema(conn)
        start_step = _load_checkpoint(conn)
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
        if conn:
            _save_checkpoint(conn, step)

    if finished:
        log.info("all %s steps complete - workload finished", TOTAL_STEPS)

    if conn:
        conn.close()


if __name__ == "__main__":
    main()
