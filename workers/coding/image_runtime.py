"""Text-to-image models of the local catalog and the stable-diffusion.cpp processes that draw with them.

An image model is a transformer GGUF plus companions (text encoder, VAE) that may live in other repositories of the
same model directory. Each order starts one `sd-server` process on one GPU, which draws all images of the order with
one load of the model; its memory is free again as soon as the process ends.
"""
import base64
import hashlib
import json
import os
import random
import re
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path

# A further family needs its files, its sampler settings and nothing else.
FAMILIES = {
    "minimax-h3-image": dict(
        label="MiniMax H3 Image",
        model=re.compile(r"^minimax[_-]h3[_-]image(?![_-]?vae).*\.gguf$", re.IGNORECASE),
        companions=(
            dict(key="encoder", flag="--llm", name="Text-Encoder qwen3vl_32b_minimax_h3-*.gguf (unsloth/MiniMax-H3-GGUF)",
                 file=re.compile(r"^qwen3vl_32b_minimax_h3-.*\.gguf$", re.IGNORECASE), source=None),
            dict(key="vae", flag="--vae", name="VAE vae/diffusion_pytorch_model.safetensors (MiniMaxAI/MiniMax-H3-Image)",
                 file=re.compile(r"^diffusion_pytorch_model\.safetensors$", re.IGNORECASE),
                 source="models--MiniMaxAI--MiniMax-H3-Image"),
        ),
        arguments=("--cfg-scale", "1.0", "--steps", "6", "--sampling-method", "euler",
                   "--sigmas", "minimax-h3-image", "--rng", "cpu"),
        steps=6,
        # The same weights change source pictures; the prompt names them in the order of the options.
        references="<Picture {0}>",
    ),
}
# Text encoders of image models are language model files but no chat models.
COMPANION_MODEL = re.compile(r"^qwen3vl_32b_minimax_h3-.*\.gguf$", re.IGNORECASE)
# Sampling buffers of the transformer and the VAE decode on top of the weights.
COMPUTE_BYTES = 8 * 1024**3
IMAGE_TIMEOUT_SECONDS = 60 * 60
# Stands beside workers/ in the repository and in the support folder of the app.
INSTALL_SCRIPT = Path(__file__).resolve().parents[2] / "windows" / "manage-image-runtime.ps1"
INSTALL_RETRY_SECONDS = 15 * 60
START_TIMEOUT_SECONDS = 5 * 60
# Should the supervisor be killed, a forgotten server gives its memory back by itself.
IDLE_RELEASE_SECONDS = 120


class ImageCancelled(RuntimeError):
    """The caller went away or stopped the order."""


def discover_image_models(root):
    """Every image transformer below the model directory, with its companions or their names when missing."""
    models = []
    files = None
    for path in sorted(root.rglob("*.gguf")):
        family = next((key for key, value in FAMILIES.items() if value["model"].match(path.name)), None)
        if family is None or not path.is_file() or path.stat().st_size < 1024 * 1024:
            continue
        if files is None:
            files = [item for pattern in ("*.gguf", "*.safetensors") for item in sorted(root.rglob(pattern))]
        definition = FAMILIES[family]
        companions, missing = {}, []
        # The Model Hub stores everything a model needs in its own repository; files of the source repositories
        # that are already on disk count as well.
        repository = path.relative_to(root).parts[0]
        near = sorted(files, key=lambda item: item.relative_to(root).parts[0] != repository)
        for companion in definition["companions"]:
            source = companion["source"]
            found = next((item for item in near if companion["file"].match(item.name) and item.is_file()
                          and (source is None
                               or item.relative_to(root).parts[0].lower() == source.lower()
                               or item.relative_to(root).parts[0] == repository and item.parent.name == "vae")), None)
            if found is None:
                missing.append(companion["name"])
            else:
                companions[companion["key"]] = found
        digest = hashlib.sha256(path.relative_to(root).as_posix().encode()).hexdigest()[:12]
        quantization = re.search(r"(?:UD-)?(?:IQ|Q|BF|F)\d+(?:_[A-Z0-9]+)*$", path.stem, re.IGNORECASE)
        models.append(dict(id=f"image/{re.sub(r'[^A-Za-z0-9_.-]', '_', path.stem)[:160]}~{digest}", path=path,
                           family=family, companions=companions, missing=missing,
                           displayName=definition["label"] + (" · " + quantization[0] if quantization else "")))
    return models


def required_bytes(model):
    """Peak device memory of one order. The text encoder stays in host memory between its turns (--offload-to-cpu),
    so the larger of encoder and transformer decides."""
    transformer = model["path"].stat().st_size + COMPUTE_BYTES
    encoder = model["companions"].get("encoder")
    return max(transformer, (encoder.stat().st_size if encoder else 0) + 2 * 1024**3)


def find_server(llama_binary, environment=os.environ):
    """The newest <NativeRuntime>/stable-diffusion.cpp/versions/<version>/sd-server: next to the llama.cpp runtime, or in
    Missum's own folder when a llama-server from elsewhere is used (windows/manage-image-runtime.ps1 installs it)."""
    explicit = environment.get("MISSUM_SD_SERVER", "").strip()
    if explicit:
        return Path(explicit) if Path(explicit).is_file() else None
    name = "sd-server.exe" if os.name == "nt" else "sd-server"
    folders = list(Path(llama_binary).parents) if llama_binary else []
    if environment.get("LOCALAPPDATA"):
        folders.append(Path(environment["LOCALAPPDATA"]) / "Missum" / "NativeRuntime")
    for parent in folders:
        versions = parent / "stable-diffusion.cpp" / "versions"
        if versions.is_dir():
            found = sorted((item for item in versions.glob("*/" + name) if item.is_file()),
                           key=lambda item: item.stat().st_mtime)
            if found:
                return found[-1]
    return None


class RuntimeInstaller:
    """Installs sd-server with INSTALL_SCRIPT: in the background as soon as an image model is there, at the latest when an
    image is ordered. The script outlives the supervisor and resumes an interrupted download."""

    def __init__(self, find, script=INSTALL_SCRIPT, run=subprocess.run):
        self.find, self.script, self.run = find, script, run
        self.lock, self.thread, self.error, self.retry_at = threading.Lock(), None, "", 0.0

    def start(self, ordered=False):
        with self.lock:
            if self.thread and self.thread.is_alive() or self.find() or not ordered and time.monotonic() < self.retry_at:
                return
            self.thread = threading.Thread(target=self._install, daemon=True)
            self.thread.start()

    def wait(self, progress, cancelled):
        """The installed program; an order waits here for the download and tells why it failed."""
        cli = self.find()
        if cli is not None:
            return cli
        self.start(ordered=True)
        while self.thread and self.thread.is_alive():
            if cancelled():
                raise ImageCancelled("image.cancelled")
            progress(dict(phase="installing"))
            self.thread.join(1)
        cli = self.find()
        if cli is None:
            raise ValueError("image.runtime_missing: " + self.error)
        return cli

    def _install(self):
        self.error = "Das Installationsskript hat kein Programm hinterlassen."
        try:
            if os.name != "nt" or not self.script.is_file():
                self.error = "Das Installationsskript fehlt."
                return
            result = self.run(["powershell.exe", "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                               "-File", str(self.script)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                              stderr=subprocess.PIPE, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0), check=False)
            if result.returncode != 0:
                self.error = decode_console(result.stderr) or f"Exitcode {result.returncode}"
        except OSError as error:
            self.error = str(error)
        finally:
            self.retry_at = time.monotonic() + INSTALL_RETRY_SECONDS


def decode_console(data):
    """The last line a Windows console program wrote, whichever code page it used."""
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError:
        text = data.decode("oem" if os.name == "nt" else "latin-1", errors="replace")
    lines = [line.strip() for line in text.splitlines() if line.strip()]
    return lines[-1] if lines else ""


def edit_prompt(definition, prompt, count):
    """An edit has to name its source pictures; a prompt that does not gets the first one as the picture to change."""
    names = [definition["references"].format(index + 1) for index in range(count)]
    if not names or any(name.lower() in prompt.lower() for name in names):
        return prompt
    return f"Edit {names[0]}" + (f", using {', '.join(names[1:])} as reference" if names[1:] else "") + ". " + prompt


class ImageServer:
    """One `sd-server` with the model on one GPU. It loads the weights with its first image and keeps them."""

    def __init__(self, binary, model, device_index, folder, popen=subprocess.Popen):
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
        self.address = f"http://127.0.0.1:{port}"
        self.log = Path(folder) / "server.log"
        definition = FAMILIES[model["family"]]
        arguments = [str(binary), "--listen-ip", "127.0.0.1", "--listen-port", str(port), "--no-media-view",
                     "--output-dir", str(Path(folder) / "output"), "--weight-residency-ttl", str(IDLE_RELEASE_SECONDS),
                     "--diffusion-model", str(model["path"])]
        for companion in definition["companions"]:
            arguments += [companion["flag"], str(model["companions"][companion["key"]])]
        with self.log.open("ab") as output:
            self.process = popen(
                arguments + list(definition["arguments"]) + ["--offload-to-cpu"], stdin=subprocess.DEVNULL, stdout=output,
                stderr=subprocess.STDOUT, cwd=str(folder),
                env=dict(os.environ, CUDA_DEVICE_ORDER="PCI_BUS_ID", CUDA_VISIBLE_DEVICES=str(device_index)),
                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)

    def alive(self):
        return self.process.poll() is None

    def call(self, path, body=None):
        request = urllib.request.Request(self.address + path, None if body is None else json.dumps(body).encode(),
                                         {"Content-Type": "application/json"})
        try:
            # The address is this computer; a configured proxy must not see it.
            with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(request, timeout=60) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            raise RuntimeError("stable-diffusion.cpp: " + error.read().decode("utf-8", errors="replace")[:500]) from error

    def close(self):
        if self.alive():
            self.process.kill()
        self.process.wait()

    def tail(self):
        lines = self.log.read_bytes()[-8192:].decode("utf-8", errors="replace").replace("\r", "\n").splitlines()
        return " | ".join([line.strip() for line in lines if line.strip()][-4:])


def draw(binary, model, device_index, orders, progress, cancelled, done, failed, log=None, server=ImageServer):
    """Draws every order with one load of the model. `done(order, number, seed, png)` receives each image at once and
    `failed(order, message)` an order that could not be drawn; the others go on. An entry of `references` is a picture
    (bytes) or the index of an earlier order, whose first image is meant."""
    definition = FAMILIES[model["family"]]
    total, image = sum(order["count"] for order in orders), 0
    first_images, running = {}, None
    with tempfile.TemporaryDirectory(prefix="missum-image-", ignore_cleanup_errors=True) as folder:
        try:
            for index, order in enumerate(orders):
                try:
                    pictures = []
                    for reference in order.get("references") or []:
                        if isinstance(reference, int) and reference not in first_images:
                            raise ValueError("image.reference_failed")
                        pictures.append(first_images[reference] if isinstance(reference, int) else reference)
                    if pictures and not definition.get("references"):
                        raise ValueError("image.references_unsupported")
                    prompt = edit_prompt(definition, order["prompt"], len(pictures)) if pictures else order["prompt"]
                    seed = random.randrange(0, 2**31) if order.get("seed") is None else order["seed"]
                    for number in range(order["count"]):
                        report = _reporter(progress, image + number + 1, total, definition["steps"])
                        report("loading", 0)
                        if running is None or not running.alive():
                            if running is not None:
                                running.close()
                            running = server(binary, model, device_index, folder)
                            _wait_until_ready(running, report, cancelled)
                        image_seed = (seed + number) % 2**31
                        data = _draw_one(running, dict(
                            prompt=prompt, width=order["width"], height=order["height"], seed=image_seed,
                            ref_images=[base64.b64encode(item).decode("ascii") for item in pictures]), report, cancelled)
                        first_images.setdefault(index, data)
                        done(index, number, image_seed, data)
                except ImageCancelled:
                    raise
                except (ValueError, RuntimeError, OSError) as error:
                    failed(index, str(error))
                image += order["count"]
        finally:
            if running is not None:
                running.close()
                if log is not None:
                    log(running.tail())


def _reporter(progress, image, count, steps):
    last = [None, 0.0]

    def report(phase, step):
        # A repeated line also shows a caller that went away.
        if (phase, step) != last[0] or time.monotonic() - last[1] > 5:
            last[:] = (phase, step), time.monotonic()
            progress(dict(phase=phase, image=image, count=count, step=step, steps=steps))
    return report


def _wait_until_ready(server, report, cancelled):
    deadline = time.monotonic() + START_TIMEOUT_SECONDS
    while True:
        if cancelled():
            raise ImageCancelled("image.cancelled")
        if not server.alive():
            raise RuntimeError("stable-diffusion.cpp failed: " + server.tail())
        try:
            server.call("/sdcpp/v1/capabilities")
            return
        except OSError:
            if time.monotonic() > deadline:
                raise TimeoutError("image.timeout") from None
        report("loading", 0)
        time.sleep(0.2)


def _draw_one(server, body, report, cancelled):
    job = server.call("/sdcpp/v1/img_gen", body)["id"]
    deadline, step = time.monotonic() + IMAGE_TIMEOUT_SECONDS, 0
    while True:
        if cancelled():
            raise ImageCancelled("image.cancelled")
        try:
            state = server.call("/sdcpp/v1/jobs/" + job)
        except OSError:
            if not server.alive():
                raise RuntimeError("stable-diffusion.cpp failed: " + server.tail()) from None
            state = {}
        if state.get("status") == "completed":
            return base64.b64decode(state["result"]["images"][0]["b64_json"])
        if state.get("status") in ("failed", "cancelled"):
            raise RuntimeError("stable-diffusion.cpp failed: " + str((state.get("error") or {}).get("message") or server.tail()))
        if time.monotonic() > deadline:
            # The next image must not wait behind this one.
            server.close()
            raise TimeoutError("image.timeout")
        current = state.get("progress") or {}
        if current.get("stage") == "sampling" and current.get("unit") == "steps":
            step = current.get("completed") or step
        report("drawing" if step else "loading", step)
        time.sleep(0.2)
