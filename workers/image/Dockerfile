# Images are drawn on the processor only, so neither stage carries CUDA and the container needs no graphics card.
FROM python@sha256:593bd06efe90efa80dc4eee3948be7c0fde4134606dd40d8dd8dbcade98e669c AS builder

ARG STABLE_DIFFUSION_CPP_COMMIT=de298c225bed97c3f9026b73cd7b71e7879bd41b
ENV DEBIAN_FRONTEND=noninteractive

RUN set -eux; \
    for attempt in 1 2 3; do \
        rm -rf /var/lib/apt/lists/*; \
        apt-get clean; \
        if apt-get -o Acquire::Retries=5 -o Acquire::http::No-Cache=true -o Acquire::https::No-Cache=true update \
            && apt-get -o Acquire::Retries=5 -o Acquire::http::No-Cache=true -o Acquire::https::No-Cache=true install --yes --no-install-recommends build-essential cmake git ninja-build; then \
            break; \
        fi; \
        if [ "$attempt" -eq 3 ]; then exit 1; fi; \
        sleep "$((attempt * 5))"; \
    done; \
    rm -rf /var/lib/apt/lists/*; \
    apt-get clean

RUN git clone https://github.com/leejet/stable-diffusion.cpp.git /src \
    && cd /src \
    && git checkout "${STABLE_DIFFUSION_CPP_COMMIT}" \
    && git submodule update --init --recursive --depth 1 \
    && cmake -S /src -B /src/build -G Ninja \
        -DCMAKE_BUILD_TYPE=Release \
        -DSD_SERVER_BUILD_FRONTEND=OFF \
        -DSD_CUDA=OFF \
        -DSD_WEBP=OFF \
        -DSD_WEBM=OFF \
    && cmake --build /src/build --config Release --target sd-server --parallel 8

FROM python@sha256:593bd06efe90efa80dc4eee3948be7c0fde4134606dd40d8dd8dbcade98e669c

ENV DEBIAN_FRONTEND=noninteractive \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1

RUN set -eux; \
    for attempt in 1 2 3; do \
        rm -rf /var/lib/apt/lists/*; \
        apt-get clean; \
        if apt-get -o Acquire::Retries=5 -o Acquire::http::No-Cache=true -o Acquire::https::No-Cache=true update \
            && apt-get -o Acquire::Retries=5 -o Acquire::http::No-Cache=true -o Acquire::https::No-Cache=true install --yes --no-install-recommends libgomp1; then \
            break; \
        fi; \
        if [ "$attempt" -eq 3 ]; then exit 1; fi; \
        sleep "$((attempt * 5))"; \
    done; \
    rm -rf /var/lib/apt/lists/*; \
    apt-get clean

COPY image/requirements.txt /tmp/requirements.txt
RUN pip install --no-cache-dir -r /tmp/requirements.txt \
    && rm /tmp/requirements.txt

COPY --from=builder /src/build/bin /opt/stable-diffusion

RUN groupadd --gid 10001 missum \
    && useradd --uid 10001 --gid 10001 --create-home --shell /usr/sbin/nologin missum \
    && mkdir -p /app /data/artifacts/worker \
    && chown -R 10001:10001 /app /data

COPY common /app/common
COPY image/app.py /app/app.py

USER 10001:10001
WORKDIR /app
EXPOSE 8080
ENTRYPOINT ["python", "-m", "uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8080", "--no-access-log", "--log-level", "warning"]
