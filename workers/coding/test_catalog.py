import importlib.util
from pathlib import Path
import struct
import tempfile
import unittest
import urllib.error
import urllib.request
from types import SimpleNamespace
from unittest.mock import patch
import json
import io

spec = importlib.util.spec_from_file_location("coding_catalog", Path(__file__).with_name("catalog.py"))
catalog = importlib.util.module_from_spec(spec)
spec.loader.exec_module(catalog)


def gguf(path, architecture="qwen3", tensors=1, model_type="model", context=32768, pooling=None, template=None, name=None, rope=None,
         blocks=None, width=None, nextn=None, vocab=None, tensor_names=None):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("wb") as stream:
        if tensor_names is not None:
            tensors = len(tensor_names)
        count = 2 + sum(value is not None for value in (context, pooling, template, name, blocks, width, nextn, vocab)) + len(rope or {})
        stream.write(struct.pack("<4sIQQ", b"GGUF", 3, tensors, count))
        for key, value in (("general.architecture", architecture), ("general.type", model_type)):
            key, value = key.encode(), value.encode()
            stream.write(struct.pack("<Q", len(key)) + key + struct.pack("<IQ", 8, len(value)) + value)
        for key, value in ((architecture + ".context_length", context), (architecture + ".pooling_type", pooling),
                           (architecture + ".block_count", blocks), (architecture + ".embedding_length", width),
                           (architecture + ".nextn_predict_layers", nextn), (architecture + ".vocab_size", vocab)):
            if value is not None:
                key = key.encode()
                stream.write(struct.pack("<Q", len(key)) + key + struct.pack("<II", 4, value))
        if name is not None:
            key, value = b"general.name", name.encode()
            stream.write(struct.pack("<Q", len(key)) + key + struct.pack("<IQ", 8, len(value)) + value)
        if template is not None:
            key, value = b"tokenizer.chat_template", template.encode()
            stream.write(struct.pack("<Q", len(key)) + key + struct.pack("<IQ", 8, len(value)) + value)
        for name, value in (rope or {}).items():
            key = f"{architecture}.rope.{name}".encode()
            stream.write(struct.pack("<Q", len(key)) + key)
            if isinstance(value, str):
                value = value.encode()
                stream.write(struct.pack("<IQ", 8, len(value)) + value)
            else:
                kind, fmt = {int: (4, "I"), float: (6, "f"), bool: (7, "?")}[type(value)]
                stream.write(struct.pack("<I" + fmt, kind, value))
        for name in tensor_names or ():
            raw = name.encode()
            stream.write(struct.pack("<Q", len(raw)) + raw + struct.pack("<IQIQ", 1, 32, 0, 0))
        stream.truncate(1024 * 1024 + 1)


QWEN_ROPE = {"freq_base": 10_000_000.0, "dimension_count": 64}
HEAD_LAYERS = ("eh_proj.weight", "enorm.weight", "hnorm.weight", "shared_head.norm.weight")


def head_tensors(index):
    # A prediction layer is a full decoder block that also carries nextn.*; the
    # companion itself holds no base block besides that one.
    return ([f"blk.{index}.nextn.{name}" for name in HEAD_LAYERS]
            + [f"blk.{index}.{name}" for name in ("attn_q.weight", "attn_k.weight", "ffn_gate.weight")])


def target_tensors(count):
    return [f"blk.{index}.attn_q.weight" for index in range(count)]


def prediction_head(path, architecture="qwen35moe", base_blocks=48, width=4096, vocab=None,
                    declared_blocks=None, extra_bytes=0):
    gguf(path, architecture=architecture, width=width, vocab=vocab, nextn=1,
         blocks=base_blocks + 1 if declared_blocks is None else declared_blocks,
         tensor_names=["token_embd.weight", "output.weight"] + head_tensors(base_blocks))
    if extra_bytes:
        with path.open("ab") as stream:
            stream.write(b"\0" * extra_bytes)


def target_model(path, architecture="qwen35moe", blocks=48, width=4096, vocab=None):
    gguf(path, architecture=architecture, blocks=blocks, width=width, vocab=vocab,
         tensor_names=target_tensors(blocks))


class CatalogTests(unittest.TestCase):
    def test_deepseek41_external_engram_is_a_shard_not_a_model(self):
        folder = self.root / "IQ1_S"
        model = folder / "DeepSeek-V4.1-Flash-1017-Coding-IQ1_S-200E.gguf"
        engram = folder / "DeepSeek-V4.1-Flash-1017-engram-IQ4_NL.gguf_file"
        gguf(model, architecture="deepseek41", tensor_names=["token_embd.weight"])
        gguf(engram, architecture="deepseek41", tensor_names=["per_layer_token_embd.weight"])
        preset = self.root / "models.ini"
        catalog.write_presets(self.root, preset)
        self.assertIn("shard = " + engram.as_posix(), preset.read_text())
        gguf(model, architecture="deepseek41", tensor_names=["token_embd.weight", "per_layer_token_embd.weight"])
        catalog.write_presets(self.root, preset)
        self.assertNotIn("shard = " + engram.as_posix(), preset.read_text())

    def test_network_model_loading_has_no_local_wall_clock_deadline(self):
        for value in (r"\\umbrel.local\Melow's Umbrel\Huggingface\hub\model.gguf",
                      "//umbrel.local/Melow's Umbrel/Huggingface/hub/model.gguf",
                      r"\\?\UNC\umbrel.local\share\model.gguf"):
            self.assertTrue(catalog.is_network_model_path(value))
            self.assertEqual(float("inf"), catalog.model_load_deadline({"path": value}))
        for value in (r"C:\Huggingface\hub\model.gguf", r"\\?\C:\Huggingface\hub\model.gguf", "/local/model.gguf"):
            self.assertFalse(catalog.is_network_model_path(value))
            with patch.object(catalog.time, "monotonic", return_value=5):
                self.assertEqual(285, catalog.model_load_deadline({"path": value}))

    def test_slow_local_load_continues_while_weights_are_read(self):
        # A 210 GB model from an HDD: far beyond the former 280 s, but every poll reads more weights.
        now = [0.0]
        faults = [0]
        watch = catalog.ModelLoadWatch({"path": r"E:\Huggingface\hub\model.gguf"}, progress=lambda: (faults[0], 0),
                                       clock=lambda: now[0])
        for _ in range(60):  # 60 minutes
            now[0] += 60
            faults[0] += 200_000
            self.assertFalse(watch.exceeded())

    def test_local_load_without_progress_fails_after_the_stall_period(self):
        now = [0.0]
        watch = catalog.ModelLoadWatch({"path": r"E:\Huggingface\hub\model.gguf"}, progress=lambda: (10, 4096),
                                       stall_seconds=600, clock=lambda: now[0])
        now[0] = 599
        self.assertFalse(watch.exceeded())
        now[0] = 600
        self.assertTrue(watch.exceeded())

    def test_small_background_noise_is_no_load_progress(self):
        now = [0.0]
        sample = [(0, 0)]
        watch = catalog.ModelLoadWatch({"path": r"C:\models\model.gguf"}, progress=lambda: sample[0],
                                       stall_seconds=600, clock=lambda: now[0])
        for step in range(1, 11):
            now[0] = step * 60.0
            sample[0] = (step * 10, step * 1024)  # router polling, not weight reading
        self.assertTrue(watch.exceeded())

    def test_without_job_accounting_the_former_local_ceiling_applies(self):
        with patch.object(catalog.time, "monotonic", return_value=5):
            watch = catalog.ModelLoadWatch({"path": r"C:\models\model.gguf"})
        with patch.object(catalog.time, "monotonic", return_value=284):
            self.assertFalse(watch.exceeded())
        with patch.object(catalog.time, "monotonic", return_value=285):
            self.assertTrue(watch.exceeded())
        network = catalog.ModelLoadWatch({"path": r"\\nas\share\model.gguf"}, progress=lambda: (0, 0))
        self.assertFalse(network.exceeded())

    def test_network_storage_tag_is_advertised_for_main_and_subagent_presets(self):
        gguf(self.root / "model.gguf")
        target = self.root / "models.ini"
        with patch.object(catalog, "is_network_model_path", return_value=True):
            catalog.write_presets(self.root, target, agent_instances=True)
        self.assertEqual(2, target.read_text().count("missum-model-storage:network"))

    def test_tokenizer_string_array_skips_use_buffered_reads_without_remote_seeks(self):
        class BufferedMetadata(io.BytesIO):
            def seek(self, *_):
                raise AssertionError("Short metadata values must not seek on SMB")

        text = [b"a", b"token with spaces", "Größe".encode()]
        payload = struct.pack("<IQ", 8, len(text)) + b"".join(struct.pack("<Q", len(value)) + value for value in text)
        stream = BufferedMetadata(payload)
        catalog.skip_value(stream, 9)
        self.assertEqual(len(payload), stream.tell())

    def test_mtp_prediction_weights_are_not_selectable_chat_models(self):
        gguf(self.root / "mtp-FutureModel-Q8_0.gguf", architecture="qwen35moe")
        gguf(self.root / "FutureModel-Q8_0.gguf", architecture="qwen35moe")
        models = catalog.discover_models(self.root)
        self.assertEqual(["FutureModel-Q8_0.gguf"], [model["path"].name for model in models])

    def test_huggingface_cache_parent_and_hub_keep_the_same_model_identity(self):
        cache = self.root / "Melow's models" / "Huggingface"
        hub = cache / "hub"
        model = hub / "models--example--Future-GGUF" / "snapshots" / "revision" / "future.gguf"
        gguf(model)
        gguf(cache / "datasets" / "irrelevant.gguf")
        gguf(cache / "xet" / "irrelevant.gguf")
        self.assertEqual(catalog.discover_models(hub), catalog.discover_models(cache))
        self.assertEqual(1, len(catalog.discover_models(cache)))
        state = self.root / "local-state"
        manager = catalog.GpuLoadManager(cache, state / "models.ini", state, 8081)
        self.assertEqual(cache.resolve(), manager.model_root)
        self.assertEqual(hub.resolve(), manager.root)

    def test_missing_model_root_is_reported_instead_of_an_empty_catalog(self):
        with self.assertRaises(FileNotFoundError):
            catalog.discover_models(self.root / "missing-share")

    def test_native_runtime_metadata_is_read_only_and_never_rescans_models(self):
        manager = SimpleNamespace(model_root=self.root, root=self.root / "hub")
        server = catalog.start_gpu_control(manager, "127.0.0.1", 0)
        try:
            address = "http://127.0.0.1:" + str(server.server_address[1])
            with patch.object(catalog, "discover_models", side_effect=AssertionError("No NAS scan allowed")):
                with urllib.request.urlopen(address + "/runtime", timeout=3) as response:
                    self.assertEqual({"modelRoot": str(self.root), "discoveryRoot": str(self.root / "hub")},
                                     json.load(response))
                with self.assertRaises(urllib.error.HTTPError) as unknown:
                    urllib.request.urlopen(address + "/unknown", timeout=3)
                self.assertEqual(404, unknown.exception.code)
                unknown.exception.close()
        finally:
            server.shutdown()
            server.server_close()

    def test_native_presets_use_exactly_the_single_slot_saved_by_session_cache(self):
        gguf(self.root / "model.gguf")
        target = self.root / "models.ini"
        catalog.write_presets(self.root, target)
        text = target.read_text()
        defaults = text.split("[*]", 1)[1].split("[", 1)[0]
        self.assertIn("parallel = 1", defaults)
        self.assertEqual(1, text.count("parallel ="))

    def test_deepseek_text_preset_loads_its_own_projector_and_advertises_vision(self):
        gguf(self.root / "deepseek" / "DeepSeek-Vision.gguf", architecture="deepseek4")
        gguf(self.root / "deepseek" / "mmproj-F16.gguf", architecture="clip")
        gguf(self.root / "text" / "qwen3.gguf")
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        deepseek = next(m for m in models if m["id"].startswith("coding/DeepSeek"))
        qwen = next(m for m in models if m["id"].startswith("coding/qwen3"))
        self.assertIn("projector", deepseek)
        self.assertNotIn("projector", qwen)
        block = target.read_text().split("[" + deepseek["id"] + "]")[1].split("\n[")[0]
        self.assertIn("missum-vision:projector", block)
        self.assertIn("mmproj = ", block)
        qwen_block = target.read_text().split("[" + qwen["id"] + "]")[1].split("\n[")[0]
        self.assertNotIn("mmproj = ", qwen_block)

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)

    def test_only_complete_local_text_models_are_listed(self):
        gguf(self.root / "snapshots" / "qwen.gguf")
        gguf(self.root / "mmproj-F16.gguf", architecture="clip")
        gguf(self.root / "Qwen3-ASR-Q8.gguf")
        gguf(self.root / "vocab.gguf", tensors=0)
        gguf(self.root / "bge-m3.gguf", architecture="bert")
        gguf(self.root / "adapter.gguf", model_type="adapter")
        (self.root / "download.gguf").write_bytes(b"GGUF")
        (self.root / "model.safetensors").write_bytes(b"not gguf")
        models = catalog.discover(self.root)
        self.assertEqual(len(models), 1)
        self.assertTrue(models[0][0].startswith("coding/qwen~"))

    def test_split_model_requires_every_shard_and_yields_one_entry(self):
        gguf(self.root / "qwen-00001-of-00003.gguf", tensors=0)
        gguf(self.root / "qwen-00002-of-00003.gguf")
        self.assertEqual(catalog.discover(self.root), [])
        gguf(self.root / "qwen-00003-of-00003.gguf")
        self.assertEqual(len(catalog.discover(self.root)), 1)

    def test_metadata_only_first_shard_can_end_exactly_at_eof(self):
        first = self.root / "deepseek-00001-of-00003.gguf"
        gguf(first, architecture="deepseek4", tensors=0, context=1048576)
        with first.open("r+b") as stream:
            _, _, _, count = struct.unpack("<4sIQQ", stream.read(24))
            for _ in range(count):
                catalog.read_string(stream)
                catalog.skip_value(stream, struct.unpack("<I", stream.read(4))[0])
            stream.truncate(stream.tell())
        gguf(self.root / "deepseek-00002-of-00003.gguf")
        self.assertEqual(catalog.discover_models(self.root), [])
        gguf(self.root / "deepseek-00003-of-00003.gguf")
        model, = catalog.discover_models(self.root)
        self.assertEqual(model["context"], 1048576)
        self.assertEqual(model["path"], first)
        self.assertIsNone(catalog.model_metadata(first))
        # Incomplete metadata must not be accepted as a metadata-only shard.
        with first.open("r+b") as stream:
            stream.truncate(first.stat().st_size - 1)
        self.assertEqual(catalog.discover_models(self.root), [])

    def test_duplicate_filenames_have_distinct_stable_ids(self):
        gguf(self.root / "one" / "model.gguf")
        gguf(self.root / "two" / "model.gguf")
        first = catalog.discover(self.root)
        self.assertEqual(len({entry[0] for entry in first}), 2)
        self.assertEqual(first, catalog.discover(self.root))

    def test_router_disables_sleep_without_changing_single_model_memory_fitting(self):
        binary = self.root / "Unsloth with spaces" / "llama-server.exe"
        preset = self.root / "Missum state" / "models.ini"
        command = catalog.runtime_command(binary, preset, "0.0.0.0", 8081, "2048", "auto")
        self.assertEqual(command[0], str(binary))
        self.assertEqual(command[command.index("--models-preset") + 1], str(preset))
        self.assertEqual(command[command.index("--sleep-idle-seconds") + 1], "-1")
        self.assertEqual(command.count("--sleep-idle-seconds"), 1)
        self.assertEqual(command[command.index("--models-max") + 1], "2")
        self.assertNotIn("--fit", command)  # CLI values override model-specific trial settings.
        self.assertNotIn("--n-gpu-layers", command)
        preset.parent.mkdir(parents=True, exist_ok=True)
        catalog.write_presets(self.root, preset)
        self.assertIn("fit = on\nfit-target = 2048", preset.read_text())
        self.assertIn("--no-models-autoload", command)

    def test_every_child_role_inherits_disabled_sleep_from_the_generated_preset(self):
        import configparser

        gguf(self.root / "Qwen.gguf")
        gguf(self.root / "mmproj-F16.gguf", architecture="clip")
        gguf(self.root / "bge-m3.gguf", architecture="bert", context=8192)
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        self.assertEqual({model["role"] for model in models}, {"general", "vision", "embedding"})
        presets = configparser.ConfigParser(default_section="*", interpolation=None)
        presets.read_string(target.read_text(encoding="utf-8").split("\n", 2)[2])
        self.assertEqual(set(presets.sections()), {model["id"] for model in models})
        for model in models:
            self.assertEqual(presets.getint(model["id"], "sleep-idle-seconds"), -1)

    def test_refresh_adds_and_removes_presets_without_touching_models(self):
        target = self.root / "models.ini"
        model = self.root / "qwen.gguf"
        catalog.write_presets(self.root, target)
        self.assertNotIn("[coding/", target.read_text())
        gguf(model)
        before = model.stat().st_mtime_ns
        catalog.write_presets(self.root, target)
        self.assertIn("[coding/", target.read_text())
        self.assertNotIn("hf-repo", target.read_text())
        self.assertEqual(before, model.stat().st_mtime_ns)
        model.unlink()
        catalog.write_presets(self.root, target)
        self.assertNotIn("[coding/", target.read_text())

    def test_periodic_refresh_reloads_the_router_only_when_presets_change(self):
        # A reload re-reads every GGUF (seconds on a USB hard disk), so unchanged presets never trigger one.
        target = self.root / "models.ini"

        class Manager:
            def __init__(self, root):
                self.root, self.reloads = root, []

            def refresh(self):
                return catalog.write_presets(self.root, target)

            def router(self, path, body=None, timeout=15):
                self.reloads.append(path)

        manager = Manager(self.root)
        self.assertTrue(catalog.refresh_catalog(manager, target))
        self.assertFalse(catalog.refresh_catalog(manager, target))
        gguf(self.root / "qwen.gguf")
        self.assertTrue(catalog.refresh_catalog(manager, target))
        self.assertFalse(catalog.refresh_catalog(manager, target))
        self.assertEqual(manager.reloads, ["v1/models?reload=1"] * 2)

    def test_embedding_uses_native_embedding_pooling_and_its_actual_context(self):
        gguf(self.root / "bge-m3-Q8.gguf", architecture="bert", context=8192, pooling=2)
        models = catalog.discover_models(self.root)
        self.assertEqual(len(models), 1)
        self.assertEqual(models[0]["role"], "embedding")
        self.assertEqual(models[0]["context"], 8192)
        self.assertEqual(models[0]["pooling"], "cls")
        target = self.root / "models.ini"
        catalog.write_presets(self.root, target)
        text = target.read_text()
        self.assertIn("embedding = true", text)
        self.assertIn("ctx-size = 8192", text)
        self.assertIn("pooling = cls", text)
        self.assertIn("ubatch-size = 8192", text)

    def test_vision_adds_projector_preset_without_changing_existing_coding_id(self):
        snapshot = self.root / "models--maker--qwen" / "snapshots" / ("1" * 40)
        model = snapshot / "Q4" / "Qwen-VL-Q4.gguf"
        gguf(model)
        original_id = catalog.discover(self.root)[0][0]
        gguf(snapshot / "mmproj-F16.gguf", architecture="clip")
        entries = catalog.discover_models(self.root)
        self.assertEqual([entry["role"] for entry in entries], ["general", "vision"])
        self.assertEqual(entries[0]["id"], original_id)
        target = self.root / "models.ini"
        catalog.write_presets(self.root, target)
        self.assertIn("mmproj = " + (snapshot / "mmproj-F16.gguf").as_posix(), target.read_text())

    def test_projectors_are_not_borrowed_from_another_snapshot_or_ambiguous_pair(self):
        snapshot = self.root / "models--maker--qwen" / "snapshots" / ("1" * 40)
        gguf(snapshot / "Qwen.gguf")
        gguf(snapshot.parent / ("2" * 40) / "mmproj-F16.gguf", architecture="clip")
        self.assertEqual(len(catalog.discover_models(self.root)), 1)
        gguf(snapshot / "mmproj-one.gguf", architecture="clip")
        gguf(snapshot / "mmproj-two.gguf", architecture="clip")
        self.assertEqual(len(catalog.discover_models(self.root)), 1)

    def test_projector_aliases_have_bounded_default_batches_without_changing_text_only_or_embedding(self):
        gguf(self.root / "vision" / "Gemma.gguf", architecture="gemma3")
        gguf(self.root / "vision" / "mmproj-F16.gguf", architecture="clip")
        gguf(self.root / "text" / "Qwen.gguf")
        gguf(self.root / "embedding" / "embedding.gguf", architecture="bert", context=8192)
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target, agent_instances=True)
        text = target.read_text()
        for model in models:
            with self.subTest(alias=model["id"]):
                block = text.split("[" + model["id"] + "]", 1)[1].split("\n[")[0]
                if model.get("projector"):
                    self.assertIn("batch-size = 512\nubatch-size = 512", block)
                elif model["role"] == "embedding":
                    self.assertIn("batch-size = 8192\nubatch-size = 8192", block)
                else:
                    self.assertNotIn("batch-size =", block)

    def test_resolved_projector_batch_is_bounded_without_mutating_supplied_policy(self):
        gguf(self.root / "vision" / "DeepSeek.gguf", architecture="deepseek4")
        gguf(self.root / "vision" / "mmproj-F16.gguf", architecture="clip")
        model = catalog.discover_models(self.root)[0]
        policy = dict(catalog.model_runtime_policy(model), batchSize=1024, ubatchSize=256)
        target = self.root / "models.ini"
        catalog.write_presets(self.root, target, resolved_policies={model["id"]: policy})
        block = target.read_text().split("[" + model["id"] + "]", 1)[1].split("\n[")[0]
        self.assertIn("batch-size = 256\nubatch-size = 256", block)
        self.assertEqual((policy["batchSize"], policy["ubatchSize"]), (1024, 256))

    def test_vision_batch_defaults_and_partial_profiles_never_grow_the_physical_batch(self):
        model = dict(role="general", projector=Path("mmproj.gguf"))
        for supplied, expected in (({}, 512), (dict(batchSize=128), 128), (dict(ubatchSize=256), 256),
                                   (dict(batchSize=1024, ubatchSize=256), 256),
                                   (dict(batchSize=1024, ubatchSize=1024), 1024)):
            with self.subTest(supplied=supplied):
                policy = catalog.vision_batch_policy(model, supplied)
                self.assertEqual(policy, dict(batchSize=expected, ubatchSize=expected))
                self.assertLessEqual(policy["ubatchSize"], supplied.get("ubatchSize", 512))

    def test_training_maximum_is_published_without_disabling_runtime_memory_fitting(self):
        snapshot = self.root / "models--maker--qwen" / "snapshots" / ("1" * 40)
        gguf(snapshot / "Qwen.gguf", context=262144)
        gguf(snapshot / "mmproj-F16.gguf", architecture="clip")
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        self.assertEqual([model["context"] for model in models], [262144, 262144])
        self.assertTrue(all(model["contextPolicy"] == "max-fit" for model in models))
        text = target.read_text()
        self.assertEqual(text.count("missum-context-train:262144,missum-context-policy:max-fit"), 2)
        self.assertEqual(text.count("ctx-size = 262144"), 2)  # Every model retains its own full metadata maximum.
        self.assertEqual(text.count("predict = -1"), 2)

    def test_experimental_qwen_yarn_uses_rope_metadata_without_a_model_name(self):
        gguf(self.root / "target.gguf", architecture="qwen35", context=262144, rope=QWEN_ROPE)
        gguf(self.root / "other.gguf", architecture="qwen35", context=262144,
             name="Qwen3.8-27B", rope=dict(QWEN_ROPE, **{"scaling.type": "linear", "scaling.factor": 2.0}))
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        model = next(m for m in models if m["path"].name == "target.gguf")
        other = next(m for m in models if m["path"].name == "other.gguf")
        self.assertEqual(model["experimentalContextMaximum"], 1048576)
        self.assertNotIn("experimentalContextMaximum", other)
        self.assertIn("missum-context-experimental-max:1048576", target.read_text())
        self.assertNotIn("rope-scaling =", target.read_text())
        for requested in (524288, 1000000, 1048576):
            policy = dict(catalog.model_runtime_policy(model), context=requested, contextMaximum=1048576,
                          experimentalRope="qwen38-yarn4")
            catalog.write_presets(self.root, target, resolved_policies={model["id"]: policy})
            block = target.read_text().split("[" + model["id"] + "]", 1)[1].split("\n[")[0]
            self.assertIn(f"ctx-size = {requested}", block)
            self.assertIn("rope-scaling = yarn\nrope-scale = 4\nyarn-orig-ctx = 262144", block)
        self.assertEqual(catalog.limit_context_policy(other, dict(context=1048576, contextMaximum=1048576,
                         experimentalRope="qwen38-yarn4"))["context"], 262144)

    def test_future_export_can_declare_an_exact_yarn_profile_in_gguf(self):
        for filename, factor, original in (("supported", 4.0, 262144), ("smaller", 2.0, 262144), ("wrong-base", 4.0, 131072)):
            gguf(self.root / (filename + ".gguf"), architecture="llama", context=262144,
                 rope={"scaling.type": "yarn", "scaling.factor": factor, "scaling.original_context_length": original})
        gguf(self.root / "only-context.gguf", architecture="llama", context=262144)
        gguf(self.root / "native-million.gguf", architecture="qwen35", context=1048576, rope=QWEN_ROPE)
        models = catalog.discover_models(self.root)
        self.assertEqual([("supported", 1048576)], [(m["path"].stem, m["experimentalContextMaximum"])
                         for m in models if "experimentalContextMaximum" in m])

    def test_qwen_q8_six_shards_offer_same_explicit_yarn_profile_as_q4(self):
        snapshots = self.root / "models--unsloth--Qwen3.8-Flash-Next-GGUF" / "snapshots"
        for revision, quant, count in (("q4-revision", "UD-Q4_K_XL", 4), ("q8-revision", "Q8_0", 6)):
            for index in range(1, count + 1):
                path = snapshots / revision / quant / f"Qwen3.8-Flash-Next-{quant}-{index:05d}-of-{count:05d}.gguf"
                gguf(path, architecture="qwen4exp", tensors=0 if index == 1 else 1,
                     context=262144, rope=QWEN_ROPE)
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        by_quant = {model["path"].parent.name: model for model in models}
        self.assertEqual(set(by_quant), {"UD-Q4_K_XL", "Q8_0"})
        self.assertNotEqual(by_quant["UD-Q4_K_XL"]["id"], by_quant["Q8_0"]["id"])
        q8 = by_quant["Q8_0"]
        self.assertTrue(q8["id"].startswith("coding/Qwen3.8-Flash-Next-Q8_0~"))
        self.assertEqual((q8["context"], q8["experimentalContextMaximum"]), (262144, 1048576))
        self.assertNotIn("rope-scaling =", target.read_text())
        policy = dict(catalog.model_runtime_policy(q8), context=1048576, contextMaximum=1048576,
                      experimentalRope="qwen38-yarn4")
        catalog.write_presets(self.root, target, resolved_policies={q8["id"]: policy})
        presets = target.read_text()
        block = presets.split("[" + q8["id"] + "]", 1)[1].split("\n[")[0]
        self.assertIn("missum-context-train:262144", block)
        self.assertIn("missum-context-experimental-max:1048576", block)
        self.assertIn("ctx-size = 1048576", block)
        self.assertIn("rope-scaling = yarn\nrope-scale = 4\nyarn-orig-ctx = 262144", block)
        q4_block = presets.split("[" + by_quant["UD-Q4_K_XL"]["id"] + "]", 1)[1].split("\n[")[0]
        self.assertNotIn("rope-scaling =", q4_block)

    def test_missing_or_invalid_context_is_not_replaced_by_an_invented_maximum(self):
        gguf(self.root / "unknown.gguf", context=None)
        gguf(self.root / "zero.gguf", context=0)
        gguf(self.root / "overflow.gguf", context=4294967295)
        self.assertEqual(catalog.discover_models(self.root), [])

    def test_embedding_context_follows_metadata_without_an_arbitrary_8192_cap(self):
        gguf(self.root / "embedding.gguf", architecture="nomic-bert", context=16384, pooling=1)
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        self.assertEqual(models[0]["context"], 16384)
        self.assertIn("ctx-size = 16384", target.read_text())

    def test_qwen_template_selects_its_declared_highest_effort_and_unlimited_thinking(self):
        template = "{% if enable_thinking %}{% if resolved_reasoning_effort not in ('xhigh', 'medium', 'low') %}{% endif %}{% endif %}"
        gguf(self.root / "Qwen3.8.gguf", architecture="qwen35", context=262144, template=template)
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        self.assertEqual(models[0]["reasoning"], {"enabled": True, "effort": "xhigh", "budget": -1,
                             "levels": ["none", "xhigh", "medium", "low"], "mode": "llama-native"})
        text = target.read_text()
        self.assertIn("reasoning = on\nreasoning-effort = xhigh", text)
        self.assertIn("reasoning-budget = -1", text)

    def test_template_off_word_is_published_once_as_none(self):
        # Qwen4 validates xhigh, high, low and off; off is its own "no reasoning" value.
        template = ("{%- set enable_thinking = enable_thinking | default(none) -%}"
                    "{%- if reasoning_effort is not none and reasoning_effort not in ('xhigh', 'high', 'low', 'off') -%}{%- endif -%}"
                    "{%- if enable_thinking is none -%}{%- elif enable_thinking -%}{%- else -%}{%- endif -%}")
        gguf(self.root / "Qwen4-35B-A3B.gguf", architecture="qwen4exp", context=262144, template=template)
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        self.assertEqual(["none", "xhigh", "high", "low"], models[0]["reasoning"]["levels"])
        self.assertEqual("off", models[0]["reasoning"]["disabled"])
        text = target.read_text()
        self.assertIn("missum-reasoning-levels:none|xhigh|high|low,missum-reasoning-default:xhigh,missum-reasoning-off:off", text)

    def test_future_model_exports_declared_levels_without_name_rules(self):
        gguf(self.root / "future.gguf", template="{% if reasoning_strength in ['low', 'high', 'custom_level'] %}{% endif %}")
        target = self.root / "models.ini"
        catalog.write_presets(self.root, target)
        text = target.read_text()
        self.assertIn("missum-reasoning-levels:low|high|custom_level", text)
        self.assertIn("missum-reasoning-default:high", text)

    def test_reasoning_dictionary_advertises_real_tiers_and_native_context_for_both_roles(self):
        template = """
            {%- set reasoning_effort = reasoning_effort | default('xhigh', true) -%}
            {%- set strengths = {'low': 8, 'medium': 32, 'high': 256, 'xhigh': 512} -%}
            {%- if not (reasoning_effort is string and reasoning_effort in strengths) -%}
            {{ raise_exception('Invalid reasoning effort') }}
            {%- endif -%}
            {{ 'Reasoning strength: ' ~ strengths[reasoning_effort] }}
        """
        gguf(self.root / "renamed.gguf", architecture="muse-spark", context=1048576, template=template)
        gguf(self.root / "mmproj-BF16.gguf", architecture="clip")
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target, managed_gpu=True)

        self.assertEqual({"general", "vision"}, {model["role"] for model in models})
        for model in models:
            self.assertEqual(1048576, model["context"])
            self.assertNotIn("experimentalContextMaximum", model)
            self.assertEqual(["low", "medium", "high", "xhigh"], model["reasoning"]["levels"])
            self.assertEqual("xhigh", model["reasoning"]["effort"])
        text = target.read_text()
        self.assertEqual(2, text.count("missum-context-train:1048576"))
        self.assertEqual(2, text.count("missum-reasoning-mode:llama-native,missum-reasoning-levels:low|medium|high|xhigh,missum-reasoning-default:xhigh"))
        self.assertEqual(2, text.count("reasoning-effort = xhigh"))

    def test_reasoning_dictionary_requires_a_static_map_used_by_the_template_input(self):
        declaration = "{% set strengths = {'low': 8, 'high': 32} %}"
        guard = "{% if reasoning_effort in strengths %}valid{% endif %}"
        for template in (
            declaration,
            declaration + "{# " + guard + " #}",
            "{% raw %}" + declaration + guard + "{% endraw %}",
            declaration + "{{ '" + guard + "' }}",
            declaration + "{% if message . reasoning_effort in strengths %}valid{% endif %}",
            "{% set strengths = config.strengths %}" + guard,
            declaration + "{% set strengths = config.strengths %}" + guard,
        ):
            with self.subTest(template=template):
                profile = catalog.reasoning_profile({"tokenizer.chat_template": template})
                self.assertEqual([], profile["levels"])

    def test_boolean_template_exposes_only_toggle_and_unknown_retains_auto(self):
        self.assertEqual(catalog.reasoning_profile({"tokenizer.chat_template": "{% if enable_thinking %}"})["levels"], ["none", "on"])
        self.assertEqual(catalog.reasoning_profile({"tokenizer.chat_template": "{{ messages }}"})["levels"], [])

    def test_standalone_thinking_template_exports_its_native_boolean_toggle(self):
        expected = {"enabled": True, "effort": None, "budget": -1,
                    "levels": ["none", "on"], "mode": "llama-thinking-toggle"}
        for template in (
            "{% if thinking %}enabled{% else %}disabled{% endif %}",
            "{%- if not thinking is defined -%}{% set thinking = false %}{% endif %}",
            "{% if other %}first{% elif thinking | default(false) %}second{% endif %}",
            "{% if (thinking) and tools %}enabled{% endif %}",
            "{# enable_thinking is only an example #}{% if thinking %}enabled{% endif %}",
        ):
            with self.subTest(template=template):
                self.assertEqual(expected, catalog.reasoning_profile({"tokenizer.chat_template": template}))

    def test_thinking_alias_keeps_the_existing_enable_thinking_transport(self):
        template = ("{% if not thinking is defined %}{% if enable_thinking is defined %}"
                    "{% set thinking = enable_thinking %}{% else %}{% set thinking = false %}"
                    "{% endif %}{% endif %}{% if thinking %}enabled{% endif %}")
        self.assertEqual("llama-toggle", catalog.reasoning_profile({"tokenizer.chat_template": template})["mode"])

    def test_thinking_control_names_in_comments_literals_raw_or_data_do_not_advertise_a_toggle(self):
        for template in (
            "{# {% if thinking %}{% if enable_thinking %} #}{{ messages }}",
            "{{ '{% if thinking %}' }}{{ messages }}",
            '{{ "{% if enable_thinking %}" }}{{ messages }}',
            "{% set example = '{% if thinking %}' %}{{ example }}",
            "{% if text == 'thinking' or text == 'enable_thinking' %}data{% endif %}",
            "{% raw %}{% if thinking %}{% if enable_thinking %}{% endraw %}{{ messages }}",
            "{%- raw -%}{% if thinking %}{%- endraw -%}{{ messages }}",
            "{% if message.thinking or message.enable_thinking %}data{% endif %}",
            "{% if message . thinking or message . enable_thinking %}data{% endif %}",
            "{% if message['thinking'] or message['enable_thinking'] %}data{% endif %}",
            "{% if thinking_state or is_thinking or enable_thinking_mode %}data{% endif %}",
            "{% if thinking() %}function{% endif %}",
        ):
            with self.subTest(template=template):
                profile = catalog.reasoning_profile({"tokenizer.chat_template": template})
                self.assertEqual("automatic", profile["mode"])
                self.assertEqual([], profile["levels"])
                self.assertIsNone(profile["enabled"])

    def test_quoted_jinja_delimiters_do_not_hide_a_later_real_thinking_control(self):
        template = "{{ '{% if enable_thinking %} }}' }}{% if thinking %}enabled{% endif %}"
        self.assertEqual("llama-thinking-toggle", catalog.reasoning_profile({"tokenizer.chat_template": template})["mode"])

    def test_standalone_thinking_preset_defaults_to_on_without_an_invented_effort(self):
        gguf(self.root / "future-thinking.gguf",
             template="{% if thinking %}enabled{% else %}disabled{% endif %}")
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        self.assertEqual("llama-thinking-toggle", models[0]["reasoning"]["mode"])
        text = target.read_text()
        self.assertIn("missum-reasoning-mode:llama-thinking-toggle", text)
        self.assertIn("missum-reasoning-levels:none|on", text)
        self.assertIn("missum-reasoning-default:on", text)
        self.assertIn("reasoning = on", text)
        self.assertIn("reasoning-budget = -1", text)
        self.assertNotIn("reasoning-effort =", text)

    def test_gpt_oss_high_and_instruct_without_reasoning_are_distinct(self):
        gguf(self.root / "gpt.gguf", architecture="gpt-oss", context=131072, template="{{ reasoning_effort|default('medium') }}")
        gguf(self.root / "QwenVL-Instruct.gguf", architecture="qwen3vlmoe", context=262144, template="{{ messages }}")
        target = self.root / "models.ini"
        models = catalog.write_presets(self.root, target)
        by_name = {model["path"].name: model for model in models}
        self.assertEqual(by_name["gpt.gguf"]["reasoning"]["effort"], "high")
        self.assertIsNone(by_name["QwenVL-Instruct.gguf"]["reasoning"]["enabled"])
        self.assertIsNone(by_name["QwenVL-Instruct.gguf"]["reasoning"]["effort"])
        self.assertIn("reasoning = auto", target.read_text())

    def test_inherited_context_and_thinking_caps_cannot_override_highest_policy(self):
        source = {"PATH": "preserved", "LLAMA_ARG_CTX_SIZE": "4096", "LLAMA_ARG_THINK_BUDGET": "32",
                  "LLAMA_ARG_FIT_CTX": "262144", "LLAMA_ARG_REASONING_EFFORT": "low",
                  "LLAMA_ARG_CHAT_TEMPLATE_KWARGS": '{"enable_thinking":false}'}
        result = catalog.runtime_environment(source, self.root)
        self.assertEqual(result["PATH"], "preserved")
        self.assertEqual(result["HF_HUB_OFFLINE"], "1")
        self.assertFalse(any(key.startswith("LLAMA_ARG_") for key in result))
        self.assertEqual(source["LLAMA_ARG_CTX_SIZE"], "4096")


class MtpPairingTests(unittest.TestCase):
    """Prediction companions pair by tensor layout, wherever they are stored."""

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.snapshot = self.root / "models--org--Demo-GGUF" / "snapshots" / "revision"

    def listed(self):
        return catalog.discover_models(self.root)

    def test_companion_without_own_base_layers_pairs_with_its_target(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        prediction_head(self.snapshot / "mtp-Demo-Q8_0.gguf")
        models = self.listed()
        self.assertEqual(["Demo-Q4_K_XL.gguf"], [model["path"].name for model in models])
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(models[0]["mtp"]).name)

    def test_companion_declaring_only_its_own_layer_is_still_recognised(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        prediction_head(self.snapshot / "mtp-Demo-Q8_0.gguf", declared_blocks=1)
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(self.listed()[0]["mtp"]).name)

    def test_companion_declaring_no_prediction_layer_at_all_is_still_recognised(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        gguf(self.snapshot / "mtp-Demo-Q8_0.gguf", architecture="qwen35moe", blocks=49, width=4096,
             tensor_names=["token_embd.weight"] + head_tensors(48))
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(self.listed()[0]["mtp"]).name)

    def test_head_borrowing_the_target_embedding_is_not_paired(self):
        # unsloth "shared-" heads lack token_embd; the official build rejects them at load.
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        gguf(self.snapshot / "MTP" / "mtp-Demo-shared-Q8_0.gguf", architecture="qwen35moe", blocks=49, width=4096,
             tensor_names=head_tensors(48))
        self.assertNotIn("mtp", self.listed()[0])
        prediction_head(self.snapshot / "MTP" / "mtp-Demo-Q8_0.gguf", extra_bytes=8 * 1024 * 1024)
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(self.listed()[0]["mtp"]).name)

    def test_companion_in_a_dedicated_mtp_folder_pairs_with_the_snapshot_target(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        prediction_head(self.snapshot / "MTP" / "mtp-Demo-Q8_0.gguf")
        models = self.listed()
        self.assertEqual(["Demo-Q4_K_XL.gguf"], [model["path"].name for model in models])
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(models[0]["mtp"]).name)

    def test_companion_in_a_quantization_folder_pairs_with_the_snapshot_target(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        prediction_head(self.snapshot / "UD-Q4_K_XL" / "mtp-Demo-Q8_0.gguf")
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(self.listed()[0]["mtp"]).name)

    def test_companion_pairs_in_a_flat_tree_without_a_snapshots_level(self):
        repository = self.root / "models--org--Demo-GGUF"
        target_model(repository / "Demo-Q4_K_XL.gguf")
        prediction_head(repository / "MTP" / "mtp-Demo-Q8_0.gguf")
        models = self.listed()
        self.assertEqual(["Demo-Q4_K_XL.gguf"], [model["path"].name for model in models])
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(models[0]["mtp"]).name)

    def test_sharded_target_pairs_with_a_companion(self):
        gguf(self.snapshot / "Demo-UD-Q4_K_XL-00001-of-00002.gguf", architecture="qwen35moe", tensors=0,
             blocks=48, width=4096)
        gguf(self.snapshot / "Demo-UD-Q4_K_XL-00002-of-00002.gguf", architecture="qwen35moe",
             tensor_names=["blk.47.attn_q.weight"])
        prediction_head(self.snapshot / "mtp-Demo-Q8_0.gguf")
        models = self.listed()
        self.assertEqual(["Demo-UD-Q4_K_XL-00001-of-00002.gguf"], [model["path"].name for model in models])
        self.assertEqual("mtp-Demo-Q8_0.gguf", Path(models[0]["mtp"]).name)

    def test_shared_companion_variant_pairs_and_the_smallest_variant_wins(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        prediction_head(self.snapshot / "MTP" / "mtp-Demo-Q8_0.gguf", extra_bytes=8 * 1024 * 1024)
        prediction_head(self.snapshot / "MTP" / "mtp-Demo-Q4_K_M.gguf", extra_bytes=1024 * 1024)
        prediction_head(self.snapshot / "MTP" / "mtp-Demo-shared-Q4_K_M.gguf", extra_bytes=2 * 1024 * 1024)
        models = self.listed()
        self.assertEqual("mtp-Demo-Q4_K_M.gguf", Path(models[0]["mtp"]).name)
        self.assertEqual(["mtp-Demo-shared-Q4_K_M.gguf", "mtp-Demo-Q8_0.gguf"],
                         [Path(group[0]).name for group in models[0]["mtp_alternatives"]])

    def test_model_carrying_its_own_head_is_embedded_and_seeks_no_companion(self):
        gguf(self.snapshot / "Demo-Full-Q8_0.gguf", architecture="qwen35moe", blocks=49, nextn=1, width=4096,
             tensor_names=target_tensors(48) + head_tensors(48))
        models = self.listed()
        self.assertTrue(models[0]["mtp_embedded"])
        self.assertNotIn("mtp", models[0])

    def test_marked_companion_carrying_a_base_stack_is_never_a_chat_model(self):
        gguf(self.snapshot / "mtp-Demo-Shared-Q8_0.gguf", architecture="qwen35moe", blocks=49, nextn=1,
             width=4096, tensor_names=["token_embd.weight"] + target_tensors(48) + head_tensors(48))
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        models = self.listed()
        self.assertEqual(["Demo-Q4_K_XL.gguf"], [model["path"].name for model in models])
        self.assertEqual("mtp-Demo-Shared-Q8_0.gguf", Path(models[0]["mtp"]).name)

    def test_companion_of_a_foreign_architecture_is_not_paired(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        prediction_head(self.snapshot / "mtp-Demo-Q8_0.gguf", architecture="qwen3")
        self.assertNotIn("mtp", self.listed()[0])

    def test_companion_with_a_different_embedding_width_is_not_paired(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf", width=4096)
        prediction_head(self.snapshot / "mtp-Demo-Q8_0.gguf", width=2048)
        self.assertNotIn("mtp", self.listed()[0])

    def test_companion_with_a_different_vocabulary_is_not_paired(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf", vocab=151_936)
        prediction_head(self.snapshot / "mtp-Demo-Q8_0.gguf", vocab=100_000)
        self.assertNotIn("mtp", self.listed()[0])

    def test_declared_prediction_layer_without_a_projection_tensor_is_not_a_predictor(self):
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        gguf(self.snapshot / "mtp-Demo-Q8_0.gguf", architecture="qwen35moe", blocks=49, nextn=1, width=4096,
             tensor_names=["blk.48.attn_q.weight", "token_embd.weight"])
        models = self.listed()
        self.assertEqual(["Demo-Q4_K_XL.gguf"], [model["path"].name for model in models])
        self.assertNotIn("mtp", models[0])

    def test_companion_is_not_paired_across_snapshots(self):
        other = self.root / "models--org--Demo-GGUF" / "snapshots" / "other-revision"
        target_model(self.snapshot / "Demo-Q4_K_XL.gguf")
        prediction_head(other / "mtp-Demo-Q8_0.gguf")
        self.assertNotIn("mtp", self.listed()[0])


if __name__ == "__main__":
    unittest.main()
