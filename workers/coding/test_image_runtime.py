import base64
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


class Server:
    """Stands in for one sd-server: answers each job at once with a picture named after its prompt."""
    started = []

    def __init__(self, binary, model, device_index, folder):
        self.device_index, self.jobs, self.open = device_index, [], True
        Server.started.append(self)

    def alive(self):
        return self.open

    def call(self, path, body=None):
        if body is not None:
            self.jobs.append(body)
            return dict(id=str(len(self.jobs) - 1))
        if path.endswith("capabilities"):
            return {}
        prompt = self.jobs[int(path.rsplit("/", 1)[1])]["prompt"]
        if "crash" in prompt:
            self.open = False
            raise OSError("gone")
        if "broken" in prompt:
            return dict(status="failed", error=dict(message="no memory"))
        return dict(status="completed", result=dict(images=[dict(b64_json=base64.b64encode(prompt.encode()).decode())]))

    def close(self):
        self.open = False

    def tail(self):
        return "last line"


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
        started = []

        def popen(arguments, **options):
            started.append((arguments, options["env"]))

        with tempfile.TemporaryDirectory() as folder:
            image_runtime.ImageServer("sd-server", model, 1, folder, popen)
        arguments, environment = started[0]
        self.assertEqual("1", environment["CUDA_VISIBLE_DEVICES"])
        self.assertIn("--offload-to-cpu", arguments)
        self.assertIn(str(model["companions"]["vae"]), arguments)
        self.assertEqual("127.0.0.1", arguments[arguments.index("--listen-ip") + 1])

    def draw(self, *orders, cancelled=lambda: False):
        self.companions()
        model, = image_runtime.discover_image_models(self.root)
        Server.started, images, failures, progress = [], [], {}, []
        image_runtime.draw("sd-server", model, 1, [dict(dict(width=1024, height=768, seed=7, count=1), **order) for order in orders],
                           progress.append, cancelled, lambda *image: images.append(image), failures.__setitem__, server=Server)
        return images, failures, progress

    def test_all_orders_are_drawn_with_one_load(self):
        images, failures, progress = self.draw(dict(prompt="fox", count=2), dict(prompt="broken"), dict(prompt="badger"))
        self.assertEqual([(0, 0, 7, b"fox"), (0, 1, 8, b"fox"), (2, 0, 7, b"badger")], images)
        self.assertIn("no memory", failures[1])
        server, = Server.started
        self.assertFalse(server.open)
        self.assertEqual([(1, 4), (2, 4), (3, 4), (4, 4)], [(item["image"], item["count"]) for item in progress if item["phase"] == "loading" and item["step"] == 0][-4:])

    def test_a_server_that_died_is_replaced_for_the_next_order(self):
        images, failures, _ = self.draw(dict(prompt="crash"), dict(prompt="fox"))
        self.assertEqual([1], [image[0] for image in images])
        self.assertIn("last line", failures[0])
        self.assertEqual(2, len(Server.started))

    def test_cancelling_ends_the_server(self):
        with self.assertRaises(image_runtime.ImageCancelled):
            self.draw(dict(prompt="fox"), cancelled=lambda: bool(Server.started))
        self.assertFalse(Server.started[0].open)

    def test_source_pictures_are_handed_over_and_named_in_the_prompt(self):
        def job(prompt, *references):
            self.draw(dict(prompt="first"), dict(prompt=prompt, references=list(references)))
            body = Server.started[0].jobs[1]
            return [base64.b64decode(item) for item in body["ref_images"]], body["prompt"]

        self.assertEqual(([b"photo"], "Edit <Picture 1>. Make it night"), job("Make it night", b"photo"))
        self.assertEqual("Put <picture 2> into <Picture 1>", job("Put <picture 2> into <Picture 1>", b"room", b"chair")[1])
        self.assertEqual("Edit <Picture 1>, using <Picture 2> as reference. Add the chair", job("Add the chair", b"room", b"chair")[1])
        self.assertEqual(([], "a lighthouse"), job("a lighthouse"))
        # A number is the image of an earlier order; without it the dependent order fails alone.
        self.assertEqual([b"first"], job("Make it night", 0)[0])
        images, failures, _ = self.draw(dict(prompt="broken"), dict(prompt="night", references=[0]), dict(prompt="fox"))
        self.assertEqual("image.reference_failed", failures[1])
        self.assertEqual([2], [image[0] for image in images])
        with patch.dict(image_runtime.FAMILIES["minimax-h3-image"], references=None):
            self.assertIn("image.references_unsupported", self.draw(dict(prompt="night", references=[b"photo"]))[1][0])

    def test_runtime_is_found_next_to_llama(self):
        binary = write(self.root / "NativeRuntime/llama.cpp/versions/b1/llama-server.exe", 1)
        self.assertIsNone(image_runtime.find_server(binary, {}))
        name = "sd-server.exe" if image_runtime.os.name == "nt" else "sd-server"
        server = write(self.root / "NativeRuntime/stable-diffusion.cpp/versions/v1" / name, 1)
        self.assertEqual(server, image_runtime.find_server(binary, {}))


if __name__ == "__main__":
    unittest.main()
