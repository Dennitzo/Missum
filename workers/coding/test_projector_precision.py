import struct
import tempfile
import unittest
from pathlib import Path

import catalog
import projector_precision as precision


def projector(path, kind=b"pixtral", file_type=1, halves=(1.0, 0.5, -2.0, 3.140625)):
    path.parent.mkdir(parents=True, exist_ok=True)
    text = lambda value: struct.pack("<Q", len(value)) + value
    header = struct.pack("<4sIQQ", b"GGUF", 3, 3, 4)
    header += text(b"general.architecture") + struct.pack("<I", 8) + text(b"clip")
    header += text(b"general.file_type") + struct.pack("<II", 4, file_type)
    header += text(b"clip.projector_type") + struct.pack("<I", 8) + text(kind)
    header += text(b"general.tags") + struct.pack("<IIQ", 9, 8, 2) + text(b"a") + text(b"bc")
    header += text(b"norm") + struct.pack("<IQIQ", 1, 2, 0, 0)
    header += text(b"weight") + struct.pack("<IQQIQ", 2, 2, 2, 1, 32)
    header += text(b"tail") + struct.pack("<IQIQ", 1, 1, 0, 64)
    header += b"\0" * (-len(header) % 32)
    data = struct.pack("<2f", 7.0, 8.0).ljust(32, b"\0") + struct.pack("<4e", *halves).ljust(32, b"\0") + struct.pack("<f", 9.0)
    path.write_bytes((header + data).ljust(1024 * 1024 + 64, b"\0"))
    return len(header)


def convert(data):
    values = struct.unpack(f"<{len(data) // 2}e", data)
    return b"".join(struct.pack("<f", value)[2:] for value in values)


class ProjectorPrecisionTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.source, self.copies = self.root / "models" / "mmproj-F16.gguf", self.root / "projectors"
        precision._FAILED.clear()

    def test_only_the_half_precision_tensors_change(self):
        start = projector(self.source)
        original = self.source.read_bytes()
        self.assertEqual(self.source, precision.usable_projector(self.source, self.copies))
        self.assertEqual(1, precision.prepare_copies([self.source, self.source], self.copies, "server", lambda _: convert))
        copy = precision.usable_projector(self.source, self.copies)
        self.assertEqual(self.copies, copy.parent)
        data = copy.read_bytes()
        self.assertEqual(original, self.source.read_bytes())
        self.assertEqual(len(original), len(data))
        self.assertEqual(original[start:start + 32], data[start:start + 32])
        self.assertEqual(original[start + 40:], data[start + 40:])
        wide = [struct.unpack("<f", b"\0\0" + data[start + 32 + i * 2:start + 34 + i * 2])[0] for i in range(4)]
        self.assertEqual([1.0, 0.5, -2.0, 3.140625], wide)
        with copy.open("rb") as stream:
            info, tensors, _ = precision._layout(stream)
        self.assertEqual(32, info["fileType"])
        self.assertEqual([0, 30, 0], [tensor[1] for tensor in tensors])
        self.assertFalse(precision.overflows(copy))
        self.assertEqual(0, precision.prepare_copies([self.source], self.copies, "server", lambda _: convert))

    def test_other_vision_files_stay_as_they_are(self):
        for kind, file_type in ((b"qwen3vl_merger", 1), (b"pixtral", 32), (b"pixtral", 0)):
            with self.subTest(kind=kind, file_type=file_type):
                source = self.root / f"{kind.decode()}-{file_type}" / "mmproj.gguf"
                projector(source, kind, file_type)
                self.assertEqual(0, precision.prepare_copies([source], self.copies, "server", lambda _: convert))
                self.assertEqual(source, precision.usable_projector(source, self.copies))

    def test_a_failed_conversion_leaves_the_original_and_is_not_repeated(self):
        projector(self.source)
        calls = []

        def broken(_):
            calls.append(1)
            raise OSError("no library")
        for _ in range(3):
            self.assertEqual(0, precision.prepare_copies([self.source], self.copies, "server", broken))
        self.assertEqual(1, len(calls))
        self.assertEqual(self.source, precision.usable_projector(self.source, self.copies))
        self.assertFalse(list(self.root.glob("projectors/*")))

    def test_unused_copies_go_but_not_while_the_model_folder_is_unreachable(self):
        projector(self.source)
        precision.prepare_copies([self.source], self.copies, "server", lambda _: convert)
        precision.prepare_copies([], self.copies, "server", lambda _: convert)
        self.assertEqual(1, len(list(self.copies.iterdir())))
        other = self.root / "other" / "mmproj.gguf"
        projector(other, b"qwen3vl_merger")
        precision.prepare_copies([other], self.copies, "server", lambda _: convert)
        self.assertEqual([], list(self.copies.iterdir()))

    def test_the_presets_use_the_copy_and_keep_the_model_id(self):
        from test_catalog import gguf
        gguf(self.root / "models" / "vision-model.gguf")
        projector(self.source)
        target = self.root / "models.ini"
        before = catalog.write_presets(self.root / "models", target)
        self.assertIn(self.source.as_posix(), target.read_text())
        precision.prepare_copies([self.source], target.resolve().parent / "projectors", "server", lambda _: convert)
        after = catalog.write_presets(self.root / "models", target)
        self.assertNotIn(self.source.as_posix(), target.read_text())
        self.assertIn("/projectors/mmproj-", target.read_text())
        self.assertEqual([model["id"] for model in before], [model["id"] for model in after])


if __name__ == "__main__":
    unittest.main()
