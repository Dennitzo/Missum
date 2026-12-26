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


def avi(*frames):
    """An MJPEG AVI like the one of sd-server: a sound chunk follows every picture, the index comes last."""
    chunks = b"".join(kind + len(data).to_bytes(4, "little") + data + bytes(len(data) % 2)
                      for frame in frames for kind, data in ((b"00dc", frame), (b"01wb", b"sound")))
    movie = b"LIST" + (4 + len(chunks)).to_bytes(4, "little") + b"movi" + chunks
    return b"RIFF" + bytes(4) + b"AVI LIST" + (4).to_bytes(4, "little") + b"hdrl" + movie + b"idx1" + (4).to_bytes(4, "little") + b"00dc"


class Server:
    """Stands in for one sd-server: answers each job at once with a picture (or video) named after its prompt."""
    started = []

    def __init__(self, binary, model, device_index, folder, prompts):
        self.device_index, self.prompts, self.jobs, self.scripts, self.open = device_index, prompts, [], [], True
        Server.started.append(self)

    def alive(self):
        return self.open

    def call(self, path, body=None):
        if path.endswith("/dgl/jobs"):
            self.scripts.append((body, len(self.jobs)))
            return dict(id="script")
        if path.endswith("/script"):
            if "encoder gone" in str(self.scripts[-1]):
                self.open = False
                raise OSError("gone")
            return dict(status="completed", result=dict(type="dict", outputs=[], media=[]))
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
        if "video_frames" in self.jobs[-1]:
            return dict(status="completed", result=dict(b64_json=base64.b64encode(avi(b"start", prompt.encode())).decode()))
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
            image_runtime.ImageServer("sd-server", model, 1, folder, 24, popen)
        arguments, environment = started[0]
        self.assertEqual("1", environment["CUDA_VISIBLE_DEVICES"])
        # The weights stay on the GPU between the images; with this option they would leave it after every step.
        self.assertNotIn("--offload-to-cpu", arguments)
        self.assertEqual("24", arguments[arguments.index("--conditioning-cache-size") + 1])
        self.assertIn("--disable-image-metadata", arguments)
        self.assertIn(str(model["companions"]["vae"]), arguments)
        self.assertEqual("127.0.0.1", arguments[arguments.index("--listen-ip") + 1])

    def draw(self, *orders, cancelled=lambda: False, memory=48 * 1024**3):
        self.companions()
        model, = image_runtime.discover_image_models(self.root)
        Server.started, images, failures, progress = [], [], {}, []
        image_runtime.draw("sd-server", model, 1, [dict(dict(width=1024, height=768, seed=7, count=1), **order) for order in orders],
                           progress.append, cancelled, lambda *image: images.append(image), failures.__setitem__, server=Server,
                           memory=memory)
        return images, failures, progress

    def test_all_orders_are_drawn_with_one_load(self):
        images, failures, progress = self.draw(dict(prompt="fox", count=2), dict(prompt="broken"), dict(prompt="badger"))
        self.assertEqual([(0, 0, 7, b"fox"), (0, 1, 8, b"fox"), (2, 0, 7, b"badger")], images)
        self.assertIn("no memory", failures[1])
        server, = Server.started
        self.assertFalse(server.open)
        self.assertEqual([(1, 4), (2, 4), (3, 4), (4, 4)], [(item["image"], item["count"]) for item in progress if item["phase"] == "loading" and item["step"] == 0][-4:])

    def test_prompts_are_encoded_first_when_the_encoder_does_not_fit_beside_the_model(self):
        orders = [dict(prompt="fox", count=2), dict(prompt="badger", width=768), dict(prompt="night", references=[b"photo"]),
                  dict(prompt="fox")]
        self.draw(*orders)
        self.assertEqual([], Server.started[0].scripts)
        images, failures, _ = self.draw(*orders, memory=6 * 1024**3)
        server, = Server.started
        # One go before the first image: each prompt once, with the size it is drawn in, and none that needs its picture.
        [(script, drawn)] = server.scripts
        self.assertEqual((0, 5, {}, 8), (drawn, len(images), failures, server.prompts))
        self.assertEqual(["fox", "badger"], [script["inputs"][name]["value"] for name in ("prompt0", "prompt1")])
        # The program refuses files that are given as inputs.
        encoder = self.root / "models--unsloth--MiniMax-H3-GGUF/snapshots/b/qwen3vl_32b_minimax_h3-Q4_K_M.gguf"
        self.assertIn(f'load_text_encoder("{encoder.as_posix()}", family = "minimax_h3_image")', script["source"])
        self.assertIn("encode_prompt(text, prompt1, width = 768, height = 768, clip_skip = -1)", script["source"])
        self.assertNotIn("prompt2", script["source"])
        # A single prompt gains nothing, and an encoder that fails costs no image.
        self.draw(dict(prompt="fox", count=4), memory=6 * 1024**3)
        self.assertEqual([], Server.started[0].scripts)
        images, failures, _ = self.draw(dict(prompt="encoder gone"), dict(prompt="badger"), memory=6 * 1024**3)
        self.assertEqual((2, {}, 2), (len(images), failures, len(Server.started)))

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

    def video_model(self, name):
        snapshot = self.root / "models--unsloth--LTX-2.5-GGUF/snapshots/a"
        write(snapshot / name)
        for companion in ("text_encoders/gemma4-12b-with-proj-ltx-2.5-bf16.safetensors", "vae/ltx-2.5-video-vae-conv-bf16.safetensors",
                          "vae/ltx-2.5-audio-vae-bf16.safetensors", "latent_upscale_models/ltx-2.5-latent-spatial-upscaler-x2-bf16-1.0.safetensors"):
            write(snapshot / companion)
        [model] = [item for item in image_runtime.discover_image_models(self.root) if item["kind"] == "video"]
        return model

    def draw_videos(self, model, *orders):
        Server.started, videos, failures, progress = [], [], {}, []
        image_runtime.draw("sd-server", model, 0, [dict(dict(width=1280, height=704, frames=121, fps=24, seed=7, count=1), **order)
                                                   for order in orders], progress.append, lambda: False,
                           lambda *video: videos.append(video), failures.__setitem__, server=Server)
        return videos, failures, progress

    def test_a_video_model_brings_four_companions_and_is_no_chat_model(self):
        model = self.video_model("distilled/ltx-2.5-22b-distilled-Q8_0.gguf")
        self.assertRegex(model["id"], r"^video/ltx-2\.5-22b-distilled-Q8_0~[0-9a-f]{12}$")
        self.assertEqual(("LTX-2.5 distilled · Q8_0", [], (8, 3)), (model["displayName"], model["missing"], model["passes"]))
        self.assertFalse(any("ltx" in str(item["path"]).lower() for item in catalog.discover_models(self.root)))
        started = []
        with tempfile.TemporaryDirectory() as folder:
            image_runtime.ImageServer("sd-server", model, 0, folder, popen=lambda arguments, **_: started.append(arguments))
        [arguments] = started
        for flag, value in (("--llm", model["companions"]["encoder"]), ("--vae", model["companions"]["vae"]),
                            ("--audio-vae", model["companions"]["audio_vae"]), ("--hires-upscalers-dir", model["companions"]["upscaler"].parent),
                            ("--attn-type", "diffusion=int8")):
            self.assertEqual(str(value), arguments[arguments.index(flag) + 1])

    def test_a_distilled_model_drafts_at_half_size_and_the_full_one_does_not(self):
        model = self.video_model("distilled/ltx-2.5-22b-distilled-Q8_0.gguf")
        _, failures, progress = self.draw_videos(model, dict(prompt="A fox runs"))
        [body] = Server.started[0].jobs
        self.assertEqual((640, 352, 121, 24), tuple(body[key] for key in ("width", "height", "video_frames", "fps")))
        self.assertEqual(("ltx-2.5-latent-spatial-upscaler-x2-bf16-1.0", 2.0), (body["hires"]["upscaler"], body["hires"]["scale"]))
        self.assertEqual((8, 8, 3), (body["sample_params"]["sample_steps"], len(body["sample_params"]["custom_sigmas"]) - 1,
                                     len(body["hires"]["custom_sigmas"]) - 1))
        self.assertEqual(({}, 11), (failures, progress[-1]["steps"]))
        model["path"].unlink()
        self.draw_videos(self.video_model("ltx-2.5-22b-dev-Q4_K_M.gguf"), dict(prompt="A fox runs"))
        [body] = Server.started[0].jobs
        self.assertEqual((1280, 704, False), (body["width"], body["height"], "hires" in body))
        self.assertGreater(body["sample_params"]["guidance"]["txt_cfg"], 1)

    def test_a_video_too_large_for_the_card_is_unpacked_in_parts(self):
        self.draw_videos(self.video_model("distilled/ltx-2.5-22b-distilled-Q8_0.gguf"), dict(prompt="usual"),
                         dict(prompt="large", width=1920, height=1088, frames=241), dict(prompt="long", frames=481))
        usual, large, long = (body.get("vae_tiling_params") for body in Server.started[0].jobs)
        self.assertIsNone(usual)
        # Never tiles of the picture itself: their seams would be visible.
        self.assertEqual(dict(enabled=False, temporal_tiling=True, extra_tiling_args="temporal_tile_frames=15,temporal_tile_overlap=2"), large)
        self.assertEqual("temporal_tile_frames=36,temporal_tile_overlap=2", long["extra_tiling_args"])
        small = image_runtime._unpack_in_parts(dict(width=1280, height=704, frames=121), 4 * 1024**3)
        self.assertEqual("temporal_tile_frames=4,temporal_tile_overlap=2", small["vae_tiling_params"]["extra_tiling_args"])

    def test_a_video_goes_on_from_the_last_picture_of_the_one_before(self):
        model = self.video_model("distilled/ltx-2.5-22b-distilled-Q8_0.gguf")
        videos, failures, _ = self.draw_videos(model, dict(prompt="morning", references=[b"photo", None]),
                                               dict(prompt="noon", references=[0, b"end"]), dict(prompt="broken"),
                                               dict(prompt="night", references=[2, None]))
        self.assertEqual([0, 1], [video[0] for video in videos])
        first, second = (tuple(body[key] and base64.b64decode(body[key]) for key in ("init_image", "end_image"))
                         for body in Server.started[0].jobs[:2])
        self.assertEqual(((b"photo", None), (b"morning", b"end")), (first, second))
        self.assertEqual("video.reference_failed", failures[3])
        with self.assertRaisesRegex(ValueError, "video.no_frame"):
            image_runtime.last_frame(b"RIFF")

    def test_runtime_is_found_next_to_llama(self):
        binary = write(self.root / "NativeRuntime/llama.cpp/versions/b1/llama-server.exe", 1)
        self.assertIsNone(image_runtime.find_server(binary, {}))
        name = "sd-server.exe" if image_runtime.os.name == "nt" else "sd-server"
        server = write(self.root / "NativeRuntime/stable-diffusion.cpp/versions/v1" / name, 1)
        self.assertEqual(server, image_runtime.find_server(binary, {}))


if __name__ == "__main__":
    unittest.main()
