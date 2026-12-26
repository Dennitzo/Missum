from __future__ import annotations

import json
import math
import re
import shutil
import subprocess
import threading
import uuid
import warnings
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from fastapi import FastAPI, HTTPException
from PIL import Image, ImageDraw, ImageFont, ImageOps
from pydantic import BaseModel, ConfigDict, Field

from common.worker_security import resolve_data_path


DATA_ROOT = Path("/data")
UPLOAD_ROOT = DATA_ROOT / "uploads"
OUTPUT_ROOT = DATA_ROOT / "artifacts" / "worker"
Image.MAX_IMAGE_PIXELS = 50_000_000
warnings.simplefilter("error", Image.DecompressionBombWarning)
# Several files of one order, and those of a subagent, are prepared at the same time.
PROCESS_GATE = threading.Semaphore(4)
FRAME_JOBS = ThreadPoolExecutor(max_workers=8)
# Without a number every ffmpeg starts threads for all processor cores, for reading, filtering and writing each; a few
# videos at the same time then exceed what the container may start, and all of them fail.
FFMPEG = ["ffmpeg", "-nostdin", "-hide_banner", "-filter_threads", "2", "-filter_complex_threads", "8"]
READ_THREADS = ["-threads", "4"]
STILL_THREADS = ["-threads", "1"]
VIDEO_THREADS = ["-threads", "16"]
# Generated videos are encoded one after the other; an upload is inspected beside them.
ENCODE_GATE = threading.Semaphore(1)
# The video model makes quiet scenes so quiet that nothing is heard. One gain for the whole video brings its loudest
# moment up to this peak and leaves loud and quiet in it as they are; what is silent stays silent.
SOUND_PEAK_DB = -6.0
MAX_SOUND_GAIN_DB = 30.0
SOUND_FADE = 0.02
# A whole video is looked at every ten seconds, a chosen part of it every two and in larger pictures.
OVERVIEW_SPACING, OVERVIEW_SIDE = 10.0, 1280
DETAIL_SPACING, DETAIL_SIDE = 2.0, 1920
# With larger gaps than this a part is too long for single pictures as well.
MAX_DETAIL_GAP = 5.0
# A clip of a few seconds, such as a generated video, needs several pictures; one says nothing about its motion.
MIN_FRAMES = 9
# Up to so many frames are pictures of their own. A longer video goes on sheets, nine or ten frames on each.
MAX_SINGLE_FRAMES = 12
MAX_SHEETS = 12
MAX_PICTURES = 32


class StrictModel(BaseModel):
    model_config = ConfigDict(extra="forbid")


class InspectRequest(StrictModel):
    uploadId: str = Field(pattern=r"^upload-[a-f0-9]{32}$")
    mediaType: str = Field(min_length=3, max_length=128)
    # Only this part of a video.
    start: float = Field(default=0, ge=0)
    end: float | None = Field(default=None, gt=0)
    maximumPictures: int = Field(default=MAX_SINGLE_FRAMES, ge=1, le=MAX_PICTURES)


class EncodeRequest(StrictModel):
    # Paths below /data, in the order in which they are played.
    sources: list[str] = Field(min_length=1, max_length=100)
    width: int = Field(ge=64, le=4096, multiple_of=2)
    height: int = Field(ge=64, le=4096, multiple_of=2)
    fps: int = Field(ge=1, le=60)
    sound: bool = True


class StillRequest(StrictModel):
    source: str = Field(min_length=1, max_length=512)
    video: bool = False
    # Exactly this size, for the video model; without it the picture stays as it is.
    width: int | None = Field(default=None, ge=64, le=4096, multiple_of=2)
    height: int | None = Field(default=None, ge=64, le=4096, multiple_of=2)


app = FastAPI(title="Missum AI Media Worker", docs_url=None, redoc_url=None, openapi_url=None)


@app.get("/health")
def health() -> dict:
    return {"status": "live", "worker": "media"}


@app.get("/status")
def status() -> dict:
    return {
        "status": "ready",
        "ffmpeg": _tool_version("ffmpeg"),
        "ffprobe": _tool_version("ffprobe"),
        "networkAccess": False,
    }


@app.post("/load")
def load() -> dict:
    return status()


@app.post("/release")
def release() -> dict:
    return status()


@app.post("/inspect")
def inspect(request: InspectRequest) -> dict:
    with PROCESS_GATE:
        source = resolve_data_path(
            str(UPLOAD_ROOT / request.uploadId / "payload.bin"),
            str(UPLOAD_ROOT),
        )
        prefix = request.mediaType.split("/", 1)[0].lower()
        if prefix == "image":
            return _inspect_image(source)
        if prefix in {"video", "audio"}:
            return _inspect_av(source, prefix == "video", request.start, request.end, request.maximumPictures)
        raise HTTPException(400, detail={"errorCode": "media.unsupported_type"})


@app.post("/encode")
def encode(request: EncodeRequest) -> dict:
    """One MP4 (H.264, AAC) from the given videos, and a sheet with some of its frames to look at."""
    sources = [_video_source(value) for value in request.sources]
    with ENCODE_GATE:
        return _encode(sources, request.width, request.height, request.fps, request.sound)


@app.post("/still")
def still(request: StillRequest) -> dict:
    """The picture a generated video starts or ends with: an image, or the last frame of a video."""
    source = _video_source(request.source)
    target = _new_job_directory() / "still.jpg"
    frame = target.with_name("last-frame.jpg")
    with ENCODE_GATE:
        try:
            with Image.open(_last_frame(source, frame) if request.video else source) as picture:
                image = ImageOps.exif_transpose(picture).convert("RGB")
        except (OSError, ValueError, SyntaxError, Image.DecompressionBombError, Image.DecompressionBombWarning) as exception:
            raise HTTPException(400, detail={"errorCode": "media.invalid_image"}) from exception
        finally:
            frame.unlink(missing_ok=True)
        if request.width and request.height:
            image = _as_from_a_video(_fit(image, request.width, request.height), target.parent)
        else:
            image.thumbnail((4096, 4096), Image.Resampling.LANCZOS)
        image.save(target, "JPEG", quality=97, subsampling=0)
    return {"kind": "image", "metadata": {"width": image.width, "height": image.height},
            "artifacts": [_artifact(target, "image/jpeg", "still")], "frames": []}


# LTX-2.5 learned from compressed videos and expects a start or end picture to look like a frame of one; from a perfectly
# clean picture less moves. Its makers compress every such picture with exactly these settings.
MODEL_PICTURE_CODEC = ["-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"]


def _as_from_a_video(image: Image.Image, directory: Path) -> Image.Image:
    picture, clip = directory / "picture.png", directory / "picture.mp4"
    try:
        image.save(picture)
        _run([*FFMPEG, "-v", "error", "-y", *STILL_THREADS, "-i", str(picture), *MODEL_PICTURE_CODEC, *VIDEO_THREADS, str(clip)], timeout=60)
        _run([*FFMPEG, "-v", "error", "-y", *READ_THREADS, "-i", str(clip), "-frames:v", "1", *STILL_THREADS, str(picture)], timeout=60)
        with Image.open(picture) as frame:
            return frame.convert("RGB")
    finally:
        picture.unlink(missing_ok=True)
        clip.unlink(missing_ok=True)


# The video model works in steps of 64 px. So small a change of the shape is not visible, and stretching instead of
# cutting keeps the first frame of a video exactly on the picture it starts with.
STRETCH_TOLERANCE = 0.04


def _same_shape(size: tuple[int, int], width: int, height: int) -> bool:
    return abs(size[0] / size[1] * height / width - 1) <= STRETCH_TOLERANCE


def _fit(image: Image.Image, width: int, height: int) -> Image.Image:
    if _same_shape(image.size, width, height):
        return image.resize((width, height), Image.Resampling.LANCZOS)
    return ImageOps.fit(image, (width, height), Image.Resampling.LANCZOS)


def _last_frame(source: Path, target: Path, size: tuple[int, int] | None = None) -> Path:
    # Sound may be longer than the pictures; then only the whole video shows its last one.
    for seek in (["-sseof", "-3"], []):
        _run([*FFMPEG, "-v", "error", "-y", *READ_THREADS, *seek, "-i", str(source), "-map", "0:v:0",
              *(["-vf", f"scale={size[0]}:{size[1]}"] if size else []),
              "-update", "1", "-q:v", "1", *STILL_THREADS, str(target)], timeout=900)
        if target.is_file():
            return target
    raise HTTPException(422, detail={"errorCode": "media.no_frame"})


def _video_source(value: str) -> Path:
    root = UPLOAD_ROOT if value.startswith("uploads/") else OUTPUT_ROOT
    try:
        return resolve_data_path(str(DATA_ROOT / value), str(root))
    except OSError as exception:
        raise HTTPException(404, detail={"errorCode": "media.source_missing"}) from exception


def _probe(source: Path) -> dict:
    return _run_json(["ffprobe", "-v", "error", "-show_format", "-show_streams", "-of", "json", str(source)], timeout=60)


def _stream(probe: dict, kind: str) -> dict | None:
    return next((stream for stream in probe.get("streams", []) if stream.get("codec_type") == kind), None)


def _encode(sources: list[Path], width: int, height: int, fps: int, sound: bool) -> dict:
    probes = [_probe(source) for source in sources]
    if any(_stream(probe, "video") is None for probe in probes):
        raise HTTPException(422, detail={"errorCode": "media.no_video"})
    sounding = [source for source, probe in zip(sources, probes) if sound and _stream(probe, "audio")]
    sound = bool(sounding)
    inputs, graph, parts = [], [], ""
    for index, (source, probe) in enumerate(zip(sources, probes)):
        inputs += ["-threads", "2", "-i", str(source)]
        # Another shape is enlarged until it covers the ordered size, and what stands over is cut off evenly.
        picture = _stream(probe, "video")
        cover = "" if _same_shape((picture["width"], picture["height"]), width, height) \
            else ":force_original_aspect_ratio=increase:force_divisible_by=2"
        graph.append(f"[{index}:v:0]fps={fps},scale={width}:{height}{cover}:flags=lanczos:out_color_matrix=bt709:out_range=tv,"
                     f"crop={width}:{height},setsar=1,format=yuv420p[v{index}]")
        parts += f"[v{index}]"
        if sound:
            # Sound exactly as long as the pictures, or the parts of a film drift apart. A generated one starts and ends
            # abruptly, which clicks at every cut without the short fades.
            duration = _safe_float(picture.get("duration")) or _read_duration(probe)
            graph.append((f"[{index}:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,apad"
                          if source in sounding else "anullsrc=channel_layout=stereo:sample_rate=48000")
                         + f",atrim=duration={duration:.6f},asetpts=PTS-STARTPTS,afade=d={SOUND_FADE},"
                           f"afade=t=out:st={max(0.0, duration - SOUND_FADE):.6f}:d={SOUND_FADE}[a{index}]")
            parts += f"[a{index}]"
    graph.append(f"{parts}concat=n={len(sources)}:v=1:a={int(sound)}[v]" + ("[sum]" if sound else ""))
    if sound:
        graph.append(f"[sum]volume={_gain(max(_peak(source) for source in sounding)):.1f}dB[a]")
    job_dir = _new_job_directory()
    target = job_dir / "video.mp4"
    # The video program notes its whole order in the file, with prompt and local folders; that is not passed on.
    _run([*FFMPEG, "-v", "error", "-y", *inputs, "-filter_complex", ";".join(graph), "-map", "[v]", "-map_metadata", "-1",
          *(["-map", "[a]", "-c:a", "aac", "-b:a", "192k"] if sound else []),
          "-c:v", "libx264", "-preset", "medium", "-crf", "17", "-colorspace", "bt709", "-color_primaries", "bt709",
          "-color_trc", "bt709", "-color_range", "tv", "-movflags", "+faststart", *VIDEO_THREADS, str(target)], timeout=3600)
    probe = _probe(target)
    sheet, times = _sheet(target, probe, fps)
    return {
        "kind": "video",
        "metadata": {"durationSeconds": round(_read_duration(probe), 3), "width": width, "height": height,
                     "framesPerSecond": fps, "sound": sound, "sheetSeconds": times},
        "artifacts": [_artifact(target, "video/mp4", "video"), _artifact(sheet, "image/jpeg", "sheet")],
        "frames": [],
    }


def _peak(source: Path) -> float:
    """The loudest moment of a video's sound in dB below full scale."""
    report = _run([*FFMPEG, "-i", str(source), "-map", "0:a:0",
                   "-af", "aformat=channel_layouts=stereo,volumedetect", "-f", "null", "-"], timeout=900).stderr
    found = re.search(r"max_volume: (-?[\d.]+) dB", report)
    return float(found[1]) if found else 0.0


def _gain(peak: float) -> float:
    silent = SOUND_PEAK_DB - 2 * MAX_SOUND_GAIN_DB
    return 0.0 if peak < silent else min(max(SOUND_PEAK_DB - peak, 0.0), MAX_SOUND_GAIN_DB)


def _sheet(video: Path, probe: dict, fps: int) -> tuple[Path, list[float]]:
    """Frames of a generated video from the first to the last one, each with its number and time."""
    stream = _stream(probe, "video")
    frames = _safe_int(stream.get("nb_frames")) or 1
    columns, rows, box = _layout(*_shown_size(stream))
    count = min(columns * rows, frames)
    numbers = sorted({round(index * (frames - 1) / max(1, count - 1)) for index in range(count)})
    # The middle of a frame's time shows this frame, however its time was rounded in the file.
    pictures = _frames(video, video.parent, [(number + 0.5) / fps for number in numbers], _size(stream, box, enlarge=True))
    frames = [(round(seconds - 0.5 / fps, 2), path) for seconds, path in pictures]
    sheet = _compose([(f"{index + 1} · {seconds:.1f} s", path) for index, (seconds, path) in enumerate(frames)],
                     columns, video.with_name("sheet.jpg"))
    return sheet, [seconds for seconds, _ in frames]


def _layout(width: int, height: int) -> tuple[int, int, tuple[int, int]]:
    """Columns and rows of a sheet and the space for one frame on it."""
    return (3, 3, (512, 448)) if width >= height else (5, 2, (288, 512))


def _shown_size(stream: dict) -> tuple[int, int]:
    """A phone stores an upright video lying on its side with a note how to turn it."""
    turned = any(round(_safe_float(item.get("rotation")) or 0) % 180 for item in stream.get("side_data_list") or [])
    return (stream["height"], stream["width"]) if turned else (stream["width"], stream["height"])


def _size(stream: dict, box: tuple[int, int], enlarge: bool = False) -> tuple[int, int]:
    width, height = _shown_size(stream)
    scale = min(box[0] / width, box[1] / height)
    scale = scale if enlarge else min(1.0, scale)
    return max(2, round(width * scale / 2) * 2), max(2, round(height * scale / 2) * 2)


def _frames(source: Path, directory: Path, times: list[float], size: tuple[int, int]) -> list[tuple[float, Path]]:
    """What a video shows at each of these moments.

    Every moment is jumped to by itself, so nobody waits until a long video is decoded. A screen recording stores a
    frame only when something changes; the filter keeps the one that stands at the moment, not the next one."""
    def frame(index: int) -> Path | None:
        target = directory / f"frame-{index + 1:03d}.jpg"
        _run([*FFMPEG, "-v", "error", "-y", *READ_THREADS, "-noaccurate_seek", "-ss", f"{times[index]:.4f}",
              "-i", str(source), "-map", "0:v:0", "-vf", f"fps=fps=1000:start_time=0,scale={size[0]}:{size[1]}",
              "-frames:v", "1", "-update", "1", "-q:v", "3", *STILL_THREADS, str(target)], timeout=900)
        return target if target.is_file() else None

    paths = list(FRAME_JOBS.map(frame, range(len(times))))
    # Behind its last frame a video goes on showing it.
    missing = next((index for index, path in enumerate(paths) if path is None), None)
    if missing is not None:
        paths[missing] = _last_frame(source, directory / f"frame-{missing + 1:03d}.jpg", size)
    return [(seconds, path) for seconds, path in zip(times, paths) if path is not None]


def _compose(frames: list[tuple[str, Path]], columns: int, target: Path) -> Path:
    """The frames in reading order on one picture, each with its label."""
    gap, font = 4, ImageFont.load_default(size=20)
    with Image.open(frames[0][1]) as picture:
        cell = picture.size
    sheet = Image.new("RGB", (min(columns, len(frames)) * (cell[0] + gap) - gap,
                              math.ceil(len(frames) / columns) * (cell[1] + gap) - gap), "black")
    draw = ImageDraw.Draw(sheet)
    for index, (label, path) in enumerate(frames):
        place = (index % columns * (cell[0] + gap), index // columns * (cell[1] + gap))
        with Image.open(path) as picture:
            sheet.paste(picture, place)
        path.unlink()
        left, top, right, bottom = draw.textbbox((place[0] + 8, place[1] + 6), label, font=font)
        draw.rectangle((left - 5, top - 4, right + 5, bottom + 4), fill="black")
        draw.text((place[0] + 8, place[1] + 6), label, font=font, fill="white")
    sheet.save(target, "JPEG", quality=90, optimize=True)
    return target


def _inspect_image(source: Path) -> dict:
    job_dir = _new_job_directory()
    thumbnail = job_dir / "thumbnail.jpg"
    vision_input = job_dir / "vision-input.jpg"
    try:
        with Image.open(source) as image:
            image.verify()
        with Image.open(source) as image:
            image_format = image.format or "unknown"
            # Keep the original upload unchanged for opening and chat preview.
            # Its suffix and MIME describe the actual decoded container, not the
            # payload.bin transport name or the JPEG used only by the model.
            extension = {
                "JPEG": ".jpg", "PNG": ".png", "WEBP": ".webp", "GIF": ".gif",
                "BMP": ".bmp", "TIFF": ".tiff", "ICO": ".ico", "PPM": ".ppm",
            }.get(image_format)
            if extension is None:
                extension = next((suffix for suffix, name in Image.registered_extensions().items()
                                  if name == image_format), ".bin")
            original = job_dir / ("original" + extension)
            original_media_type = Image.MIME.get(image_format, "image/" + image_format.lower())
            # llama.cpp's multimodal loader is deliberately fed a decoded JPEG
            # instead of the upload container. In particular, otherwise valid
            # WebP files are not supported consistently by every Windows vision
            # build and fail before prompt evaluation starts.
            # A phone stores a portrait photo lying on its side with a note how to turn it.
            image = ImageOps.exif_transpose(image)
            width, height = image.size
            vision = image.copy()
            vision.thumbnail((4096, 4096), Image.Resampling.LANCZOS)
            if vision.mode not in {"RGB", "L"}:
                vision = vision.convert("RGB")
            vision.save(vision_input, "JPEG", quality=95, optimize=True)
            image.thumbnail((512, 512), Image.Resampling.LANCZOS)
            if image.mode not in {"RGB", "L"}:
                image = image.convert("RGB")
            image.save(thumbnail, "JPEG", quality=88, optimize=True)
        shutil.copyfile(source, original)
    except (OSError, ValueError, SyntaxError, Image.DecompressionBombError, Image.DecompressionBombWarning) as exception:
        raise HTTPException(400, detail={"errorCode": "media.invalid_image"}) from exception
    return {
        "kind": "image",
        "metadata": {"width": width, "height": height, "format": image_format},
        "artifacts": [
            _artifact(original, original_media_type, "original"),
            _artifact(vision_input, "image/jpeg", "vision_input"),
            _artifact(thumbnail, "image/jpeg", "thumbnail"),
        ],
        "frames": [],
    }


def _inspect_av(source: Path, pictures: bool, start: float = 0.0, end: float | None = None,
                maximum: int = MAX_SINGLE_FRAMES) -> dict:
    """Length and streams of a recording, and of a video what it shows. Its speech is written down by the speech worker."""
    probe = _probe(source)
    duration = _length(source, probe)
    stream = _stream(probe, "video") if pictures else None
    part = (start, min(end or duration, duration))
    if part[1] <= part[0]:
        part = (0.0, duration)
    format_info = probe.get("format", {})
    return {
        "kind": "video" if stream else "audio",
        "metadata": {
            "durationSeconds": round(duration, 3),
            "startSeconds": round(part[0], 3),
            "endSeconds": round(part[1], 3),
            "sound": _stream(probe, "audio") is not None,
            "formatName": format_info.get("format_name", "unknown"),
            "bitRate": _safe_int(format_info.get("bit_rate")),
            "size": _safe_int(format_info.get("size")),
            "streams": [_sanitize_stream(item) for item in probe.get("streams", [])],
        },
        "artifacts": _poster(source, stream, duration) if stream else [],
        "frames": _pictures(source, stream, *part, part == (0.0, duration), maximum) if stream else [],
    }


def _poster(source: Path, stream: dict, duration: float) -> list[dict]:
    """The one picture that stands for a video in the chat, a little after its start: some fade in from black."""
    pictures = _frames(source, _new_job_directory(), [min(0.5, duration / 2)], _size(stream, (512, 512)))
    return [_artifact(path.rename(path.with_name("poster.jpg")), "image/jpeg", "poster") for _, path in pictures]


def _plan(span: float, whole: bool, maximum: int, cells: int) -> tuple[int, int]:
    """How many frames to take and on how many sheets they go; without a sheet each is a picture of its own."""
    densest = max(1, math.ceil(span * 4))
    wanted = min(densest, max(MIN_FRAMES, math.ceil(span / (OVERVIEW_SPACING if whole else DETAIL_SPACING))))
    if wanted <= min(maximum, MAX_SINGLE_FRAMES) or not whole and span <= maximum * MAX_DETAIL_GAP:
        return min(wanted, maximum), 0
    sheets = min(maximum, MAX_SHEETS, math.ceil(wanted / cells))
    return min(densest, sheets * cells), sheets


def _pictures(source: Path, stream: dict, start: float, end: float, whole: bool, maximum: int) -> list[dict]:
    """The pictures of a video for a conversation: single ones, or sheets on which all of a longer one fits."""
    columns, rows, cell = _layout(*_shown_size(stream))
    count, sheets = _plan(end - start, whole, maximum, columns * rows)
    side = OVERVIEW_SIDE if whole else DETAIL_SIDE
    directory, group = _new_job_directory(), "overview" if whole else "detail"
    frames = _frames(source, directory, [start + (index + 0.5) * (end - start) / count for index in range(count)],
                     _size(stream, cell, enlarge=True) if sheets else _size(stream, (side, side)))
    result: list[dict] = []
    if not sheets:
        shown = None
        for seconds, path in frames:
            content = path.read_bytes()
            if content == shown:
                # Nothing changed since the last picture; it needs no second one.
                result[-1]["untilSeconds"] = round(seconds, 3)
                path.unlink()
                continue
            shown = content
            result.append({**_artifact(path, "image/jpeg", "frame"), "timecodeSeconds": round(seconds, 3), "group": group})
        return result
    for first in range(0, len(frames), columns * rows):
        part = frames[first:first + columns * rows]
        target = directory / f"sheet-{len(result) + 1:02d}.jpg"
        _compose([(_clock(seconds, end), path) for seconds, path in part], columns, target)
        result.append({**_artifact(target, "image/jpeg", "sheet"), "timecodeSeconds": round(part[0][0], 3),
                       "times": [round(seconds, 3) for seconds, _ in part], "group": group})
    return result


def _clock(seconds: float, end: float) -> str:
    if end < 60:
        return f"{seconds:.1f} s"
    minutes, rest = divmod(int(seconds), 60)
    return f"{minutes // 60}:{minutes % 60:02d}:{rest:02d}" if minutes >= 60 else f"{minutes}:{rest:02d}"


def _artifact(path: Path, media_type: str, role: str) -> dict:
    return {
        "relativePath": str(path.relative_to(DATA_ROOT)).replace("\\", "/"),
        "fileName": path.name,
        "mediaType": media_type,
        "role": role,
    }


def _new_job_directory() -> Path:
    destination = OUTPUT_ROOT / f"media-{uuid.uuid4().hex}"
    destination.mkdir(parents=True, exist_ok=False)
    return destination


def _run_json(arguments: list[str], timeout: int) -> dict:
    completed = _run(arguments, timeout=timeout, capture=True)
    try:
        return json.loads(completed.stdout)
    except json.JSONDecodeError as exception:
        raise HTTPException(422, detail={"errorCode": "media.invalid_metadata"}) from exception


def _run(arguments: list[str], timeout: int, capture: bool = False):
    try:
        return subprocess.run(
            arguments,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            text=True,
            check=True,
            timeout=timeout,
            env={"PATH": "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"},
        )
    except subprocess.TimeoutExpired as exception:
        raise HTTPException(504, detail={"errorCode": "media.processing_timeout"}) from exception
    except subprocess.CalledProcessError as exception:
        reason = (exception.stderr or "").strip().splitlines()
        raise HTTPException(422, detail={"errorCode": "media.processing_failed", "message": reason[-1][:300] if reason else ""}) from exception


def _read_duration(probe: dict) -> float:
    try:
        return max(0.0, float(probe.get("format", {}).get("duration", 0)))
    except (TypeError, ValueError):
        return 0.0


def _length(source: Path, probe: dict) -> float:
    """A browser does not note in its recording how long it is; then the last packet tells it."""
    duration = _read_duration(probe)
    if duration:
        return duration
    packets = _run(["ffprobe", "-v", "error", "-show_entries", "packet=pts_time", "-of", "csv=p=0", str(source)],
                   timeout=300, capture=True).stdout.split()
    return max((_safe_float(value.strip(",")) or 0.0 for value in packets), default=0.0)


def _safe_int(value) -> int | None:
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def _safe_float(value) -> float | None:
    try:
        return float(value)
    except (TypeError, ValueError):
        return None


def _sanitize_stream(stream: dict) -> dict:
    return {
        "index": stream.get("index"),
        "codecType": stream.get("codec_type"),
        "codecName": stream.get("codec_name"),
        "width": stream.get("width"),
        "height": stream.get("height"),
        "sampleRate": _safe_int(stream.get("sample_rate")),
        "channels": stream.get("channels"),
    }


def _tool_version(name: str) -> str:
    try:
        completed = subprocess.run(
            [name, "-version"],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            check=True,
            timeout=5,
        )
        return completed.stdout.splitlines()[0][:160]
    except (OSError, subprocess.SubprocessError):
        return "unavailable"
