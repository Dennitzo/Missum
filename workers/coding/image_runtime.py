"""Text-to-image models of the local catalog and the stable-diffusion.cpp processes that draw with them.

An image model is a transformer GGUF plus companions (text encoder, VAE) that may live in other repositories of the
same model directory. Each order starts one `sd-cli` process on one GPU; the model is loaded with that process and
its memory is free again as soon as the process ends.
"""
import base64
import hashlib
import json
import os
import random
import re
import subprocess
import tempfile
import threading
import time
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
        references=dict(flag="-r", name="<Picture {0}>"),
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
PNG_SIGNATURE = b"\x89PNG"
# The program prints its sampling bar as "| 3/6 - 1.24s/it"; loading and decoding print bars of other lengths.
STEP_PATTERN = re.compile(r"\|\s*(\d+)/(\d+)\s*-")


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


def find_cli(llama_binary, environment=os.environ):
    """The newest <NativeRuntime>/stable-diffusion.cpp/versions/<version>/sd-cli: next to the llama.cpp runtime, or in
    Missum's own folder when a llama-server from elsewhere is used (windows/manage-image-runtime.ps1 installs it)."""
    explicit = environment.get("MISSUM_SD_CLI", "").strip()
    if explicit:
        return Path(explicit) if Path(explicit).is_file() else None
    name = "sd-cli.exe" if os.name == "nt" else "sd-cli"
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
    """Installs sd-cli with INSTALL_SCRIPT: in the background as soon as an image model is there, at the latest when an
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
    names = [definition["references"]["name"].format(index + 1) for index in range(count)]
    if not names or any(name.lower() in prompt.lower() for name in names):
        return prompt
    return f"Edit {names[0]}" + (f", using {', '.join(names[1:])} as reference" if names[1:] else "") + ". " + prompt


def command(cli, model, prompt_file, width, height, seed, output, references=()):
    definition = FAMILIES[model["family"]]
    arguments = [str(cli), "--diffusion-model", str(model["path"])]
    for companion in definition["companions"]:
        arguments += [companion["flag"], str(model["companions"][companion["key"]])]
    return arguments + list(definition["arguments"]) + [
        "--prompt-file", str(prompt_file), "-W", str(width), "-H", str(height), "--seed", str(seed), "-o", str(output), "--offload-to-cpu",
        *(part for path in references for part in (definition["references"]["flag"], str(path)))]


def draw(cli, model, device_index, prompt, width, height, seed, count, progress, cancelled, log=None, popen=None, references=()):
    """Draws `count` images one after another, from `references` (picture bytes) when there are any.
    Returns [(seed, png bytes)]; raises ImageCancelled with what is done."""
    definition = FAMILIES[model["family"]]
    steps = definition["steps"]
    if references and not definition.get("references"):
        raise ValueError("image.references_unsupported")
    environment = dict(os.environ, CUDA_DEVICE_ORDER="PCI_BUS_ID", CUDA_VISIBLE_DEVICES=str(device_index))
    seed = random.randrange(0, 2**31) if seed is None else seed
    images = []
    with tempfile.TemporaryDirectory(prefix="missum-image-") as folder:
        # A file instead of an argument: Windows limits a command line to 32,767 characters.
        prompt_file = Path(folder) / "prompt.txt"
        prompt_file.write_text(edit_prompt(definition, prompt, len(references)) if references else prompt, encoding="utf-8", newline="\n")
        sources = []
        for index, data in enumerate(references):
            sources.append(Path(folder) / f"reference-{index + 1}{'.png' if data.startswith(PNG_SIGNATURE) else '.jpg'}")
            sources[-1].write_bytes(data)
        for index in range(count):
            image_seed = (seed + index) % 2**31
            output = Path(folder) / f"image-{index}.png"
            progress(dict(phase="loading", image=index + 1, count=count, step=0, steps=steps))
            _run(command(cli, model, prompt_file, width, height, image_seed, output, sources), environment, index, count, steps,
                 progress, cancelled, images, log, popen or subprocess.Popen)
            if not output.is_file():
                raise RuntimeError("stable-diffusion.cpp finished without writing an image")
            images.append((image_seed, output.read_bytes()))
    return images


def _run(arguments, environment, index, count, steps, progress, cancelled, images, log, popen):
    process = popen(arguments, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=environment,
                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    tail = bytearray()
    state = dict(step=0)

    def read():
        line = bytearray()
        # Progress bars are redrawn with carriage returns, so lines end at either character.
        while chunk := process.stdout.read(1):
            if chunk not in (b"\r", b"\n"):
                line.extend(chunk)
                continue
            if line:
                tail.extend(line + b"\n")
                del tail[:-8192]
                match = STEP_PATTERN.search(line.decode("utf-8", errors="replace"))
                if match and int(match[2]) == steps and int(match[1]) != state["step"]:
                    state["step"] = int(match[1])
                line.clear()

    reader = threading.Thread(target=read, daemon=True)
    reader.start()
    deadline = time.monotonic() + IMAGE_TIMEOUT_SECONDS
    reported, last_report = -1, 0.0
    try:
        while process.poll() is None:
            if cancelled():
                raise ImageCancelled("image.cancelled")
            if time.monotonic() > deadline:
                raise TimeoutError("image.timeout")
            # A repeated line also shows a caller that went away.
            if state["step"] != reported or time.monotonic() - last_report > 5:
                reported, last_report = state["step"], time.monotonic()
                progress(dict(phase="drawing" if reported else "loading", image=index + 1, count=count,
                              step=reported, steps=steps))
            time.sleep(0.2)
    finally:
        if process.poll() is None:
            process.kill()
        process.wait()
        reader.join(timeout=5)
        if log is not None:
            log(bytes(tail).decode("utf-8", errors="replace"))
    if process.returncode != 0:
        lines = bytes(tail).decode("utf-8", errors="replace").strip().splitlines()
        raise RuntimeError("stable-diffusion.cpp failed: " + " | ".join(lines[-4:]))


def encode(images):
    return [dict(seed=seed, mediaType="image/png", data=base64.b64encode(data).decode("ascii")) for seed, data in images]
