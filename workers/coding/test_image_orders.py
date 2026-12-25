"""Where an image is drawn, which model draws it, and what happens to the language models meanwhile."""
import base64
import json
import os
import subprocess
import tempfile
import unittest
import urllib.request
from pathlib import Path
from unittest.mock import patch

import catalog
from image_runtime import INSTALL_SCRIPT, ImageCancelled, RuntimeInstaller

GIB = 1024**3


def write(path, size=2 * 1024 * 1024):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("wb") as stream:
        stream.truncate(size)
    return path


class ImageOrderTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.snapshot = self.root / "models--unsloth--MiniMax-H3-Image-GGUF/snapshots/a"
        write(self.snapshot / "minimax_h3_image_pruned-Q4_K.gguf")
        write(self.snapshot / "minimax_h3_image_pruned-Q8_0.gguf")
        write(self.snapshot / "qwen3vl_32b_minimax_h3-Q4_K_M.gguf")
        write(self.snapshot / "vae/diffusion_pytorch_model.safetensors")
        self.cli = write(self.root / "sd-cli.exe", 1)
        self.manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081)
        self.active = []
        self.manager.router = lambda path, body=None, timeout=15: dict(
            data=[dict(id=name, status=dict(value="loaded")) for name in self.active])
        for name, value in (("find_cli", self.cli), ("required_bytes", 28 * GIB)):
            patcher = patch.object(catalog, name, return_value=value)
            patcher.start()
            self.addCleanup(patcher.stop)

    def plan(self, free0, free1, model=None):
        devices = [dict(index=0, device="CUDA0", free=free0 * GIB, total=48 * GIB),
                   dict(index=1, device="CUDA1", free=free1 * GIB, total=48 * GIB)]
        with patch.object(catalog, "gpu_inventory", return_value=devices):
            plan = self.manager.image_plan(model)
        return plan["mode"], plan["gpuIndex"], plan["needsUnload"], plan.get("releaseCopy")

    def main(self, devices="CUDA0", copy=0):
        self.active = ["main"] + (["main@subagent"] if copy else [])
        self.manager.placements = {"main": devices, "main@subagent": "CUDA1"}
        self.manager.allocations = {"main@subagent": copy * GIB}

    def test_the_image_draws_beside_the_main_model_when_the_second_gpu_is_free(self):
        self.main()
        self.assertEqual(("parallel", 1, False, None), self.plan(8, 46))

    def test_the_idle_copy_makes_room_and_the_main_model_stays(self):
        self.main(copy=38)
        self.assertEqual(("parallel", 1, False, "main@subagent"), self.plan(8, 8))
        self.main(copy=12)
        self.assertEqual(("parallel", 1, False, None), self.plan(8, 34))

    def test_a_main_model_on_both_gpus_waits_and_is_unloaded_only_when_it_is_in_the_way(self):
        self.main(None)
        self.assertEqual(("sequential", 1, True, None), self.plan(10, 10))
        self.assertEqual(("sequential", 1, False, None), self.plan(10, 34))

    def test_a_main_model_without_a_fixed_gpu_counts_only_on_the_gpus_it_really_took(self):
        self.main(None)
        self.manager.occupied = {"main": ["CUDA0"]}
        self.assertEqual(("parallel", 1, False, None), self.plan(2, 45))
        self.manager.occupied = {"main": ["CUDA0", "CUDA1"]}
        self.assertEqual(("sequential", 1, False, None), self.plan(10, 34))

    def test_nothing_loaded_means_nothing_to_unload(self):
        self.assertEqual(("parallel", 1, False, None), self.plan(46, 46))

    def test_the_selected_model_draws_and_a_vanished_choice_falls_back_like_the_menu(self):
        small, large = self.manager.image_models()["models"]
        self.assertEqual(large["id"], self.manager._image_model(large["id"])["id"])
        self.assertEqual(small["id"], self.manager._image_model("image/removed~000000000000")["id"])
        self.assertEqual(small["id"], self.manager._image_model(None)["id"])
        (self.snapshot / "vae/diffusion_pytorch_model.safetensors").unlink()
        with self.assertRaisesRegex(ValueError, "image.model_incomplete: VAE"):
            self.manager._image_model(large["id"])
        for path in self.snapshot.glob("*.gguf"):
            path.unlink()
        with self.assertRaisesRegex(ValueError, "image.model_missing"):
            self.manager._image_model(large["id"])

    def test_a_long_prompt_reaches_the_drawing_through_the_control_port(self):
        seen = []
        server = catalog.start_gpu_control(self.manager, "127.0.0.1", 0)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        prompt = "Käfer im Gras. " * 8000
        photo = bytes(range(256)) * 8192
        body = json.dumps(dict(prompt=prompt, width=1024, height=1024, seed=2**31 - 1, gpuIndex=1,
                               references=[base64.b64encode(photo).decode()])).encode()
        with patch.object(catalog, "draw", side_effect=lambda *arguments, **options: seen.append((arguments[3], options["references"])) or [(1, b"png")]):
            request = urllib.request.Request(f"http://127.0.0.1:{server.server_address[1]}/images/generate", body)
            with urllib.request.urlopen(request, timeout=30) as response:
                lines = [json.loads(line) for line in response]
        self.assertEqual([(prompt, [photo])], seen)
        with self.assertRaisesRegex(ValueError, "image.invalid_reference"):
            self.manager.image_generate(dict(prompt="x", references=["kein Bild"]), None, lambda: False)
        self.assertEqual(1, len(lines[-1]["result"]["images"]))
        self.assertIsNone(self.manager.image_gpu)

    def test_a_main_model_waits_for_the_drawing_before_it_is_placed(self):
        self.manager.image_gpu = 1
        order = []

        def refresh():
            order.append(self.manager.image_gpu)
            raise ValueError("placed")

        def drawn(_):
            self.manager.image_gpu = None

        with patch.object(self.manager, "_reuse_loaded", return_value=None), patch.object(
                self.manager, "refresh", side_effect=refresh), patch.object(catalog.time, "sleep", side_effect=drawn):
            with self.assertRaisesRegex(ValueError, "placed"):
                self.manager.load("main")
        self.assertEqual([None], order)

    def test_stopping_the_supervisor_ends_the_drawing(self):
        def draw(*arguments, **_):
            self.assertFalse(arguments[9]())
            (self.root / "stop.requested").write_text("stop")
            if arguments[9]():
                raise ImageCancelled("image.cancelled")

        with patch.object(catalog, "draw", side_effect=draw), self.assertRaises(ImageCancelled):
            self.manager.image_generate(dict(prompt="Ein Käfer"), lambda _: None, lambda: False)
        self.assertIsNone(self.manager.image_gpu)
        self.assertTrue(self.manager.image_lock.acquire(blocking=False))


class RuntimeInstallerTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.script = write(Path(folder.name) / "manage-image-runtime.ps1", 1)
        self.cli, self.runs = None, []

    def installer(self, code=0, error=b"", installs=True):
        def run(arguments, **_):
            self.runs.append(arguments)
            if installs:
                self.cli = Path("sd-cli.exe")
            return subprocess.CompletedProcess(arguments, code, b"", error)

        return RuntimeInstaller(lambda: self.cli, self.script, run)

    @unittest.skipUnless(os.name == "nt", "installs a Windows build")
    def test_an_order_installs_the_missing_program_once_and_tells_that_it_does(self):
        installer, phases = self.installer(), []
        self.assertEqual(Path("sd-cli.exe"), installer.wait(phases.append, lambda: False))
        installer.start()
        self.assertEqual(Path("sd-cli.exe"), installer.wait(phases.append, lambda: False))
        self.assertEqual(1, len(self.runs))
        self.assertIn(str(self.script), self.runs[0])
        self.assertLessEqual({item["phase"] for item in phases}, {"installing"})

    @unittest.skipUnless(os.name == "nt", "installs a Windows build")
    def test_a_failed_installation_names_its_reason_and_only_an_order_tries_again_at_once(self):
        installer = self.installer(1, "Für die Bildlaufzeit fehlt Speicherplatz.\r\n".encode("oem"), installs=False)
        for _ in range(2):
            with self.assertRaisesRegex(ValueError, "image.runtime_missing: Für die Bildlaufzeit fehlt Speicherplatz."):
                installer.wait(lambda _: None, lambda: False)
        installer.start()
        self.assertEqual(2, len(self.runs))

    def test_the_script_is_shipped_with_the_supervisor(self):
        self.assertTrue(INSTALL_SCRIPT.is_file())


if __name__ == "__main__":
    unittest.main()
