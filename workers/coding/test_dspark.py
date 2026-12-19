import configparser
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from test_catalog import catalog, gguf, head_tensors, target_tensors
import kv_measurements

UNSLOTH_HELP = ("--spec-type none,draft-simple,draft-eagle3,draft-mtp,draft-dflash,draft-dspark\n"
                "--spec-draft-model, -md FNAME\n--spec-draft-n-max N\n--spec-draft-cpu-moe, -cmoed\n")
OFFICIAL_HELP = "--spec-type none,draft-simple,draft-eagle3,draft-mtp\n--spec-draft-model FNAME\n--spec-draft-n-max N\n"


class DSparkTests(unittest.TestCase):
    """DeepSeek-V4.1 ships a DSpark draft (architecture dflash) next to its quantizations; Missum pairs it natively."""

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.snapshot = self.root / "hub" / "models--unsloth--DeepSeek-V4.1-Flash-1017-GGUF" / "snapshots" / "abc"
        self.target = self.snapshot / "UD-IQ3_S" / "DeepSeek-V4.1-Flash-1017-UD-IQ3_S.gguf"
        gguf(self.target, architecture="deepseek41", blocks=40, width=5120, name="DeepSeek V4.1 Flash 1017",
             tensor_names=["token_embd.weight"] + [f"blk.{index}.attn_q.weight" for index in range(40)])
        self.draft = self.snapshot / "dspark-DeepSeek-V4.1-Flash-1017-Q8_0.gguf"
        gguf(self.draft, architecture="dflash", blocks=3, width=5120, name="DeepSeek V4.1 Flash 1017",
             tensor_names=["blk.0.attn_q.weight", "blk.1.attn_q.weight", "blk.2.attn_q.weight"])

    def models(self):
        return catalog.discover_models(self.root)

    def test_the_dspark_draft_is_paired_and_never_listed_as_a_model(self):
        models = self.models()
        self.assertTrue(all("dspark" not in str(model["path"]) for model in models))
        coding = next(model for model in models if model["id"].startswith("coding/DeepSeek"))
        self.assertEqual(self.draft, coding["mtp"])
        self.assertEqual("draft-dspark", coding["mtpSpecType"])

    def test_a_draft_is_paired_when_only_the_spelling_of_the_name_differs(self):
        gguf(self.target, architecture="deepseek41", blocks=40, width=5120, name="DeepSeek-V4.1-Flash-1017",
             tensor_names=["token_embd.weight"] + [f"blk.{index}.attn_q.weight" for index in range(40)])
        coding = next(model for model in self.models() if model["id"].startswith("coding/"))
        self.assertEqual(self.draft, coding["mtp"])

    def test_a_draft_of_another_width_or_name_is_not_paired(self):
        gguf(self.draft, architecture="dflash", blocks=3, width=4096, name="DeepSeek V4.1 Flash 1017",
             tensor_names=["blk.0.attn_q.weight"])
        self.assertNotIn("mtp", next(model for model in self.models() if model["id"].startswith("coding/")))
        gguf(self.draft, architecture="dflash", blocks=3, width=5120, name="Other Model",
             tensor_names=["blk.0.attn_q.weight"])
        self.assertNotIn("mtp", next(model for model in self.models() if model["id"].startswith("coding/")))

    def test_only_a_build_with_draft_dspark_loads_it(self):
        model = next(model for model in self.models() if model["id"].startswith("coding/"))
        binary = self.root / "llama-server.exe"
        with patch.object(catalog, "native_server_help", return_value=UNSLOTH_HELP):
            catalog._MTP_CAPABILITY.clear()
            options = catalog.mtp_load_options(model, binary=binary)
        self.assertEqual("external", options["mtpMode"])
        self.assertEqual("draft-dspark", options["specType"])
        self.assertEqual(self.draft.as_posix(), options["mtpPath"])
        with patch.object(catalog, "native_server_help", return_value=OFFICIAL_HELP):
            catalog._MTP_CAPABILITY.clear()
            self.assertEqual({}, catalog.mtp_load_options(model, binary=binary))
        catalog._MTP_CAPABILITY.clear()

    def test_the_preset_names_the_dspark_type_and_keeps_moe_draft_experts_in_ram(self):
        model = next(model for model in self.models() if model["id"].startswith("coding/"))
        policy = dict(catalog.model_runtime_policy(model, None, split_mode="layer"), fit="on", mtpMode="external",
                      mtpPath=self.draft.as_posix(), mtpShards=[self.draft.as_posix()], specType="draft-dspark", draftCpuMoe=True)
        preset = self.root / "models.ini"
        catalog.write_presets(self.root, preset, resolved_policies={model["id"]: policy})
        presets = configparser.ConfigParser(interpolation=None)
        presets.read_string("[preset-header]\n" + preset.read_text(encoding="utf-8"))
        block = dict(presets[model["id"]])
        self.assertEqual("draft-dspark", block["spec-type"])
        self.assertEqual(self.draft.as_posix(), block["spec-draft-model"])
        self.assertEqual("true", block["spec-draft-cpu-moe"])

    def switch_manager(self, loaded=()):
        binary = self.root / "bin" / "llama-server.exe"
        binary.parent.mkdir(exist_ok=True)
        binary.touch()
        manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081, binary=binary)
        state, calls = {"loaded": set(loaded)}, []

        def router(path, body=None, **_):
            calls.append((path, body))
            if path == "models/unload":
                state["loaded"].discard(body["model"])
                return {}
            if path.startswith("v1/models"):
                return {"data": [{"id": item, "status": {"value": "loaded"}} for item in sorted(state["loaded"])]}
            if path.startswith("slots"):
                return []
            raise AssertionError(path)

        manager.router = router
        manager.sessions.save = lambda *_: None
        manager.sessions._slots = lambda *_: []
        return manager, state, calls

    def test_the_model_switch_turns_the_dspark_draft_off_and_on_again(self):
        with patch.object(catalog, "native_server_help", return_value=UNSLOTH_HELP):
            catalog._MTP_CAPABILITY.clear()
            manager, state, calls = self.switch_manager()
            model = next(item for item in manager.refresh() if item["id"].startswith("coding/"))
            state["loaded"].add(model["id"])
            self.assertIn("missum-mtp:on", manager.preset.read_text())
            self.assertEqual("external", catalog.mtp_load_options(model, binary=manager.binary)["mtpMode"])

            result = manager.set_mtp(model["id"], False)
            self.assertEqual((True, True), (result["changed"], result["unloaded"]))
            self.assertIn(("models/unload", {"model": model["id"]}), calls)
            disabled = next(item for item in manager.refresh() if item["id"] == model["id"])
            self.assertEqual({}, catalog.mtp_load_options(disabled, binary=manager.binary))
            self.assertEqual([], catalog.mtp_linked_paths(disabled))
            preset = manager.preset.read_text()
            self.assertIn("missum-mtp:off", preset)
            self.assertNotIn("missum-mtp:on", preset)
            self.assertFalse(manager.set_mtp(model["id"], False)["changed"])
            # Neither the preset of a plain catalog nor a load policy names the draft while it is off.
            plain = self.root / "plain.ini"
            catalog.write_presets(self.root, plain, binary=manager.binary)
            self.assertIn("spec-draft-model = " + self.draft.as_posix(), plain.read_text())
            catalog.write_presets(self.root, plain, binary=manager.binary, mtp_disabled={model["id"]})
            self.assertNotIn("spec-", plain.read_text())
            self.assertNotIn(self.draft.name, plain.read_text())
            policy, _ = manager._load_policy(disabled, None, None, disabled["context"], False, model["id"],
                                             catalog.mtp_load_options(disabled, binary=manager.binary), True, None, [])
            self.assertNotIn("mtpMode", policy)
            self.assertEqual(catalog.model_file_bytes(disabled), self.target.stat().st_size)

            # The choice survives a supervisor restart.
            restarted, _, _ = self.switch_manager()
            self.assertEqual({model["id"]}, restarted.mtp_disabled)
            self.assertFalse(restarted.set_mtp(model["id"], True)["unloaded"])
            enabled = next(item for item in restarted.refresh() if item["id"] == model["id"])
            self.assertEqual("draft-dspark", catalog.mtp_load_options(enabled, binary=restarted.binary)["specType"])
            self.assertIn("missum-mtp:on", restarted.preset.read_text())

    def test_the_model_switch_covers_an_embedded_qwen_head_and_rejects_models_without_one(self):
        gguf(self.snapshot / "Demo-Full-Q8_0.gguf", architecture="qwen35moe", blocks=49, nextn=1, width=4096,
             tensor_names=target_tensors(48) + head_tensors(48))
        gguf(self.snapshot / "Plain.gguf", architecture="qwen3")
        manager, _, _ = self.switch_manager()
        models = manager.refresh()
        embedded = next(item for item in models if item.get("mtp_embedded"))
        plain = next(item for item in models if item["path"].name == "Plain.gguf")
        self.assertEqual({"mtpMode": "embedded"}, catalog.mtp_load_options(embedded))
        manager.set_mtp(embedded["id"], False)
        embedded = next(item for item in manager.refresh() if item["id"] == embedded["id"])
        self.assertEqual({}, catalog.mtp_load_options(embedded))
        block = manager.preset.read_text().split("[" + plain["id"] + "]", 1)[1].split("\n[")[0]
        self.assertNotIn("missum-mtp", block)
        for invalid in ((plain["id"], False), (embedded["id"], "off"), ("coding/missing", True)):
            with self.assertRaises(ValueError):
                manager.set_mtp(*invalid)


class KvMeasurementTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.state = Path(temporary.name)

    def test_the_longest_snapshot_of_a_build_is_its_measurement(self):
        store = kv_measurements.KvMeasurements(self.state, "unsloth/llama-server.exe", ["unsloth"])
        store.observe("deepseek41", 4096, 10_000_000)       # too short: checkpoints would dominate
        self.assertIsNone(store.bytes_per_token("deepseek41"))
        store.observe("deepseek41", 38_593, 77_959_476)
        store.observe("deepseek41", 20_000, 90_000_000)     # shorter snapshots never replace a longer one
        self.assertEqual(2020.0, store.bytes_per_token("deepseek41"))
        self.assertEqual(int(258_560 * 2020.0 * 1.25) + 128 * 1024**2, store.session_bytes("deepseek41", 258_560))

    def test_measurements_belong_to_their_build(self):
        kv_measurements.KvMeasurements(self.state, "official/llama-server.exe", ["official"]).observe("deepseek41", 40_000, 1_840_000_000)
        unsloth = kv_measurements.KvMeasurements(self.state, "unsloth/llama-server.exe", ["unsloth"])
        self.assertIsNone(unsloth.bytes_per_token("deepseek41"))
        stored = json.loads((self.state / "kv-measurements.json").read_text(encoding="utf-8"))
        self.assertEqual(unsloth.key, stored["currentRuntime"])
        self.assertEqual(2, len(stored["runtimes"]))


if __name__ == "__main__":
    unittest.main()
