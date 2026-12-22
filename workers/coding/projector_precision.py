"""BF16 copies of F16 vision files whose activations overflow in half precision.

The CUDA backend multiplies an F16 weight with activations converted to F16. In a Pixtral vision tower
(NemoChonk) pictures with text or edges exceed 65504 there: the model then returns "non-finite logits" for
every such picture. With BF16 weights the same product keeps the range of F32. The copy has the same tensor
layout and size; it lives in the supervisor's own state directory and the model folder stays untouched.
"""
import ctypes
import hashlib
import os
from pathlib import Path
import shutil
import struct
import sys

F16, BF16, MOSTLY_F16, MOSTLY_BF16 = 1, 30, 1, 32
OVERFLOWING_PROJECTORS = ("pixtral",)
SCALARS = {0: 1, 1: 1, 2: 2, 3: 2, 4: 4, 5: 4, 6: 4, 7: 1, 10: 8, 11: 8, 12: 8}
CHUNK = 4 * 1024 * 1024
_FAILED = set()
_INSPECTED = {}


def _layout(stream):
    """(kv positions, tensors, data start): only what the copy has to change."""
    def number(form):
        size = struct.calcsize(form)
        data = stream.read(size)
        if len(data) != size:
            raise ValueError("Truncated GGUF")
        return struct.unpack(form, data)[0]

    def text():
        length = number("<Q")
        if length > 16 * 1024 * 1024:
            raise ValueError("GGUF string exceeds bound")
        return stream.read(length)

    def skip(kind):
        if kind == 8:
            text()
        elif kind == 9:
            element, count = number("<I"), number("<Q")
            if element in SCALARS:
                stream.seek(SCALARS[element] * count, 1)
            elif element == 8 and count <= 10_000_000:
                for _ in range(count):
                    text()
            else:
                raise ValueError("Invalid GGUF array")
        elif kind in SCALARS:
            stream.seek(SCALARS[kind], 1)
        else:
            raise ValueError("Unknown GGUF value kind")

    if stream.read(4) != b"GGUF" or number("<I") not in (2, 3):
        raise ValueError("Not a GGUF file")
    tensor_count, pairs = number("<Q"), number("<Q")
    if tensor_count > 100_000 or pairs > 100_000:
        raise ValueError("GGUF header exceeds bound")
    info = {"projector": None, "fileType": None, "fileTypeAt": None}
    alignment = 32
    for _ in range(pairs):
        key, kind = text(), number("<I")
        position = stream.tell()
        if key in (b"clip.projector_type", b"clip.vision.projector_type") and kind == 8:
            info["projector"] = text().decode("utf-8", "replace")
        elif key == b"general.file_type" and kind == 4:
            info["fileType"], info["fileTypeAt"] = number("<I"), position
        elif key == b"general.alignment" and kind == 4:
            alignment = number("<I")
        else:
            skip(kind)
    tensors = []
    for _ in range(tensor_count):
        text()
        dimensions = number("<I")
        if not 1 <= dimensions <= 4:
            raise ValueError("Invalid GGUF tensor")
        count = 1
        for _ in range(dimensions):
            count *= number("<Q")
        position = stream.tell()
        tensors.append((position, number("<I"), number("<Q"), count))
    if alignment <= 0 or alignment & (alignment - 1):
        raise ValueError("Invalid GGUF alignment")
    return info, tensors, (stream.tell() + alignment - 1) // alignment * alignment


def overflows(projector):
    """True for an F16 file of a projector family that is known to overflow."""
    status = projector.stat()
    key = (str(projector), status.st_size, status.st_mtime_ns)
    if key not in _INSPECTED:
        try:
            with projector.open("rb") as stream:
                info = _layout(stream)[0]
            _INSPECTED[key] = info["projector"] in OVERFLOWING_PROJECTORS and info["fileType"] == MOSTLY_F16
        except (ValueError, struct.error):
            _INSPECTED[key] = False
    return _INSPECTED[key]


def copy_path(projector, directory):
    status = projector.stat()
    identity = hashlib.sha256(f"{projector.resolve()}|{status.st_size}|{status.st_mtime_ns}".encode()).hexdigest()[:16]
    return Path(directory) / f"mmproj-{identity}-BF16.gguf"


def usable_projector(projector, directory):
    """The finished BF16 copy when this file needs one, else the file itself."""
    projector = Path(projector)
    try:
        if overflows(projector) and (copy := copy_path(projector, directory)).is_file():
            return copy
    except OSError:
        pass
    return projector


def _native_converter(binary):
    """llama.cpp's own row conversions, so the copy matches what its tools would write."""
    folder = Path(binary).parent
    library = next((folder / name for name in ("ggml-base.dll", "libggml-base.so", "libggml-base.dylib")
                    if (folder / name).is_file()), None)
    if library is None:
        raise OSError("ggml-base library not found beside llama-server")
    native = ctypes.CDLL(str(library))
    for function in (native.ggml_fp16_to_fp32_row, native.ggml_fp32_to_bf16_row):
        function.argtypes, function.restype = (ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int64), None

    def convert(data):
        count = len(data) // 2
        wide, narrow = (ctypes.c_float * count)(), (ctypes.c_uint16 * count)()
        native.ggml_fp16_to_fp32_row(data, wide, count)
        native.ggml_fp32_to_bf16_row(wide, narrow, count)
        return bytes(narrow)
    return convert


def write_copy(projector, target, convert):
    """Write the BF16 copy under a temporary name; it appears only when it is complete."""
    projector, target = Path(projector), Path(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    if shutil.disk_usage(target.parent).free < projector.stat().st_size + 1024 ** 3:
        raise OSError(f"Not enough free space for {target}")
    temporary = target.with_suffix(".partial")
    try:
        with projector.open("rb") as source, temporary.open("wb") as output:
            info, tensors, start = _layout(source)
            source.seek(0)
            header = bytearray(source.read(start))
            struct.pack_into("<I", header, info["fileTypeAt"], MOSTLY_BF16)
            halves = []
            for position, kind, offset, count in tensors:
                if kind == F16:
                    struct.pack_into("<I", header, position, BF16)
                    halves.append((start + offset, count * 2))
            output.write(header)
            for begin, size in sorted(halves):
                _copy(source, output, begin - source.tell())
                while size:
                    data = source.read(min(CHUNK, size))
                    if not data or len(data) % 2:
                        raise ValueError("Truncated GGUF tensor")
                    output.write(convert(data))
                    size -= len(data)
            shutil.copyfileobj(source, output, CHUNK)
        if temporary.stat().st_size != projector.stat().st_size:
            raise ValueError("Converted vision file has another size")
        temporary.replace(target)
    finally:
        temporary.unlink(missing_ok=True)


def _copy(source, output, size):
    if size < 0:
        raise ValueError("Overlapping GGUF tensors")
    while size:
        data = source.read(min(CHUNK, size))
        if not data:
            raise ValueError("Truncated GGUF tensor")
        output.write(data)
        size -= len(data)


def prepare_copies(projectors, directory, binary, converter=_native_converter):
    """Create missing copies and remove those no installed model uses. Returns the number of new copies."""
    directory, created, wanted = Path(directory), 0, set()
    for projector in dict.fromkeys(Path(item) for item in projectors):
        try:
            if not overflows(projector):
                continue
            target = copy_path(projector, directory)
            wanted.add(target.name)
            if target.is_file() or target.name in _FAILED:
                continue
            print(f"Vision file {projector.name}: creating a BF16 copy (F16 overflows for this model)", flush=True)
            write_copy(projector, target, converter(binary))
            created += 1
        except (OSError, ValueError, AttributeError, struct.error) as error:
            _FAILED.add(copy_path(projector, directory).name if projector.is_file() else str(projector))
            print(f"BF16 copy of {projector} failed: {error}", file=sys.stderr, flush=True)
    # An empty catalog can be a model folder that is briefly unreachable.
    if projectors and directory.is_dir():
        for stale in directory.glob("mmproj-*-BF16.gguf"):
            if stale.name not in wanted:
                try:
                    os.unlink(stale)
                except OSError:
                    pass  # Still loaded; the next cycle tries again.
    return created
