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
        self.cli = write(self.root / "sd-server.exe", 1)
        self.manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081)
        self.active = []
        self.manager.router = lambda path, body=None, timeout=15: dict(
            data=[dict(id=name, status=dict(value="loaded")) for name in self.active])
        for name, value in (("find_server", self.cli), ("required_bytes", 28 * GIB), ("gpu_inventory", self.gpus(46, 46))):
            patcher = patch.object(catalog, name, return_value=value)
            patcher.start()
            self.addCleanup(patcher.stop)

    @staticmethod
    def gpus(free0, free1):
        return [dict(index=0, device="CUDA0", free=free0 * GIB, total=48 * GIB),
                dict(index=1, device="CUDA1", free=free1 * GIB, total=48 * GIB)]

    def plan(self, instance=None, free=(8, 8)):
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus(*free)):
            plan = self.manager.image_plan(None, instance)
        return plan["gpuIndex"], plan["unload"]

    def main(self, devices="CUDA0", *active):
        self.active = list(active or ("main",))
        self.manager.placements = {"main": devices, "main@subagent": "CUDA1"}

    def test_each_agent_gives_up_its_own_model_and_the_other_one_stays(self):
        self.main("CUDA0", "main", "main@subagent")
        self.assertEqual((0, ["main"]), self.plan())
        self.assertEqual((1, ["main@subagent"]), self.plan("main@subagent"))
        # A subagent that shares the main model (which waits for it) gives up that one.
        self.assertEqual((0, ["main"]), self.plan("main"))
        # Its own model is away already: the image still stays off the GPU of the other agent.
        self.main("CUDA0", "main@subagent")
        self.assertEqual((0, []), self.plan(free=(46, 8)))
        self.main("CUDA0", "main")
        self.assertEqual((1, []), self.plan("main@subagent", free=(8, 46)))

    def test_a_model_on_both_gpus_makes_room_and_only_the_gpus_it_really_took_count(self):
        self.main(None)
        self.assertEqual((1, ["main"]), self.plan())
        self.manager.occupied = {"main": ["CUDA0"]}
        self.assertEqual((0, ["main"]), self.plan(free=(2, 45)))

    def test_nothing_loaded_means_nothing_to_unload_and_the_emptier_gpu_draws(self):
        self.assertEqual((1, []), self.plan(free=(46, 46)))
        self.assertEqual((0, []), self.plan(free=(46, 30)))

    def test_a_copy_that_came_back_makes_room_and_returns_after_the_image(self):
        self.main("CUDA0", "main", "main@subagent")
        steps = []
        with patch.object(catalog, "draw", side_effect=lambda *_, **__: steps.append("draw")), patch.object(
                self.manager.sessions, "save", side_effect=lambda name, _: steps.append("save " + name)), patch.object(
                self.manager, "_unload_and_wait", side_effect=lambda names, _: steps.append("unload " + names[0])), patch.object(
                self.manager, "_preload_copy", side_effect=lambda name: steps.append(("copy of", name, self.manager.image_gpu))):
            self.manager.image_generate(dict(gpuIndex=1, images=[dict(prompt="Ein Käfer")]), lambda _: None, lambda: False, None, None)
        self.assertEqual(["save main@subagent", "unload main@subagent", "draw", ("copy of", "main", None)], steps)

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
        body = json.dumps(dict(gpuIndex=1, images=[
            dict(prompt=prompt, width=1024, height=1024, seed=2**31 - 1, references=[base64.b64encode(photo).decode()]),
            dict(prompt="again", references=[0])])).encode()

        def draw(server, model, gpu, orders, progress, cancelled, done, failed, log, memory):
            seen.extend((order["prompt"], order["references"]) for order in orders)
            done(0, 0, 1, b"png")
            failed(1, "no memory")

        with patch.object(catalog, "draw", side_effect=draw):
            request = urllib.request.Request(f"http://127.0.0.1:{server.server_address[1]}/images/generate", body)
            with urllib.request.urlopen(request, timeout=30) as response:
                lines = [json.loads(line) for line in response]
        self.assertEqual([(prompt, [photo]), ("again", [0])], seen)
        self.assertEqual([dict(image=dict(order=0, number=0, seed=1, data=base64.b64encode(b"png").decode())),
                          dict(failed=dict(order=1, message="no memory")), dict(finished=True)], lines[-3:])
        for references in (["kein Bild"], [0]):
            with self.assertRaisesRegex(ValueError, "image.invalid_reference"):
                self.manager.image_generate(dict(images=[dict(prompt="x", references=references)]), None, lambda: False, None, None)
        self.assertIsNone(self.manager.image_gpu)

    def test_videos_have_their_own_models_and_arrive_in_pieces(self):
        snapshot = self.root / "models--unsloth--LTX-2.5-GGUF/snapshots/a"
        with self.assertRaisesRegex(ValueError, "video.model_missing"):
            self.manager.image_plan(None, kind="video")
        write(snapshot / "distilled/ltx-2.5-22b-distilled-Q8_0.gguf")
        with self.assertRaisesRegex(ValueError, "video.model_incomplete: Text-Encoder"):
            self.manager.image_plan(None, kind="video")
        for name in ("text_encoders/gemma4-12b-with-proj-ltx-2.5-bf16.safetensors", "vae/ltx-2.5-video-vae-conv-bf16.safetensors",
                     "vae/ltx-2.5-audio-vae-bf16.safetensors", "latent_upscale_models/ltx-2.5-latent-spatial-upscaler-x2-bf16-1.0.safetensors"):
            write(snapshot / name)
        listed = self.manager.image_models()
        self.assertEqual(["MiniMax H3 Image · Q4_K", "MiniMax H3 Image · Q8_0"], [model["displayName"] for model in listed["models"]])
        [video] = listed["videos"]
        self.assertEqual(("LTX-2.5 distilled · Q8_0", []), (video["displayName"], video["missing"]))
        self.main("CUDA0", "main")
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus(8, 8)):
            self.assertEqual(["main"], self.manager.image_plan(video["id"], kind="video")["unload"])

        server = catalog.start_gpu_control(self.manager, "127.0.0.1", 0)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        film, seen = bytes(range(256)) * 8192, []
        order = dict(prompt="A fox runs", width=1280, height=704, frames=121, fps=24)
        body = json.dumps(dict(gpuIndex=0, videos=[dict(order, startImage=base64.b64encode(b"photo").decode()),
                                                   dict(order, startImage=0, endImage=None)])).encode()

        def draw(server, model, gpu, orders, progress, cancelled, done, failed, log, memory):
            seen.append((model["kind"], [item["references"] for item in orders]))
            done(0, 0, 7, film)
            failed(1, "no memory")

        with patch.object(catalog, "draw", side_effect=draw):
            request = urllib.request.Request(f"http://127.0.0.1:{server.server_address[1]}/videos/generate", body)
            with urllib.request.urlopen(request, timeout=30) as response:
                lines = [json.loads(line) for line in response]
        self.assertEqual([("video", [[b"photo", None], [0, None]])], seen)
        start = next(index for index, line in enumerate(lines) if "video" in line)
        self.assertEqual(dict(order=0, seed=7, length=len(film)), lines[start]["video"])
        pieces = [base64.b64decode(line["data"]) for line in lines[start + 1:] if "data" in line]
        self.assertGreater(len(pieces), 1)
        self.assertEqual(film, b"".join(pieces))
        self.assertEqual([dict(failed=dict(order=1, message="no memory")), dict(finished=True)], lines[-2:])
        for change in (dict(width=1270), dict(frames=120), dict(startImage=0), dict(prompt=" ")):
            with self.assertRaisesRegex(ValueError, "video.invalid_"):
                self.manager.image_generate(dict(videos=[dict(order, **change)]), None, lambda: False, None, None, "video")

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
            self.assertFalse(arguments[5]())
            (self.root / "stop.requested").write_text("stop")
            if arguments[5]():
                raise ImageCancelled("image.cancelled")

        with patch.object(catalog, "draw", side_effect=draw), self.assertRaises(ImageCancelled):
            self.manager.image_generate(dict(images=[dict(prompt="Ein Käfer")]), lambda _: None, lambda: False, None, None)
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
                self.cli = Path("sd-server.exe")
            return subprocess.CompletedProcess(arguments, code, b"", error)

        return RuntimeInstaller(lambda: self.cli, self.script, run)

    @unittest.skipUnless(os.name == "nt", "installs a Windows build")
    def test_an_order_installs_the_missing_program_once_and_tells_that_it_does(self):
        installer, phases = self.installer(), []
        self.assertEqual(Path("sd-server.exe"), installer.wait(phases.append, lambda: False))
        installer.start()
        self.assertEqual(Path("sd-server.exe"), installer.wait(phases.append, lambda: False))
        self.assertEqual(1, len(self.runs))
        self.assertIn(str(self.script), self.runs[0])
        self.assertLessEqual({item["phase"] for item in phases}, {"installing"})

    @unittest.skipUnless(os.name == "nt", "installs a Windows build")
    def test_a_failed_installation_names_its_reason_and_only_an_order_tries_again_at_once(self):
        reason = "Für die Laufzeit für Bilder und Videos fehlt Speicherplatz."
        installer = self.installer(1, (reason + "\r\n").encode("oem"), installs=False)
        for _ in range(2):
            with self.assertRaisesRegex(ValueError, "image.runtime_missing: " + reason):
                installer.wait(lambda _: None, lambda: False)
        installer.start()
        self.assertEqual(2, len(self.runs))

    def test_the_script_is_shipped_with_the_supervisor(self):
        self.assertTrue(INSTALL_SCRIPT.is_file())


if __name__ == "__main__":
    unittest.main()
