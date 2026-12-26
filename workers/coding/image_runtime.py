"""Text-to-image and text-to-video models of the local catalog and the stable-diffusion.cpp processes that draw with them.

Such a model is a transformer GGUF plus companions (text encoder, VAE, …) that may live in other repositories of the
same model directory. Each order starts one `sd-server` process on one GPU, which draws all images or videos of the
order with one load of the model: its weights stay on the GPU from the first to the last of them. The memory is free
again as soon as the process ends.
"""
import base64
import hashlib
import json
import os
import random
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path

# A further family needs its files, its sampler settings and nothing else.
FAMILIES = {
    "minimax-h3-image": dict(
        kind="image",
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
        passes=(6,),
        compute_bytes=8 * 1024**3,
        # What the program itself calls the family.
        component="minimax_h3_image",
        # The same weights change source pictures; the prompt names them in the order of the options.
        references="<Picture {0}>",
    ),
    "ltx-2.5": dict(
        kind="video",
        label="LTX-2.5",
        model=re.compile(r"^ltx[-_]2\.5[-_]22b[-_].*\.gguf$", re.IGNORECASE),
        companions=(
            dict(key="encoder", flag="--llm", name="Text-Encoder gemma4-12b-with-proj-ltx-2.5-*.safetensors (unsloth/LTX-2.5-GGUF)",
                 file=re.compile(r"^gemma4-12b-with-proj-ltx-2\.5.*\.safetensors$", re.IGNORECASE), source=None),
            dict(key="vae", flag="--vae", name="Video-VAE ltx-2.5-video-vae-conv-*.safetensors (unsloth/LTX-2.5-GGUF)",
                 file=re.compile(r"^ltx-2\.5-video-vae-conv-.*\.safetensors$", re.IGNORECASE), source=None),
            dict(key="audio_vae", flag="--audio-vae", name="Audio-VAE ltx-2.5-audio-vae-*.safetensors (unsloth/LTX-2.5-GGUF)",
                 file=re.compile(r"^ltx-2\.5-audio-vae-.*\.safetensors$", re.IGNORECASE), source=None),
            # The program looks a named upscaler up in this folder.
            dict(key="upscaler", flag="--hires-upscalers-dir", folder=True,
                 name="Upscaler ltx-2.5-latent-spatial-upscaler-x2-*.safetensors (unsloth/LTX-2.5-GGUF)",
                 file=re.compile(r"^ltx-2\.5-latent-spatial-upscaler-x2-.*\.safetensors$", re.IGNORECASE), source=None),
        ),
        # The usual attention sums in half precision, which overflows with many frames at a high resolution: the video comes
        # out white and its sound as noise. This one sums in whole numbers and runs on every card from the Turing series on.
        arguments=("--attn-type", "diffusion=int8"),
        # The full model draws the final size in one pass, the distilled one half of it and refines the enlarged latent.
        passes=(30,),
        distilled_passes=(8, 3),
        compute_bytes=12 * 1024**3,
        component="ltxav",
        # Part of the text encoder is in the file of the transformer.
        projection=True,
    ),
}
# Sigmas of the distilled LTX-2.5 pipeline of its makers: eight steps at half size, three at the final size.
LTX_DRAFT_SIGMAS = [1.0, 0.99375, 0.9875, 0.98125, 0.975, 0.909375, 0.725, 0.421875, 0.0]
LTX_REFINE_SIGMAS = [0.909375, 0.725, 0.421875, 0.0]
LTX_NEGATIVE_PROMPT = "worst quality, low quality, blurry, distorted, artifacts, inconsistent motion, jittery"
# Unpacking the pictures of a video at the end takes this much device memory per pixel of each frame. A long or large one
# does not fit in one piece: Windows then lends main memory, and the program fails after all of the drawing.
LTX_DECODE_BYTES_PER_PIXEL = 170
LTX_DECODE_MEMORY_SHARE = 0.9
# What the program needs besides weights and buffers: its CUDA context and the gigabyte it leaves free on Windows.
RESERVED_BYTES = 3 * 1024**3 // 2
# Text encoders of image models are language model files but no chat models.
COMPANION_MODEL = re.compile(r"^qwen3vl_32b_minimax_h3-.*\.gguf$", re.IGNORECASE)
# So long without any progress means that a drawing is stuck.
STALL_TIMEOUT_SECONDS = 60 * 60
# Stands beside workers/ in the repository and in the support folder of the app.
INSTALL_SCRIPT = Path(__file__).resolve().parents[2] / "windows" / "manage-image-runtime.ps1"
INSTALL_RETRY_SECONDS = 15 * 60
START_TIMEOUT_SECONDS = 5 * 60
# Should the supervisor be killed, a forgotten server gives its memory back by itself.
IDLE_RELEASE_SECONDS = 120


class ImageCancelled(RuntimeError):
    """The caller went away or stopped the order."""


def discover_image_models(root):
    """Every image and video transformer below the model directory, with its companions or their names when missing."""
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
        distilled = "distilled_passes" in definition and "distilled" in path.stem.lower()
        label = definition["label"] + (" distilled" if distilled else " dev" if "distilled_passes" in definition else "")
        models.append(dict(id=f"{definition['kind']}/{re.sub(r'[^A-Za-z0-9_.-]', '_', path.stem)[:160]}~{digest}", path=path,
                           kind=definition["kind"], family=family, companions=companions, missing=missing, distilled=distilled,
                           passes=definition["distilled_passes" if distilled else "passes"],
                           displayName=label + (" · " + quantization[0] if quantization else "")))
    return models


def required_bytes(model):
    """Device memory an order needs at least: the weights and the buffers of sampling and decoding. A text encoder that
    does not fit beside the transformer goes to main memory after its turn, so the larger of the two decides."""
    transformer = model["path"].stat().st_size + FAMILIES[model["family"]]["compute_bytes"]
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
    """Installs sd-server with INSTALL_SCRIPT: in the background as soon as an image or video model is there, at the latest
    when something is ordered. The script outlives the supervisor and resumes an interrupted download."""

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


def _image_body(definition, model, order, pictures, seed, memory):
    if pictures and not definition.get("references"):
        raise ValueError("image.references_unsupported")
    return dict(prompt=edit_prompt(definition, order["prompt"], len(pictures)) if pictures else order["prompt"],
                width=order["width"], height=order["height"], seed=seed, ref_images=[_base64(item) for item in pictures])


def _weights(model, without=None):
    """Bytes of all weights; on the device they take as much as in their files."""
    return model["path"].stat().st_size + sum(file.stat().st_size for key, file in model["companions"].items() if key != without)


def _video_body(definition, model, order, pictures, seed, memory):
    """`pictures` are the first and the last frame, each may be None."""
    start, end = pictures or (None, None)
    body = dict(prompt=order["prompt"], width=order["width"], height=order["height"], seed=seed, video_frames=order["frames"],
                fps=order["fps"], strength=1.0, init_image=start and _base64(start), end_image=end and _base64(end),
                # MJPEG with PCM sound: every frame is a picture of its own; the media worker makes the final file.
                output_format="avi", output_compression=95,
                # The transformer stays on the device for the next video while this one is unpacked beside it.
                **_unpack_in_parts(order, memory - _weights(model, without="encoder") - RESERVED_BYTES))
    if not model["distilled"]:
        return dict(body, negative_prompt=LTX_NEGATIVE_PROMPT, sample_params=dict(
            sample_method="euler", sample_steps=model["passes"][0], guidance=dict(txt_cfg=3.0)))
    return dict(body, width=order["width"] // 2, height=order["height"] // 2, negative_prompt="", sample_params=dict(
        sample_method="euler_a", eta=1.0, sample_steps=model["passes"][0], custom_sigmas=LTX_DRAFT_SIGMAS,
        guidance=dict(txt_cfg=1.0)), hires=dict(
            enabled=True, upscaler=model["companions"]["upscaler"].stem, scale=2.0, custom_sigmas=LTX_REFINE_SIGMAS))


def _unpack_in_parts(order, memory):
    """The options for a video that is too long or too large to be unpacked at once in `memory`. Each part takes over the
    state of the one before it and looks 16 frames ahead, so the parts join without a visible seam."""
    latents, latent_bytes = (order["frames"] - 1) // 8 + 1, LTX_DECODE_BYTES_PER_PIXEL * order["width"] * order["height"] * 8
    fitting = int(memory * LTX_DECODE_MEMORY_SHARE / latent_bytes)
    if latents <= fitting:
        return {}
    return dict(vae_tiling_params=dict(enabled=False, temporal_tiling=True, extra_tiling_args=
                                       f"temporal_tile_frames={max(fitting, 4)},temporal_tile_overlap=2"))


def _prompts_ahead(definition, model, orders, memory):
    """The prompts (with their size) to encode before the first drawing, or nothing when that gains nothing. If the text
    encoder does not fit beside the transformer, the two would take each other's place with every image or video. With all
    prompts encoded in one go the transformer comes once and stays. A prompt with source pictures needs these first."""
    if _weights(model) + definition["compute_bytes"] <= memory:
        return []
    prompts = []
    for order in orders:
        if model["kind"] == "image" and order.get("references"):
            continue
        body = JOBS[model["kind"]]["body"](definition, model, order, [], 0, memory)
        prompts += [(text, body["width"], body["height"]) for text in (body["prompt"], body.get("negative_prompt")) if text]
    prompts = list(dict.fromkeys(prompts))
    return prompts if len(prompts) > 1 else []


def _encode_ahead(server, definition, model, prompts, report, cancelled):
    """Has the program encode `prompts` exactly as its drawing jobs do, so that these find them in its cache. Nothing
    depends on it: a prompt that is not there is encoded with its image."""
    names = [f"prompt{index}" for index in range(len(prompts))]
    # The program takes files only when they are written in the script itself.
    encoder, transformer = (json.dumps(path.as_posix(), ensure_ascii=False) for path in (model["companions"]["encoder"], model["path"]))
    options = f'family = "{definition["component"]}"' + (f", projection_path = {transformer}" if definition.get("projection") else "")
    source = "\n".join([
        "# version: 0.0.0", f"fn main({', '.join(names)}) {{",
        f"    text = load_text_encoder({encoder}, {options})",
        *(f"    encode_prompt(text, {name}, width = {width}, height = {height}, clip_skip = -1)"
          for name, (_, width, height) in zip(names, prompts)),
        "    return {}", "}", ""])
    inputs = {name: dict(type="string", value=text) for name, (text, _, _) in zip(names, prompts)}
    try:
        _finish_job(server, model, server.call("/sdcpp/v1/dgl/jobs", dict(source=source, inputs=inputs))["id"], report, cancelled)
    except ImageCancelled:
        raise
    except (KeyError, OSError, RuntimeError) as error:
        print(f"Prompts could not be encoded ahead: {error}", file=sys.stderr, flush=True)


def _base64(data):
    return base64.b64encode(data).decode("ascii")


def last_frame(avi):
    """The JPEG of the last picture in an MJPEG AVI, with which a following video can start."""
    movie = re.search(rb"LIST.{4}movi", avi[:1024 * 1024], re.DOTALL)
    position, frame = movie.end() if movie else len(avi), None
    while position + 8 <= len(avi):
        kind, size = avi[position + 2:position + 4], int.from_bytes(avi[position + 4:position + 8], "little")
        if kind not in (b"dc", b"db", b"wb"):
            break
        if kind != b"wb" and size:
            frame = avi[position + 8:position + 8 + size]
        position += 8 + size + size % 2
    if frame is None:
        raise ValueError("video.no_frame")
    return frame


# What a job is called, how its body is built, where its result stands and which picture of it later orders may use.
JOBS = {
    "image": dict(path="/sdcpp/v1/img_gen", body=_image_body, result=lambda result: result["images"][0], picture=lambda data: data),
    "video": dict(path="/sdcpp/v1/vid_gen", body=_video_body, result=lambda result: result, picture=last_frame),
}


class ImageServer:
    """One `sd-server` with the model on one GPU. It loads the weights with its first order and keeps them there; only
    what does not fit beside the others moves to main memory. It also keeps `prompts` encoded prompts."""

    def __init__(self, binary, model, device_index, folder, prompts=1, popen=subprocess.Popen):
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
        self.address = f"http://127.0.0.1:{port}"
        self.log = Path(folder) / "server.log"
        definition = FAMILIES[model["family"]]
        # Without the option every file carries the whole order, with the prompt and the folders of this computer.
        arguments = [str(binary), "--listen-ip", "127.0.0.1", "--listen-port", str(port), "--no-media-view", "--disable-image-metadata",
                     "--output-dir", str(Path(folder) / "output"), "--weight-residency-ttl", str(IDLE_RELEASE_SECONDS),
                     "--conditioning-cache-size", str(max(4, prompts)), "--diffusion-model", str(model["path"])]
        for companion in definition["companions"]:
            file = model["companions"][companion["key"]]
            arguments += [companion["flag"], str(file.parent if companion.get("folder") else file)]
        with self.log.open("ab") as output:
            self.process = popen(
                arguments + list(definition["arguments"]), stdin=subprocess.DEVNULL, stdout=output,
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


def draw(binary, model, device_index, orders, progress, cancelled, done, failed, log=None, server=ImageServer,
         memory=48 * 1024**3):
    """Draws every order with one load of the model. `done(order, number, seed, data)` receives each image (PNG) or video
    (AVI) at once and `failed(order, message)` an order that could not be drawn; the others go on. An entry of
    `references` is a picture (bytes) or the index of an earlier order, whose first image or last video frame is meant.
    `memory` is what is free on the device."""
    definition, kind = FAMILIES[model["family"]], model["kind"]
    job = JOBS[kind]
    total, image = sum(order["count"] for order in orders), 0
    pictures_of, running, ahead = {}, None, _prompts_ahead(definition, model, orders, memory)
    # A negative prompt counts as well.
    prompts = 2 * len(orders)
    with tempfile.TemporaryDirectory(prefix="missum-image-", ignore_cleanup_errors=True) as folder:
        try:
            for index, order in enumerate(orders):
                try:
                    pictures = []
                    for reference in order.get("references") or []:
                        if isinstance(reference, int) and reference not in pictures_of:
                            raise ValueError(kind + ".reference_failed")
                        pictures.append(pictures_of[reference] if isinstance(reference, int) else reference)
                    seed = random.randrange(0, 2**31) if order.get("seed") is None else order["seed"]
                    for number in range(order["count"]):
                        image_seed = (seed + number) % 2**31
                        body = job["body"](definition, model, order, pictures, image_seed, memory)
                        report = _reporter(progress, image + number + 1, total, sum(model["passes"]))
                        report("loading", 0)
                        while running is None or not running.alive():
                            if running is not None:
                                running.close()
                            running = server(binary, model, device_index, folder, prompts)
                            _wait_until_ready(running, report, cancelled)
                            if ahead:
                                # Once only: a server that ends over it is replaced by one that goes without.
                                first, ahead = ahead, []
                                _encode_ahead(running, definition, model, first, report, cancelled)
                        data = _draw_one(running, model, body, report, cancelled)
                        if index not in pictures_of and any(index in (later.get("references") or []) for later in orders):
                            pictures_of[index] = job["picture"](data)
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


def _draw_one(server, model, body, report, cancelled):
    job = JOBS[model["kind"]]
    result = _finish_job(server, model, server.call(job["path"], body)["id"], report, cancelled)
    return base64.b64decode(job["result"](result)["b64_json"])


def _finish_job(server, model, job_id, report, cancelled):
    """Waits for a job of the server, reports how far it is and returns its result."""
    deadline, step, seen, phase = time.monotonic() + STALL_TIMEOUT_SECONDS, 0, None, "loading"
    while True:
        if cancelled():
            raise ImageCancelled("image.cancelled")
        try:
            state = server.call("/sdcpp/v1/jobs/" + job_id)
        except OSError:
            if not server.alive():
                raise RuntimeError("stable-diffusion.cpp failed: " + server.tail()) from None
            state = {}
        if state.get("status") == "completed":
            return state.get("result")
        if state.get("status") in ("failed", "cancelled"):
            raise RuntimeError("stable-diffusion.cpp failed: " + str((state.get("error") or {}).get("message") or server.tail()))
        current = state.get("progress") or {}
        place = tuple(current.get(key) for key in ("stage", "detail", "pass", "completed"))
        if place != seen:
            seen, deadline = place, time.monotonic() + STALL_TIMEOUT_SECONDS
        elif time.monotonic() > deadline:
            # The next order must not wait behind this one.
            server.close()
            raise TimeoutError(model["kind"] + ".timeout")
        if current.get("stage") == "sampling" and current.get("unit") == "steps":
            step = sum(model["passes"][:max(1, current.get("pass") or 1) - 1]) + (current.get("completed") or 0) or step
            phase = "drawing" if step else "loading"
        elif current.get("stage") in ("vae_decode", "audio_decode", "encoding"):
            phase = "finishing"
        report(phase, step)
        time.sleep(0.2)
