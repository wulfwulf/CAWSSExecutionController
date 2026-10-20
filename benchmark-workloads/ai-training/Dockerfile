FROM python:3.12-slim

# CPU-only wheel: the execution node has no GPU, and it keeps the image several GB smaller.
RUN pip install --no-cache-dir torch==2.5.1 --index-url https://download.pytorch.org/whl/cpu

WORKDIR /app
COPY run.py .

# The system passes no parameters to a workload's container, so the size is baked in at build time and
# must match the sizeHint the workload is created with ({ "epochs": ..., "datasetSizeSamples": ... }).
ARG EPOCHS=10
ARG DATASET_SIZE_SAMPLES=50000
ENV EPOCHS=${EPOCHS} \
    DATASET_SIZE_SAMPLES=${DATASET_SIZE_SAMPLES} \
    BATCH_SIZE=64 \
    LEARNING_RATE=0.01 \
    CHECKPOINT_EVERY_SECONDS=60 \
    SEED=42

# Matches what the Execution Controller's stop sends (SIGTERM, then SIGKILL after the grace period).
STOPSIGNAL SIGTERM

CMD ["python", "-u", "run.py"]
