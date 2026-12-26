from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import hashlib
import shutil
import subprocess

import pytest
from fastapi import HTTPException
from PIL import Image, ImageStat

import app

# The films of the tests are made within the limits of the service's container as well.
THREADS = ["-filter_threads", "2", "-filter_complex_threads", "4"]


def test_webp_is_decoded_to_llama_compatible_jpeg(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setattr(app, "DATA_ROOT", tmp_path)
    monkeypatch.setattr(app, "OUTPUT_ROOT", tmp_path / "output")
    source = tmp_path / "reference.webp"
    Image.new("RGBA", (640, 360), (32, 96, 160, 180)).save(source, "WEBP")

    result = app._inspect_image(source)

    vision = next(item for item in result["artifacts"] if item["role"] == "vision_input")
    vision_path = app.DATA_ROOT / vision["relativePath"]
    with Image.open(vision_path) as decoded:
        assert decoded.format == "JPEG"
        assert decoded.size == (640, 360)
    assert vision["mediaType"] == "image/jpeg"


def test_a_photo_with_a_turn_note_is_upright_for_the_model(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setattr(app, "DATA_ROOT", tmp_path)
    monkeypatch.setattr(app, "OUTPUT_ROOT", tmp_path / "output")
    source = tmp_path / "foto.jpg"
    turned = Image.Exif()
    turned[0x0112] = 6
    Image.new("RGB", (640, 480), (32, 96, 160)).save(source, "JPEG", exif=turned)
    before = source.read_bytes()

    result = app._inspect_image(source)

    paths = {item["role"]: app.DATA_ROOT / item["relativePath"] for item in result["artifacts"]}
    for role, size in (("vision_input", (480, 640)), ("thumbnail", (384, 512))):
        with Image.open(paths[role]) as decoded:
            assert decoded.size == size
            assert not decoded.getexif().get(0x0112)
    assert paths["original"].read_bytes() == before
    assert (result["metadata"]["width"], result["metadata"]["height"]) == (480, 640)


@pytest.mark.parametrize("image_format,extension,media_type", [
    ("PNG", ".png", "image/png"),
    ("JPEG", ".jpg", "image/jpeg"),
    ("WEBP", ".webp", "image/webp"),
])
def test_original_is_byte_exact_while_model_and_thumbnail_are_resized(
    tmp_path: Path, monkeypatch, image_format: str, extension: str, media_type: str,
) -> None:
    monkeypatch.setattr(app, "DATA_ROOT", tmp_path)
    monkeypatch.setattr(app, "OUTPUT_ROOT", tmp_path / "output")
    source = tmp_path / "payload.bin"
    Image.new("RGB", (5000, 1500), (32, 96, 160)).save(source, image_format)
    original_bytes = source.read_bytes()

    result = app._inspect_image(source)

    original = next(item for item in result["artifacts"] if item["role"] == "original")
    original_path = app.DATA_ROOT / original["relativePath"]
    assert original["mediaType"] == media_type
    assert original["fileName"] == "original" + extension
    assert original_path.read_bytes() == original_bytes
    assert hashlib.sha256(original_path.read_bytes()).digest() == hashlib.sha256(original_bytes).digest()
    with Image.open(original_path) as decoded:
        assert decoded.size == (5000, 1500)
    vision = next(item for item in result["artifacts"] if item["role"] == "vision_input")
    with Image.open(app.DATA_ROOT / vision["relativePath"]) as decoded:
        assert decoded.format == "JPEG"
        assert max(decoded.size) == 4096
    thumbnail = next(item for item in result["artifacts"] if item["role"] == "thumbnail")
    with Image.open(app.DATA_ROOT / thumbnail["relativePath"]) as decoded:
        assert decoded.format == "JPEG"
        assert max(decoded.size) == 512
    assert result["metadata"]["width"] == 5000
    assert result["metadata"]["height"] == 1500


def test_original_preserves_alpha_and_png_container(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setattr(app, "DATA_ROOT", tmp_path)
    monkeypatch.setattr(app, "OUTPUT_ROOT", tmp_path / "output")
    source = tmp_path / "payload.bin"
    Image.new("RGBA", (240, 120), (20, 40, 60, 100)).save(source, "PNG")

    result = app._inspect_image(source)

    original = next(item for item in result["artifacts"] if item["role"] == "original")
    original_path = app.DATA_ROOT / original["relativePath"]
    assert original_path.read_bytes() == source.read_bytes()
    with Image.open(original_path) as decoded:
        assert decoded.mode == "RGBA"
        assert decoded.getpixel((0, 0)) == (20, 40, 60, 100)


def test_corrupt_image_is_rejected_before_native_model_request(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setattr(app, "DATA_ROOT", tmp_path)
    monkeypatch.setattr(app, "OUTPUT_ROOT", tmp_path / "output")
    source = tmp_path / "broken.webp"
    source.write_bytes(b"RIFF-not-an-image-WEBP")

    with pytest.raises(HTTPException) as error:
        app._inspect_image(source)

    assert error.value.status_code == 400
    assert error.value.detail == {"errorCode": "media.invalid_image"}


needs_ffmpeg = pytest.mark.skipif(shutil.which("ffmpeg") is None, reason="the media image brings ffmpeg")


@pytest.fixture
def data(tmp_path: Path, monkeypatch) -> Path:
    monkeypatch.setattr(app, "DATA_ROOT", tmp_path)
    monkeypatch.setattr(app, "UPLOAD_ROOT", tmp_path / "uploads")
    monkeypatch.setattr(app, "OUTPUT_ROOT", tmp_path / "artifacts")
    (tmp_path / "uploads").mkdir()
    (tmp_path / "artifacts").mkdir()
    return tmp_path


def _video(path: Path, color: str, frames: int, size: str = "320x192", sound: bool = True, level: int = -18) -> str:
    """Like the raw result of the video model: MJPEG with PCM sound in an AVI. The last frame is white."""
    subprocess.run(["ffmpeg", *THREADS, "-v", "error", "-y", "-f", "lavfi", "-i", f"color={color}:s={size}:r=24:d={frames / 24}",
                    *(["-f", "lavfi", "-i", f"sine=440:r=48000:d={frames / 24 + 0.2}"] if sound else []),
                    "-vf", f"drawbox=c=white:t=fill:enable='eq(n,{frames - 1})'", "-frames:v", str(frames),
                    "-c:v", "mjpeg", "-q:v", "2", *(["-af", f"volume={level + 18}dB,pan=stereo|c0=c0|c1=c0", "-c:a", "pcm_s16le"] if sound else []), "-f", "avi", str(path)], check=True)
    return path.relative_to(app.DATA_ROOT).as_posix()


def _files(result: dict) -> dict[str, Path]:
    return {item["role"]: app.DATA_ROOT / item["relativePath"] for item in result["artifacts"]}


@needs_ffmpeg
def test_a_drawn_video_becomes_an_mp4_with_a_sheet_of_its_frames(data: Path) -> None:
    source = _video(data / "artifacts/raw.bin", "red", 33)

    result = app.encode(app.EncodeRequest(sources=[source], width=320, height=180, fps=24))

    files = _files(result)
    streams = {stream["codec_type"]: stream for stream in app._probe(files["video"])["streams"]}
    assert (streams["video"]["codec_name"], streams["video"]["pix_fmt"], streams["audio"]["codec_name"]) == ("h264", "yuv420p", "aac")
    assert (streams["video"]["width"], streams["video"]["height"], streams["video"]["nb_frames"]) == (320, 180, "33")
    assert result["metadata"]["durationSeconds"] == pytest.approx(33 / 24, abs=0.05)
    assert result["metadata"]["sound"] is True
    times = result["metadata"]["sheetSeconds"]
    assert (len(times), times[0], times[-1]) == (9, 0, pytest.approx(32 / 24, abs=0.01))
    with Image.open(files["sheet"]) as sheet:
        assert sheet.width > 900
        # The last field shows the last frame, the first one the first.
        assert min(sheet.getpixel((sheet.width - 40, sheet.height - 40))) > 200
        assert sheet.getpixel((200, 100))[1] < 90


@needs_ffmpeg
def test_videos_are_joined_in_order_with_the_size_of_the_film_and_silence_where_sound_is_missing(data: Path) -> None:
    first, second = _video(data / "artifacts/a.bin", "red", 24), _video(data / "uploads/b.bin", "blue", 48, "200x200", sound=False)

    result = app.encode(app.EncodeRequest(sources=[first, second], width=320, height=192, fps=24))

    probe = app._probe(_files(result)["video"])
    assert app._stream(probe, "video")["nb_frames"] == "72"
    assert float(app._stream(probe, "audio")["duration"]) == pytest.approx(3, abs=0.05)
    silent = app.encode(app.EncodeRequest(sources=[first, second], width=320, height=192, fps=24, sound=False))
    assert app._stream(app._probe(_files(silent)["video"]), "audio") is None


@needs_ffmpeg
@pytest.mark.parametrize(("levels", "expected"), [((-35,), -6), ((-3,), -3), ((-50,), -20), ((-80,), -80), ((-40, -12), -6)])
def test_a_quiet_video_is_raised_as_a_whole_and_a_loud_or_silent_one_stays(data: Path, levels: tuple[int, ...], expected: int) -> None:
    sources = [_video(data / f"artifacts/{index}.bin", "red", 24, level=level) for index, level in enumerate(levels)]

    result = app.encode(app.EncodeRequest(sources=sources, width=320, height=192, fps=24))

    assert app._peak(_files(result)["video"]) == pytest.approx(expected, abs=2.5)


@needs_ffmpeg
def test_the_sound_of_a_film_does_not_click_at_its_cuts(data: Path) -> None:
    sources = [_video(data / f"artifacts/{index}.bin", "red", 24) for index in range(2)]
    video = _files(app.encode(app.EncodeRequest(sources=sources, width=320, height=192, fps=24)))["video"]
    sound = subprocess.run(["ffmpeg", *THREADS, "-v", "error", "-i", str(video), "-ac", "1", "-ar", "48000", "-f", "s16le", "-"],
                           check=True, capture_output=True).stdout
    samples = memoryview(sound).cast("h")
    loudest = lambda second: max(abs(sample) for sample in samples[max(0, int((second - 0.001) * 48000)):int((second + 0.001) * 48000)])
    assert max(loudest(0), loudest(1)) < loudest(0.5) / 3


@needs_ffmpeg
def test_nothing_the_video_program_noted_is_passed_on(data: Path) -> None:
    plain, noted = data / _video(data / "uploads/p.bin", "red", 24), data / "uploads/m.bin"
    subprocess.run(["ffmpeg", *THREADS, "-v", "error", "-y", "-i", str(plain), "-c", "copy", "-metadata", "IDGL=model_path = D:/models/secret",
                    "-metadata", "title=secret", "-f", "matroska", str(noted)], check=True)
    assert "secret" in str(app._probe(noted))
    video = _files(app.encode(app.EncodeRequest(sources=["uploads/m.bin"], width=320, height=192, fps=24)))["video"]
    assert b"secret" not in video.read_bytes()


@needs_ffmpeg
def test_a_picture_for_the_video_model_looks_like_a_frame_of_a_video(data: Path) -> None:
    noise = Image.effect_noise((320, 192), 24).convert("RGB")
    noise.paste((190, 40, 60), (0, 0, 160, 192))
    noise.save(data / "uploads/n.png")

    def still(**size: int) -> Image.Image:
        result = app.still(app.StillRequest(source="uploads/n.png", **size))
        assert [path.name for path in (data / result["artifacts"][0]["relativePath"]).parent.iterdir()] == ["still.jpg"]
        with Image.open(data / result["artifacts"][0]["relativePath"]) as picture:
            return picture.convert("RGB")

    clean, compressed = still(), still(width=320, height=192)
    assert compressed.size == (320, 192)
    assert compressed.getpixel((80, 96)) == pytest.approx((190, 40, 60), abs=6)
    detail = [ImageStat.Stat(picture.crop((168, 0, 320, 192)).convert("L")).stddev[0] for picture in (clean, compressed)]
    assert 0.5 * detail[0] < detail[1] < 0.99 * detail[0]


def _moving(path: Path, seconds: float, size: str = "320x192", sound: bool = False, *extra: str) -> Path:
    subprocess.run(["ffmpeg", *THREADS, "-v", "error", "-y", "-f", "lavfi", "-i", f"testsrc2=s={size}:r=24:d={seconds}",
                    *(["-f", "lavfi", "-i", f"sine=440:d={seconds}"] if sound else []), "-c:v", "libx264", "-preset", "ultrafast",
                    "-pix_fmt", "yuv420p", *extra, "-f", "matroska", str(path)], check=True)
    return path


def _changing(path: Path, *parts: tuple[str, float]) -> Path:
    """Like a screen recording: a frame only where something changes, each colour stands for so many seconds, and the
    sound goes on behind the last frame."""
    rows = []
    for index, (color, seconds) in enumerate(parts):
        Image.new("RGB", (320, 192), color).save(path.parent / f"part-{index}.png")
        rows.append(f"file part-{index}.png\nduration {seconds}\n")
    (path.parent / "parts.txt").write_text("".join(rows))
    subprocess.run(["ffmpeg", *THREADS, "-v", "error", "-y", "-f", "concat", "-i", str(path.parent / "parts.txt"),
                    "-f", "lavfi", "-i", f"sine=440:d={sum(seconds for _, seconds in parts)}", "-fps_mode", "vfr",
                    "-c:v", "libx264", "-pix_fmt", "yuv420p", "-f", "matroska", str(path)], check=True)
    return path


@needs_ffmpeg
def test_a_short_video_comes_in_single_pictures_and_a_part_of_it_in_larger_ones(data: Path) -> None:
    source = _moving(data / "uploads/s.bin", 3, "1600x900", sound=True)

    def pictures(*part: float) -> list[dict]:
        return app._inspect_av(source, True, *part)["frames"]

    result = app._inspect_av(source, True)
    assert [frame["timecodeSeconds"] for frame in result["frames"]] == pytest.approx([(index + 0.5) / 3 for index in range(9)], abs=0.01)
    assert {(frame["role"], frame["group"]) for frame in result["frames"]} == {("frame", "overview")}
    # The sound stays in the video; the speech worker reads it there.
    assert (result["kind"], result["metadata"]["sound"]) == ("video", True)
    # One small picture stands for the video in the chat; it is no frame for the model.
    [poster] = result["artifacts"]
    assert (poster["role"], "timecodeSeconds" in poster) == ("poster", False)
    with Image.open(data / poster["relativePath"]) as picture:
        assert picture.size == (512, 288)
    part = pictures(1, 2)
    assert ([frame["timecodeSeconds"] for frame in part], part[0]["group"]) == (pytest.approx([1.125, 1.375, 1.625, 1.875]), "detail")
    sizes = []
    for frame in (result["frames"][0], part[0]):
        with Image.open(data / frame["relativePath"]) as picture:
            sizes.append(picture.size)
    assert sizes == [(1280, 720), (1600, 900)]
    # A part behind the end is no reason to show nothing.
    assert len(pictures(20, 30)) == 9
    sound = app._inspect_av(source, False)
    assert (sound["frames"], sound["artifacts"]) == ([], [])


@needs_ffmpeg
def test_a_long_video_fits_on_sheets_with_the_time_at_every_frame(data: Path) -> None:
    source = _moving(data / "uploads/l.bin", 200)
    frames = app._inspect_av(source, True)["frames"]

    assert [(frame["role"], len(frame["times"])) for frame in frames] == [("sheet", 9), ("sheet", 9), ("sheet", 9)]
    times = [seconds for frame in frames for seconds in frame["times"]]
    assert times == pytest.approx([(index + 0.5) * 200 / 27 for index in range(27)], abs=0.05)
    with Image.open(data / frames[0]["relativePath"]) as sheet:
        assert sheet.size == (3 * 512 + 8, 3 * 308 + 8)
    assert sorted(path.name for path in (data / frames[0]["relativePath"]).parent.iterdir()) == ["sheet-01.jpg", "sheet-02.jpg", "sheet-03.jpg"]
    # When little room is left, one sheet still shows the whole video.
    assert [len(frame["times"]) for frame in app._inspect_av(source, True, maximum=1)["frames"]] == [9]


@needs_ffmpeg
def test_a_screen_recording_shows_what_stood_at_each_moment(data: Path) -> None:
    source = _changing(data / "uploads/v.bin", ("red", 6), ("lime", 1), ("blue", 3))

    seen = []
    for frame in app._inspect_av(source, True)["frames"]:
        with Image.open(data / frame["relativePath"]) as picture:
            seen.append((max(zip(picture.convert("RGB").getpixel((100, 100)), "rgb"))[1], frame["timecodeSeconds"], frame.get("untilSeconds")))
    # Nine moments, but only three different pictures: each is shown once with the time for which it stands.
    assert [color for color, _, _ in seen] == ["r", "g", "b"]
    assert seen[0][1] < 1 and 5 < seen[0][2] < 6 and seen[2][1] > 7


@needs_ffmpeg
def test_a_recording_without_a_length_is_seen_and_an_upright_one_stays_upright(data: Path) -> None:
    source = _moving(data / "uploads/b.bin", 4, "320x192", False, "-live", "1")
    assert app._read_duration(app._probe(source)) == 0
    result = app._inspect_av(source, True)
    assert (result["metadata"]["durationSeconds"], len(result["frames"])) == (pytest.approx(4, abs=0.1), 9)

    upright = data / "uploads/h.mp4"
    subprocess.run(["ffmpeg", *THREADS, "-v", "error", "-y", "-i", str(source), "-c", "copy", str(data / "uploads/q.mp4")], check=True)
    subprocess.run(["ffmpeg", *THREADS, "-v", "error", "-y", "-i", str(data / "uploads/q.mp4"), "-c", "copy", "-metadata:s:v:0", "rotate=90", str(upright)], check=True)
    with Image.open(data / app._inspect_av(upright, True)["frames"][0]["relativePath"]) as picture:
        assert picture.size == (192, 320)


@pytest.mark.parametrize("span, whole, maximum, expected", [
    (0, True, 12, (1, 0)), (0.5, True, 12, (2, 0)), (30, True, 12, (9, 0)), (120, True, 12, (12, 0)), (130, True, 21, (18, 2)),
    (600, True, 21, (63, 7)), (7200, True, 21, (108, 12)), (7200, True, 3, (27, 3)), (30, True, 1, (9, 1)), (0.5, True, 1, (2, 1)),
    (10, False, 21, (9, 0)), (40, False, 21, (20, 0)), (100, False, 21, (21, 0)), (10, False, 3, (3, 0)), (600, False, 21, (108, 12))])
def test_a_video_takes_only_as_much_room_as_it_gets(span: float, whole: bool, maximum: int, expected: tuple[int, int]) -> None:
    assert app._plan(span, whole, maximum, 9) == expected


@needs_ffmpeg
def test_several_files_are_looked_at_side_by_side_and_wait_instead_of_failing(data: Path) -> None:
    names = [f"upload-{index:032x}" for index in range(6)]
    for name in names:
        (data / "uploads" / name).mkdir()
        _moving(data / "uploads" / name / "payload.bin", 1)
    with ThreadPoolExecutor(6) as jobs:
        results = list(jobs.map(lambda name: app.inspect(app.InspectRequest(uploadId=name, mediaType="video/mp4")), names))
    assert [len(result["frames"]) for result in results] == [4] * 6


@needs_ffmpeg
def test_the_still_of_a_video_is_its_last_frame_and_no_file_stays_behind(data: Path) -> None:
    result = app.still(app.StillRequest(source=_video(data / "artifacts/raw.bin", "red", 24), video=True))

    still = _files(result)["still"]
    with Image.open(still) as picture:
        assert picture.size == (320, 192)
        assert min(picture.getpixel((160, 96))) > 240
    assert [item.name for item in still.parent.iterdir()] == ["still.jpg"]


def test_a_start_picture_keeps_its_edges_unless_its_shape_really_differs(data: Path) -> None:
    picture = Image.new("RGB", (1280, 720), "red")
    picture.paste("lime", (0, 0, 1280, 8))
    picture.save(data / "uploads/start.png")

    def top(width: int, height: int):
        result = app.still(app.StillRequest(source="uploads/start.png", width=width, height=height))
        with Image.open(_files(result)["still"]) as still:
            assert still.size == (width, height)
            return still.getpixel((width // 2, 1)), still.getpixel((2, height // 2))

    # 704 instead of 720 lines: slightly stretched, the green edge stays. A square cuts the sides off.
    assert top(1280, 704)[0][1] > 150
    assert top(704, 704)[1][0] > 200
    with pytest.raises(HTTPException) as error:
        app.still(app.StillRequest(source="uploads/fehlt.png"))
    assert error.value.detail == {"errorCode": "media.source_missing"}


def test_png_with_bad_chunk_checksum_is_reported_as_invalid_input(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setattr(app, "DATA_ROOT", tmp_path)
    monkeypatch.setattr(app, "OUTPUT_ROOT", tmp_path / "output")
    source = tmp_path / "broken.png"
    Image.new("RGB", (128, 128), "red").save(source, "PNG")
    data = bytearray(source.read_bytes())
    position = data.index(b"IDAT")
    data[position + 4] ^= 1
    source.write_bytes(data)

    with pytest.raises(HTTPException) as error:
        app._inspect_image(source)

    assert error.value.status_code == 400
    assert error.value.detail == {"errorCode": "media.invalid_image"}
