FROM python:3.12-slim

RUN apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY run.py .

# The system passes no parameters to a workload's container, so the size is baked in at build time and
# must match the sizeHint the workload is created with
# ({ "durationSeconds": ..., "frameRate": ..., "width": ..., "height": ... }).
ARG DURATION_SECONDS=600
ARG FRAME_RATE=24
ARG RESOLUTION=1280x720
ENV DURATION_SECONDS=${DURATION_SECONDS} \
    FRAME_RATE=${FRAME_RATE} \
    RESOLUTION=${RESOLUTION} \
    PRESET=medium \
    CRF=23 \
    MAX_BITRATE=auto \
    SEGMENT_SECONDS=10

# Matches what the Execution Controller's stop sends (SIGTERM, then SIGKILL after the grace period).
STOPSIGNAL SIGTERM

CMD ["python", "-u", "run.py"]
