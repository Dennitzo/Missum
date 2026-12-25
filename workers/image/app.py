from __future__ import annotations

import base64
import binascii
import http.client
import json
import os
import re
import secrets
import subprocess
import threading
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path

from fastapi import FastAPI, HTTPException
from PIL import Image
from pydantic import BaseModel, ConfigDict, Field, model_validator



DATA_ROOT = Path("/data")
OUTPUT_ROOT = DATA_ROOT / "artifacts" / "worker"
SD_SERVER = Path("/opt/stable-diffusion/sd-server")
MODEL = Path(os.environ.get("MISSUM_AI_Z_IMAGE_MODEL", "/models/z-image/z_image_turbo-Q4_K.gguf"))
VAE = Path(os.environ.get("MISSUM_AI_Z_IMAGE_VAE", "/models/z-image/ae.safetensors"))
ENCODER = Path(os.environ.get("MISSUM_AI_Z_IMAGE_ENCODER", "/models/z-image/Qwen3-4B-Instruct-2507-Q4_K_M.gguf"))
MODEL_TTL_SECONDS = max(60, int(os.environ.get("MISSUM_AI_MODEL_TTL_SECONDS", "600")))
SERVER_LOAD_TIMEOUT_SECONDS = max(60, int(os.environ.get("MISSUM_AI_IMAGE_LOAD_TIMEOUT_SECONDS", "1200")))
SD_SERVER_PORT = int(os.environ.get("MISSUM_AI_SD_SERVER_PORT", "8090"))
SD_SERVER_URL = f"http://127.0.0.1:{SD_SERVER_PORT}"
PROCESS_GATE = threading.Lock()
STEPS = 8
IMAGE_TIMEOUT_SECONDS = 30 * 60
# The program prints its sampling bar as "| 3/8 - 27.10s/it"; loading and decoding print bars of other lengths.
STEP_PATTERN = re.compile(r"\|\s*(\d+)/(\d+)\s*-")


class StrictModel(BaseModel):
    model_config = ConfigDict(extra="forbid")


class GenerateRequest(StrictModel):
    prompt: str = Field(min_length=1, max_length=10000)
    width: int = Field(default=1024, ge=256, le=1536)
    height: int = Field(default=1024, ge=256, le=1536)
    seed: int | None = Field(default=None, ge=0, le=2147483647)
    count: int = Field(default=1, ge=1, le=4)

    @model_validator(mode="after")
    def validate_dimensions(self):
        if self.width % 64 or self.height % 64:
            raise ValueError("width and height must be multiples of 64")
        return self


class Job:
    """The drawing that runs right now: how far it is and whether it was stopped."""

    def __init__(self) -> None:
        self._gate = threading.Lock()
        self._active = False
        self._cancelled = False
        self._phase = "loading"
        self._image = 0
        self._count = 0
        self._step = 0

    def begin(self, count: int) -> None:
        with self._gate:
            self._active, self._cancelled = True, False
            self._phase, self._image, self._count, self._step = "loading", 1, count, 0

    def image(self, index: int) -> None:
        with self._gate:
            self._phase, self._image, self._step = "drawing", index, 0

    def end(self) -> None:
        with self._gate:
            self._active = False

    def cancel(self) -> bool:
        with self._gate:
            if not self._active:
                return False
            self._cancelled = True
            return True

    @property
    def cancelled(self) -> bool:
        with self._gate:
            return self._cancelled

    def observe(self, line: str) -> None:
        match = STEP_PATTERN.search(line)
        if match is None or int(match[2]) != STEPS:
            return
        with self._gate:
            if self._active and self._phase == "drawing":
                self._step = max(self._step, min(STEPS, int(match[1])))

    def progress(self) -> dict | None:
        with self._gate:
            if not self._active:
                return None
            return {
                "phase": self._phase, "image": self._image, "count": self._count,
                "step": self._step, "steps": STEPS,
            }


class SdServerRegistry:
    def __init__(self) -> None:
        self._gate = threading.RLock()
        self._process: subprocess.Popen | None = None
        self._last_used: float | None = None

    def status(self) -> dict:
        with self._gate:
            loaded = self._is_loaded_unlocked()
            return {
                "status": "ready" if _all_files_available() else "model-missing",
                "runtimeAvailable": SD_SERVER.is_file(),
                "modelAvailable": MODEL.is_file(),
                "vaeAvailable": VAE.is_file(),
                "encoderAvailable": ENCODER.is_file(),
                "modelLoaded": loaded,
                "busy": PROCESS_GATE.locked(),
                "progress": job.progress(),
                "model": "Z-Image-Turbo Q4_K",
                "lastUsedUnix": self._last_used,
                "idleTtlSeconds": MODEL_TTL_SECONDS,
            }

    def load(self) -> None:
        if not _all_files_available():
            raise HTTPException(503, detail={"errorCode": "image.model_missing"})
        with self._gate:
            if self._is_loaded_unlocked():
                self._last_used = time.time()
                return

            # Images are always drawn on the processor: the graphics cards belong to the language models.
            self._process = subprocess.Popen(
                [
                    str(SD_SERVER),
                    "--listen-ip", "127.0.0.1",
                    "--listen-port", str(SD_SERVER_PORT),
                    "--diffusion-model", str(MODEL),
                    "--vae", str(VAE),
                    "--llm", str(ENCODER),
                    "--cfg-scale", "1.0",
                    "--diffusion-fa",
                    "--backend", "cpu",
                ],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
            )
            process = self._process
        threading.Thread(target=_read_output, args=(process.stdout,), name="missum-ai-image-output", daemon=True).start()

        deadline = time.monotonic() + SERVER_LOAD_TIMEOUT_SECONDS
        while time.monotonic() < deadline:
            if process.poll() is not None:
                self.release()
                raise HTTPException(502, detail={"errorCode": "image.runtime_start_failed"})
            try:
                _request_json("/v1/models", timeout=2)
                with self._gate:
                    self._last_used = time.time()
                return
            except (urllib.error.URLError, TimeoutError, json.JSONDecodeError):
                time.sleep(1)

        self.release()
        raise HTTPException(504, detail={"errorCode": "image.runtime_start_timeout"})

    def touch(self) -> None:
        with self._gate:
            if self._is_loaded_unlocked():
                self._last_used = time.time()

    def release(self, immediately: bool = False) -> None:
        with self._gate:
            process = self._process
            self._process = None
            self._last_used = None
        if process is None or process.poll() is not None:
            return
        if immediately:
            process.kill()
        else:
            process.terminate()
        try:
            process.wait(timeout=20)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=10)

    def release_if_idle(self) -> bool:
        with self._gate:
            if (
                not self._is_loaded_unlocked()
                or self._last_used is None
                or time.time() - self._last_used < MODEL_TTL_SECONDS
                or PROCESS_GATE.locked()
            ):
                return False
        self.release()
        return True

    def _is_loaded_unlocked(self) -> bool:
        if self._process is not None and self._process.poll() is None:
            return True
        self._process = None
        self._last_used = None
        return False


job = Job()
runtime = SdServerRegistry()
app = FastAPI(title="Missum AI Image Worker", docs_url=None, redoc_url=None, openapi_url=None)


@app.on_event("startup")
def start_background_services() -> None:
    threading.Thread(target=_reap_idle_model, name="missum-ai-image-idle-reaper", daemon=True).start()
    if os.environ.get("MISSUM_AI_PRELOAD_IMAGE", "0").strip().lower() in ("1", "true", "yes", "on"):
        threading.Thread(target=_try_preload, name="missum-ai-image-preload", daemon=True).start()


@app.on_event("shutdown")
def stop_runtime() -> None:
    runtime.release()


@app.get("/health")
def health() -> dict:
    return {"status": "live", "worker": "image"}


@app.get("/status")
def status() -> dict:
    return runtime.status()


@app.post("/load")
def load() -> dict:
    runtime.load()
    return runtime.status()


@app.post("/release")
def release() -> dict:
    runtime.release()
    return runtime.status()


@app.post("/cancel")
def cancel() -> dict:
    """Ends the running drawing at once; /generate then answers with the images that were already finished."""
    if job.cancel():
        runtime.release(immediately=True)
    return runtime.status()


@app.post("/generate")
def generate(request: GenerateRequest) -> dict:
    if not PROCESS_GATE.acquire(blocking=False):
        raise HTTPException(409, detail={"errorCode": "image.worker_busy"})
    started = time.monotonic()
    created_paths: list[Path] = []
    results: list[dict] = []
    job.begin(request.count)
    try:
        runtime.load()
        OUTPUT_ROOT.mkdir(parents=True, exist_ok=True)
        base_seed = request.seed if request.seed is not None else secrets.randbelow(2147483647)
        for index in range(request.count):
            if job.cancelled:
                break
            seed = base_seed + index
            job.image(index + 1)
            response = _request_json(
                "/sdapi/v1/txt2img",
                {
                    "prompt": request.prompt,
                    "negative_prompt": "",
                    "width": request.width,
                    "height": request.height,
                    "steps": STEPS,
                    "cfg_scale": 1.0,
                    "seed": seed,
                    "batch_size": 1,
                    "sampler_name": "euler",
                    "scheduler": "simple",
                },
                timeout=IMAGE_TIMEOUT_SECONDS,
            )
            encoded_images = response.get("images")
            if not isinstance(encoded_images, list) or not encoded_images:
                raise HTTPException(502, detail={"errorCode": "image.empty_output"})
            try:
                image_bytes = base64.b64decode(str(encoded_images[0]), validate=True)
            except (ValueError, binascii.Error) as exception:
                raise HTTPException(502, detail={"errorCode": "image.invalid_output"}) from exception

            file_name = f"image-{uuid.uuid4().hex}.png"
            destination = OUTPUT_ROOT / file_name
            destination.write_bytes(image_bytes)
            created_paths.append(destination)
            try:
                with Image.open(destination) as image:
                    image.verify()
                    actual_width, actual_height = image.size
            except (OSError, ValueError) as exception:
                raise HTTPException(502, detail={"errorCode": "image.invalid_output"}) from exception
            results.append(
                {
                    "relativePath": str(destination.relative_to(DATA_ROOT)).replace("\\", "/"),
                    "fileName": file_name,
                    "mediaType": "image/png",
                    "metadata": {
                        "model": "Z-Image-Turbo Q4_K",
                        "prompt": request.prompt,
                        "seed": str(seed),
                        "width": str(actual_width),
                        "height": str(actual_height),
                        "steps": str(STEPS),
                        "cfgScale": "1.0",
                    },
                }
            )
        runtime.touch()
        return _result(results, started)
    except HTTPException:
        if job.cancelled:
            return _result(results, started)
        _discard(created_paths)
        raise
    except (OSError, http.client.HTTPException, json.JSONDecodeError) as exception:
        if job.cancelled:
            return _result(results, started)
        _discard(created_paths)
        # A drawing nobody waits for any more must not keep the processor busy.
        runtime.release(immediately=True)
        timed_out = isinstance(exception, TimeoutError) or isinstance(getattr(exception, "reason", None), TimeoutError)
        raise HTTPException(502, detail={"errorCode": "image.timeout" if timed_out else "image.generation_failed"}) from exception
    finally:
        job.end()
        PROCESS_GATE.release()


def _result(results: list[dict], started: float) -> dict:
    return {
        "provider": "stable-diffusion.cpp server",
        "model": "Z-Image-Turbo Q4_K",
        "durationMilliseconds": round((time.monotonic() - started) * 1000),
        "stopped": job.cancelled,
        "artifacts": results,
    }


def _discard(paths: list[Path]) -> None:
    for path in paths:
        path.unlink(missing_ok=True)


def _read_output(stream) -> None:
    """Reads the program's output to its end: it carries the step counter and must never block the program."""
    pending = ""
    with stream:
        while chunk := stream.read1(4096):
            *lines, pending = re.split(r"[\r\n]", pending + chunk.decode("utf-8", "replace"))
            for line in lines:
                job.observe(line)
            # The bar is redrawn in place, so its newest state usually has no line end yet.
            job.observe(pending)
            pending = pending[-4096:]


def _request_json(path: str, body: dict | None = None, timeout: int = 30) -> dict:
    data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
    request = urllib.request.Request(
        f"{SD_SERVER_URL}{path}",
        data=data,
        method="GET" if body is None else "POST",
        headers={"Content-Type": "application/json"} if body is not None else {},
    )
    with urllib.request.urlopen(request, timeout=timeout) as response:
        payload = json.loads(response.read().decode("utf-8"))
    if not isinstance(payload, dict):
        raise json.JSONDecodeError("Expected an object", "", 0)
    return payload


def _try_preload() -> None:
    try:
        runtime.load()
    except Exception:
        pass


def _reap_idle_model() -> None:
    interval = min(30, max(5, MODEL_TTL_SECONDS // 4))
    while True:
        time.sleep(interval)
        runtime.release_if_idle()


def _all_files_available() -> bool:
    return all(path.is_file() for path in (SD_SERVER, MODEL, VAE, ENCODER))
