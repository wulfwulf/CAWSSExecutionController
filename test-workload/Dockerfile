FROM python:3.12-slim

WORKDIR /app
RUN pip install --no-cache-dir psycopg2-binary
COPY run.py .

# Defaults: ~2 minutes total. Override per test run with -e TOTAL_STEPS=... -e STEP_SECONDS=...
ENV TOTAL_STEPS=60 \
    STEP_SECONDS=2

# Matches what StopAsync sends (SIGTERM, then SIGKILL after the grace period) - default anyway,
# stated explicitly so it's not accidentally relied on.
STOPSIGNAL SIGTERM

CMD ["python", "-u", "run.py"]
