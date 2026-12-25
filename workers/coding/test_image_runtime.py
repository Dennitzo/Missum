import io
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import catalog
import image_runtime


def write(path, size=2 * 1024 * 1024):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("wb") as stream:
        stream.truncate(size)
    return path


class Process:
    def __init__(self, arguments, **options):
        self.arguments, self.environment, self.returncode = arguments, options["env"], None
        self.stdout = io.BytesIO(b"loading\n|==| 1/6 - 1.2s/it\r|====| 6/6 - 1.2s/it\n")
        Path(arguments[arguments.index("-o") + 1]).write_bytes(b"png")

    def poll(self):
        self.returncode = 0
        return 0

    def wait(self):
        return 0


class ImageRuntimeTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.transformer = write(self.root / "models--unsloth--MiniMax-H3-Image-GGUF/snapshots/a/minimax_h3_image_pruned-Q8_0.gguf")

    def companions(self):
        write(self.root / "models--unsloth--MiniMax-H3-GGUF/snapshots/b/qwen3vl_32b_minimax_h3-Q4_K_M.gguf")
        write(self.root / "models--MiniMaxAI--MiniMax-H3-Image/snapshots/c/vae/diffusion_pytorch_model.safetensors")

    def test_companions_in_the_model_folder_are_found(self):
        self.companions()
        source = self.root / "models--MiniMaxAI--MiniMax-H3-Image/snapshots/c/vae/diffusion_pytorch_model.safetensors"
        beside = self.transformer.parent / "vae" / source.name
        beside.parent.mkdir()
        source.replace(beside)
        [model] = image_runtime.discover_image_models(self.root)
        self.assertEqual([], model["missing"])
        self.assertEqual(beside, model["companions"]["vae"])

    def test_missing_companions_are_named(self):
        model, = image_runtime.discover_image_models(self.root)
        self.assertEqual("MiniMax H3 Image · Q8_0", model["displayName"])
        self.assertEqual(2, len(model["missing"]))

    def test_complete_model_is_drawn_on_the_chosen_gpu_and_no_chat_model(self):
        self.companions()
        model, = image_runtime.discover_image_models(self.root)
        self.assertEqual([], model["missing"])
        self.assertFalse(any("qwen3vl_32b_minimax" in str(item["path"]) for item in catalog.discover_models(self.root)))
        started, progress = [], []

        def popen(arguments, **options):
            started.append(Process(arguments, **options))
            return started[-1]

        images = image_runtime.draw("sd-cli", model, 1, "a lighthouse", 1024, 768, 7, 2, progress.append,
                                    lambda: False, popen=popen)
        self.assertEqual([(7, b"png"), (8, b"png")], images)
        self.assertEqual("1", started[0].environment["CUDA_VISIBLE_DEVICES"])
        self.assertIn("--offload-to-cpu", started[0].arguments)
        self.assertIn(str(model["companions"]["vae"]), started[0].arguments)
        self.assertEqual("loading", progress[0]["phase"])
        # The prompt goes through a file: a command line would cut a long one.
        self.assertIn("--prompt-file", started[0].arguments)
        self.assertNotIn("a lighthouse", started[0].arguments)

    def test_source_pictures_are_handed_over_and_named_in_the_prompt(self):
        self.companions()
        model, = image_runtime.discover_image_models(self.root)
        seen = []

        def popen(arguments, **options):
            pictures = [Path(arguments[index + 1]) for index, item in enumerate(arguments) if item == "-r"]
            prompt = Path(arguments[arguments.index("--prompt-file") + 1]).read_text(encoding="utf-8")
            seen.append(([(item.suffix, item.read_bytes()) for item in pictures], prompt))
            return Process(arguments, **options)

        def draw(prompt, *pictures):
            image_runtime.draw("sd-cli", model, 1, prompt, 1024, 768, 7, 1, lambda _: None, lambda: False,
                               popen=popen, references=pictures)
            return seen[-1]

        self.assertEqual(([(".jpg", b"photo")], "Edit <Picture 1>. Make it night"), draw("Make it night", b"photo"))
        self.assertEqual("Put <picture 2> into <Picture 1>", draw("Put <picture 2> into <Picture 1>", b"room", b"\x89PNG chair")[1])
        self.assertEqual([".jpg", ".png"], [suffix for suffix, _ in seen[-1][0]])
        self.assertEqual("Edit <Picture 1>, using <Picture 2> as reference. Add the chair", draw("Add the chair", b"room", b"chair")[1])
        self.assertEqual(([], "a lighthouse"), draw("a lighthouse"))
        with patch.dict(image_runtime.FAMILIES["minimax-h3-image"], references=None), \
                self.assertRaisesRegex(ValueError, "image.references_unsupported"):
            draw("Make it night", b"photo")

    def test_runtime_is_found_next_to_llama(self):
        binary = write(self.root / "NativeRuntime/llama.cpp/versions/b1/llama-server.exe", 1)
        self.assertIsNone(image_runtime.find_cli(binary, {}))
        name = "sd-cli.exe" if image_runtime.os.name == "nt" else "sd-cli"
        cli = write(self.root / "NativeRuntime/stable-diffusion.cpp/versions/v1" / name, 1)
        self.assertEqual(cli, image_runtime.find_cli(binary, {}))


if __name__ == "__main__":
    unittest.main()
