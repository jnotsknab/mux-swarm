FROM debian:trixie-slim
RUN apt-get update && apt-get install -y --no-install-recommends python3 python3-tk python3-pil xvfb xdotool fonts-dejavu-core && rm -rf /var/lib/apt/lists/*
COPY agent.py sketch.py /
ENV HOME=/tmp
USER nobody
CMD ["python3", "-u", "/agent.py"]
