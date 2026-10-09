FROM python:3.12-slim

WORKDIR /app
COPY run.py .

# Defaults: ~2 minutes total. Override per test run with -e TOTAL_STEPS=... -e STEP_SECONDS=...
ENV TOTAL_STEPS=60 \
    STEP_SECONDS=2

# Matches what StopAsync sends (SIGTERM, then SIGKILL after the grace period).
STOPSIGNAL SIGTERM

CMD ["python", "-u", "run.py"]
