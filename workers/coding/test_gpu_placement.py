import importlib.util
import json
import copy
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from test_catalog import gguf

spec = importlib.util.spec_from_file_location("gpu_catalog", Path(__file__).with_name("catalog.py"))
catalog = importlib.util.module_from_spec(spec)
spec.loader.exec_module(catalog)


class GpuPlacementTests(unittest.TestCase):
    def test_context_above_the_model_maximum_is_rejected(self):
        path = self.root / "Qwen3.8-27B-UD-Q8_K_XL.gguf"
        gguf(path, architecture="qwen35", context=262144)
        self.model = next(m for m in catalog.discover_models(self.root) if m["path"] == path)
        manager, _, _ = self.successful_manager()
        with patch.object(catalog, "gpu_inventory", return_value=[]):
            for invalid in (262145, 1048576, True):
                with self.assertRaises(ValueError):
                    manager.load(self.model["id"], invalid)
            manager.load(self.model["id"], 262144)
        self.assertEqual(manager.policies[self.model["id"]]["context"], 262144)
        self.assertNotIn("rope-scaling", manager.preset.read_text())

    def test_explicit_context_keeps_both_gpu_fitting_and_reuses_padded_allocation(self):
        manager, state, calls = self.successful_manager()
        with patch.object(catalog, "gpu_inventory", return_value=[]):
            manager.load(self.model["id"], 8192)
            policy = manager.policies[self.model["id"]]
            self.assertEqual(policy["context"], 8192)
            self.assertEqual(policy["fitContext"], 8192)
            self.assertEqual(policy["gpuLayers"], "auto")
            self.assertEqual(policy["split"], "layer")
            self.assertEqual(policy["contextMaximum"], 32768)
            fingerprint = manager.session_fingerprint(self.model["id"])
            self.assertTrue(manager.load(self.model["id"], 8192)["reused"])
            self.assertEqual(fingerprint, manager.session_fingerprint(self.model["id"]))
            self.assertEqual(1, sum(path == "models/load" for path, _ in calls))
            self.assertIn("fit-ctx = 8192", manager.preset.read_text())
            for invalid in (1000, 32769, True, "8192"):
                with self.assertRaises(ValueError):
                    manager.load(self.model["id"], invalid)

    def test_unknown_future_model_uses_its_own_maximum_in_every_loading_policy(self):
        model = dict(context=2_000_000, role="general")
        for placement in (None, "CUDA0"):
            policy = catalog.model_runtime_policy(model, placement)
            self.assertEqual(policy["context"], 2_000_000)
            self.assertEqual(policy["contextMaximum"], 2_000_000)
        with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": "1048576"}):
            self.assertEqual(catalog.model_runtime_policy(model, split_mode="tensor")["context"], 1_048_576)
        measured = catalog.measured_model_policy(model, dict(split="layer", id="test-profile"), "2048")
        self.assertEqual(measured["context"], 2_000_000)
        self.assertEqual(catalog.model_runtime_policy(dict(model, context=8192))["context"], 8192)

    def test_resident_legacy_context_keeps_frozen_policy_until_a_new_load(self):
        model = dict(context=1_048_576, role="general")
        legacy = dict(catalog.model_runtime_policy(model), context=258_000,
                      contextMaximum=258_000, contextPolicy="application-limit")
        self.assertEqual(catalog.limit_context_policy(model, legacy), legacy)
        self.assertEqual(catalog.model_runtime_policy(model)["context"], 1_048_576)

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        gguf(self.root / "Qwen3.8-27B.gguf")
        self.model = catalog.discover_models(self.root)[0]
        self.gpus = [{"index": 0, "device": "CUDA0", "free": 48 * 1024**3},
                     {"index": 1, "device": "CUDA1", "free": 40 * 1024**3}]

    def test_primary_uses_physical_gpu_zero_and_respects_actual_free_memory(self):
        self.assertEqual(catalog.choose_single_gpu(self.model, self.gpus), "CUDA0")
        self.gpus[0]["free"] = 0
        self.assertIsNone(catalog.choose_single_gpu(self.model, self.gpus))

    def test_tables_kept_in_host_memory_do_not_push_a_model_off_gpu_zero(self):
        # Qwen4-35B-A3B Q8: 59 GiB of files, 20 GiB of them a lookup table that never reaches a GPU.
        gib = 1024**3
        with patch.object(catalog, "model_file_bytes", return_value=59 * gib), \
                patch.object(catalog, "model_lazy_bytes", return_value=20 * gib):
            self.assertEqual(catalog.choose_single_gpu(self.model, self.gpus), "CUDA0")
            self.gpus[0]["free"] = 41 * gib
            self.assertEqual(catalog.choose_single_gpu(self.model, self.gpus), "CUDA0")
            self.gpus[0]["free"] -= 1
            self.assertIsNone(catalog.choose_single_gpu(self.model, self.gpus))

    def test_other_models_choose_most_free_memory(self):
        self.model["id"] = "coding/new-future-model"
        self.assertEqual(catalog.choose_single_gpu(self.model, self.gpus), "CUDA0")

    def test_shard_sizes_include_every_file(self):
        first = self.root / "large-00001-of-00002.gguf"
        second = self.root / "large-00002-of-00002.gguf"
        first.write_bytes(b"1" * 100)
        second.write_bytes(b"2" * 200)
        self.assertEqual(catalog.model_file_bytes({"path": first}), 300)

    def scenario(self, error):
        manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081)
        attempts = []
        def router(path, body=None):
            if path == "models/load":
                attempts.append(manager.placements[self.model["id"]])
                if len(attempts) == 1:
                    (self.root / "llama.stderr.log").write_text(error)
                return {}
            if path.startswith("v1/models"):
                failed = len(attempts) == 1
                return {"data": [{"id": self.model["id"], "status": {
                    "value": "unloaded" if len(attempts) < 2 else "loaded", "failed": failed}}]}
            raise AssertionError(path)
        manager.router = router
        return manager, attempts

    def test_allocation_failure_retries_once_with_multi_gpu_and_preserves_full_single_context(self):
        manager, attempts = self.scenario("CUDA error: out of memory")
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus):
            result = manager.load(self.model["id"])
        self.assertTrue(result["fallback"])
        self.assertEqual(attempts, ["CUDA0", None])
        block = manager.preset.read_text().split("[" + self.model["id"] + "]")[1].split("\n[")[0]
        self.assertNotIn("device =", block)
        self.assertIn("ctx-size = 32768", block)
        self.assertIn('"outcome": "failed"', (self.root / "gpu-placement.jsonl").read_text())

    def test_non_memory_failure_does_not_repeat(self):
        manager, attempts = self.scenario("invalid model tensor")
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus):
            with self.assertRaises(RuntimeError):
                manager.load(self.model["id"])
        self.assertEqual(attempts, ["CUDA0"])
        text = manager.preset.read_text()
        self.assertIn("device = CUDA0", text)
        self.assertIn("split-mode = none", text)
        self.assertIn("fit = off", text)
        self.assertIn("ctx-size = 32768", text)
        manager.refresh()
        self.assertEqual(text, manager.preset.read_text())

    def test_load_stops_and_unloads_when_the_requesting_run_is_gone(self):
        # The run that asked for the model was cancelled or switched models: nobody waits
        # for it, so the half-loaded instance goes instead of blocking the next model.
        manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081)
        calls, polls = [], []

        def router(path, body=None):
            calls.append((path, body))
            if path in ("models/load", "models/unload"):
                return {}
            if path.startswith("v1/models"):
                if any(call == "models/load" for call, _ in calls):
                    polls.append(path)
                return {"data": [{"id": self.model["id"], "status": {
                    "value": "loading" if any(call == "models/load" for call, _ in calls) else "unloaded"}}]}
            raise AssertionError(path)
        manager.router = router
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(catalog.time, "sleep"):
            with self.assertRaises(catalog.PreparationCancelledError):
                manager.load(self.model["id"], cancelled=lambda: len(polls) >= 3)
        self.assertEqual(1, sum(path == "models/load" for path, _ in calls))
        self.assertIn(("models/unload", {"model": self.model["id"]}), calls)
        self.assertIn('"outcome": "cancelled"', (self.root / "gpu-placement.jsonl").read_text())

    def test_failed_load_is_not_retried_when_the_requesting_run_is_gone(self):
        # An allocation failure normally retries with other placement settings; not for nobody.
        manager, attempts = self.scenario("CUDA error: out of memory")
        checks = []

        def cancelled():
            # Present for the first attempt and its load; gone when the failure would be retried.
            checks.append(1)
            return len(checks) > 2
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus):
            with self.assertRaises(catalog.PreparationCancelledError):
                manager.load(self.model["id"], cancelled=cancelled)
        self.assertEqual(attempts, ["CUDA0"])

    def test_gpu_enumeration_uses_pci_order_without_changing_physical_preference(self):
        with patch.object(catalog.subprocess, "run", return_value=type("Result", (), {"stdout": "0, 0000:80:00.0, 10000\n1, 0000:20:00.0, 20000\n"})()):
            devices = catalog.gpu_inventory()
        self.assertEqual(devices[0]["index"], 1)
        self.assertEqual(devices[0]["device"], "CUDA0")

    def successful_manager(self):
        manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081)
        state, calls = {"loaded": False, "replicas": set()}, []

        def router(path, body=None):
            calls.append((path, body))
            if path == "models/load":
                if body["model"] == self.model["id"]:
                    state["loaded"] = True
                else:
                    state["replicas"].add(body["model"])
                return {}
            if path.startswith("v1/models"):
                return {"data": [{"id": self.model["id"], "status": {
                    "value": "loaded" if state["loaded"] else "unloaded"}}]
                    + [{"id": model, "status": {"value": "loaded"}} for model in state["replicas"]]}
            if path.startswith("props?"):
                return {"default_generation_settings": {"n_ctx": self.model["context"]}}
            raise AssertionError(path)

        manager.router = router
        return manager, state, calls

    def test_active_multi_gpu_policy_and_cache_identity_ignore_environment_changes(self):
        manager, _, calls = self.successful_manager()
        with patch.object(catalog, "gpu_inventory", return_value=[]), patch.dict(
                catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "row"}):
            manager.load(self.model["id"])
            preset = manager.preset.read_text()
            fingerprint = manager.session_fingerprint(self.model["id"])
            policy = dict(manager.policies[self.model["id"]])
            self.assertEqual(fingerprint["split"], "row")
            with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "tensor",
                                                "MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": "invalid"}):
                manager.refresh()
                self.assertEqual(preset, manager.preset.read_text())
                self.assertEqual(fingerprint, manager.session_fingerprint(self.model["id"]))
                self.assertTrue(manager.load(self.model["id"])["reused"])
        self.assertEqual(1, sum(path == "models/load" for path, _ in calls))
        events = [json.loads(line) for line in (self.root / "gpu-placement.jsonl").read_text().splitlines()]
        self.assertEqual(["loading", "loaded"], [event["outcome"] for event in events])
        self.assertTrue(all(event["settings"] == policy for event in events))

    def test_next_actual_load_resolves_new_policy_and_changes_cache_identity(self):
        manager, state, _ = self.successful_manager()
        with patch.object(catalog, "gpu_inventory", return_value=[]):
            with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "layer"}):
                manager.load(self.model["id"])
                first = manager.session_fingerprint(self.model["id"])
            state["loaded"] = False
            with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "row"}):
                manager.load(self.model["id"])
                second = manager.session_fingerprint(self.model["id"])
        self.assertEqual(first["split"], "layer")
        self.assertEqual(second["split"], "row")
        self.assertNotEqual(first, second)

    def test_default_layer_and_single_gpu_keep_existing_snapshot_identity(self):
        # A single-GPU snapshot is device neutral: the model may load on another card after a
        # restart. Its former CUDA-specific identity stays reachable as an alias.
        for devices, placement, identity in (([], None, None), (self.gpus, "CUDA0", "single-gpu")):
            with self.subTest(placement=placement):
                manager, _, _ = self.successful_manager()
                with patch.object(catalog, "gpu_inventory", return_value=devices), patch.dict(
                        catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "layer"}):
                    manager.load(self.model["id"])
                path = self.model["path"]
                # Version 2: the context window is no longer part of a snapshot's identity.
                expected = dict(version=2,
                                files=[(str(path.resolve()), path.stat().st_size, path.stat().st_mtime_ns)],
                                cache="q8_0", slots=1, template=None,
                                placement=identity, fit="2048", gpuLayers="auto", split="layer")
                self.assertEqual(manager.session_fingerprint(self.model["id"]), expected)
                if placement is not None:
                    self.assertIn(dict(expected, placement=placement), manager.session_fingerprint_aliases(self.model["id"]))

    def test_a_runtime_update_of_the_same_release_keeps_its_snapshots_reachable(self):
        # Before: every llama.cpp update (only the Missum patch mix differs) changed the binary
        # files of the fingerprint and every session evaluated its whole history again.
        versions = self.root / "versions"
        def install(name, payload):
            binary = versions / name / "llama-server.exe"
            binary.parent.mkdir(parents=True)
            binary.write_bytes(payload)
            (binary.parent / "llama.dll").write_bytes(payload + b" library")
            return binary
        old = install("b13171-mix-ed41b12-cuda13-older", b"old mix")
        other_release = install("b13146-mix-b2e591c-cuda13-older", b"older release")
        current = install("b13171-mix-036ab38-cuda13-older", b"new mix")
        before, _, _ = self.successful_manager()
        before.binary = old
        with patch.object(catalog, "gpu_inventory", return_value=[]):
            before.load(self.model["id"])
        saved_identity = before.session_fingerprint(self.model["id"])
        after, _, _ = self.successful_manager()
        after.binary = current
        with patch.object(catalog, "gpu_inventory", return_value=[]):
            after.load(self.model["id"])
        self.assertNotEqual(saved_identity, after.session_fingerprint(self.model["id"]))
        self.assertEqual([old], after.release_sibling_binaries())
        self.assertIn(saved_identity, after.session_fingerprint_aliases(self.model["id"]))
        foreign, _, _ = self.successful_manager()
        foreign.binary = other_release
        with patch.object(catalog, "gpu_inventory", return_value=[]):
            foreign.load(self.model["id"])
        self.assertNotIn(foreign.session_fingerprint(self.model["id"]), after.session_fingerprint_aliases(self.model["id"]))

    def test_tensor_uses_explicit_context_without_fit_or_cpu_offload_and_freezes_limit(self):
        manager, _, _ = self.successful_manager()
        with patch.object(catalog, "gpu_inventory", return_value=[]), patch.dict(
                catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "tensor",
                                     "MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": "16384"}):
            manager.load(self.model["id"])
            fingerprint = manager.session_fingerprint(self.model["id"])
            policy = fingerprint["runtimePolicy"]
            self.assertEqual((policy["split"], policy["fit"], policy["context"], policy["gpuLayers"]),
                             ("tensor", "off", 16384, "999"))
            self.assertEqual((policy["cacheK"], policy["cacheV"]), ("q8_0", "q8_0"))
            preset = manager.preset.read_text()
            block = preset.split("[" + self.model["id"] + "]", 1)[1].split("\n[")[0]
            self.assertIn("split-mode = tensor\nfit = off\nn-gpu-layers = 999\nctx-size = 16384", block)
            self.assertNotIn("fit = on", block)
            with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": "8192"}):
                manager.refresh()
                self.assertEqual(preset, manager.preset.read_text())
                self.assertEqual(fingerprint, manager.session_fingerprint(self.model["id"]))

    def test_tensor_rejects_missing_or_invalid_limit_before_any_load_or_cache_invalidation(self):
        for limit in ("", "0", "-1", "4095", "2147483648", "auto", "16k", "3.2"):
            with self.subTest(limit=limit):
                manager, _, calls = self.successful_manager()
                with patch.object(catalog, "gpu_inventory", return_value=[]), patch.object(
                        manager.sessions, "invalidate") as invalidate, patch.dict(
                            catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "tensor",
                                                 "MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": limit}):
                    with self.assertRaisesRegex(ValueError, "MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT"):
                        manager.load(self.model["id"])
                self.assertFalse(any(path == "models/load" for path, _ in calls))
                invalidate.assert_not_called()

    def test_tensor_context_limit_never_exceeds_model_maximum_and_does_not_affect_single_gpu(self):
        with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": "1048576"}):
            tensor = catalog.model_runtime_policy(self.model, split_mode="tensor")
        self.assertEqual(tensor["context"], 32768)
        with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": "invalid"}):
            single = catalog.model_runtime_policy(self.model, "CUDA1", split_mode="tensor")
        self.assertEqual((single["split"], single["context"], single["fit"]), ("none", 32768, "off"))

    def test_tensor_override_does_not_change_embedding_cache_or_context_policy(self):
        gguf(self.root / "embedding.gguf", architecture="bert", context=8192)
        embedding = next(model for model in catalog.discover_models(self.root) if model["role"] == "embedding")
        with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT": "invalid"}):
            policy = catalog.model_runtime_policy(embedding, split_mode="tensor")
        self.assertEqual((policy["split"], policy["context"], policy["cacheK"], policy["fit"]),
                         ("layer", 8192, "f16", "on"))

    def placement_manager(self):
        manager, state, calls = self.successful_manager()
        placements = []
        router = manager.router

        def recording(path, body=None):
            if path == "models/load":
                placements.append(manager.placements[body["model"]])
            return router(path, body)

        manager.router = recording
        return manager, placements

    def precheck_log(self):
        log = [json.loads(line) for line in (self.root / "gpu-placement.jsonl").read_text().splitlines()]
        return next(item for item in log if item["outcome"] == "placement-precheck")

    def test_precheck_loads_across_both_gpus_when_the_configured_context_exceeds_gpu_zero(self):
        manager, placements = self.placement_manager()
        projection = dict(bytes=47 * 1024**3, weights=0, context=0, compute=0, extra=0)
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(
                manager, "project_device_bytes", return_value=projection) as project:
            result = manager.load(self.model["id"], 16384)
        # No allocation trial on GPU0 that has to fail before the split load.
        self.assertEqual([None], placements)
        self.assertFalse(result["fallback"])
        self.assertEqual(("CUDA0", 16384), (project.call_args.args[1], project.call_args.args[2]["context"]))
        self.assertEqual("multi-gpu", self.precheck_log()["detail"]["placement"])
        self.assertEqual("subagent.primary_uses_multiple_gpus", result["subagent"]["reason"])

    def test_precheck_keeps_gpu_zero_and_expects_the_subagent_when_the_context_fits_both_gpus(self):
        manager, placements = self.placement_manager()
        projection = dict(bytes=20 * 1024**3, weights=0, context=0, compute=0, extra=0)
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(
                manager, "project_device_bytes", return_value=projection), patch.object(
                manager, "_preload_copy", return_value={}) as preload:
            manager.load(self.model["id"], 16384)
        self.assertEqual(["CUDA0"], placements)
        detail = self.precheck_log()["detail"]
        self.assertEqual(("single-gpu", True), (detail["placement"], detail["subagentExpected"]))
        self.assertEqual(22 * 1024**3, detail["requiredBytes"])
        preload.assert_called_once_with(self.model["id"])

    @staticmethod
    def curve(base, per_token, growth=0):
        """A projection that grows per token of window, slightly faster at large windows.

        Split over two GPUs, each GPU gets half, and the second compute buffer adds a quarter per token.
        """
        def project(model, device, policy):
            context = policy["context"]
            split = device is not None and "," in device
            total = int(base + context * per_token * (1.25 if split else 1) + context * context * growth)
            return dict(bytes=total, weights=base // 2, context=context * per_token // 2,
                        compute=context * per_token // 4, extra=0, rows=[total // 2, total - total // 2] if split else [total])
        return project

    def test_placement_plan_no_longer_searches_the_largest_context(self):
        manager, _ = self.placement_manager()
        gib = 1024**3
        # The Model Hub estimates the largest window itself; the pre-check projects only the requested one.
        project = self.curve(20 * gib, 256 * 1024)
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(
                manager, "project_device_bytes", side_effect=project) as project_calls:
            plan = manager.placement_plan(self.model["id"])
        self.assertEqual(1, project_calls.call_count)
        self.assertNotIn("maxSingleGpuContext", plan)
        self.assertNotIn("maxMultiGpuContext", plan)
        self.assertFalse((self.root / "context-capacity.json").exists())
        # Weights alone too large for GPU0: no window is named either.
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(
                manager, "project_device_bytes", side_effect=self.curve(60 * gib, 512 * 1024)):
            large = manager.placement_plan(self.model["id"])
        self.assertNotIn("maxSingleGpuContext", large)

    def test_placement_plan_reports_the_pair_or_main_agent_only_without_loading(self):
        manager, placements = self.placement_manager()
        gib = 1024**3
        # 39 GiB plus the reserve at 32k fits GPU0 (48 GiB) but not GPU1 (40 GiB).
        project = self.curve(1 * gib, 38 * gib / 32768)
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(
                manager, "project_device_bytes", side_effect=project) as project_calls:
            pair = manager.placement_plan(self.model["id"], 16384)
            again = manager.placement_plan(self.model["id"], 16384)
            calls = project_calls.call_count
            main_only = manager.placement_plan(self.model["id"], 32768)
        self.assertEqual([], placements)
        # Cached: the repeated plan adds nothing; the 32k decision is one more projection.
        self.assertEqual(calls + 1, project_calls.call_count)
        self.assertEqual(pair, again)
        self.assertEqual(("single-gpu", True, 16384, "llama-fit-params"),
                         (pair["placement"], pair["subagentExpected"], pair["contextLength"], pair["source"]))
        self.assertEqual(("single-gpu", False), (main_only["placement"], main_only["subagentExpected"]))
        with self.assertRaises(ValueError):
            manager.placement_plan(self.model["id"], 1000)

    def test_placement_plan_counts_resident_models_as_free_memory(self):
        manager, state, _ = self.successful_manager()
        gib = 1024**3
        empty = [dict(gpu) for gpu in self.gpus]
        loaded = [dict(self.gpus[0], free=4 * gib), dict(self.gpus[1], free=4 * gib)]
        projection = dict(bytes=30 * gib, weights=0, context=0, compute=0, extra=0)
        with patch.object(catalog, "gpu_inventory", return_value=empty), patch.object(
                manager, "project_device_bytes", return_value=projection), patch.object(
                manager, "_preload_copy", return_value={}):
            manager.load(self.model["id"], 16384)
        with patch.object(catalog, "gpu_inventory", return_value=loaded), patch.object(
                manager, "project_device_bytes", return_value=projection):
            plan = manager.placement_plan(self.model["id"], 16384)
        self.assertTrue(state["loaded"])
        self.assertEqual(("single-gpu", True), (plan["placement"], plan["subagentExpected"]))
        self.assertEqual(48 * gib, plan["gpus"][0]["freeBytes"])

    def test_without_a_projection_the_allocation_trial_decides_as_before(self):
        manager, placements = self.placement_manager()
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(
                manager, "project_device_bytes", return_value=None), patch.object(
                manager, "_preload_copy", return_value={}):
            manager.load(self.model["id"])
        self.assertEqual(["CUDA0"], placements)
        self.assertFalse((self.root / "gpu-placement.jsonl").read_text().count("placement-precheck"))

    def test_fit_projection_adds_projector_cuda_context_and_mtp_window(self):
        output = ("0.01.254.352 I common_memory_breakdown_print: |   - CUDA0 (Quadro RTX 8000) | "
                  "49151 = 47100 + (28710 = 22724 +    3421 +    2564) +      -26659 |\n")
        projector = self.root / "mmproj-F16.gguf"
        projector.write_bytes(b"0" * 4096)
        mib, overhead = 1024**2, catalog.NATIVE_PROCESS_OVERHEAD_BYTES
        plain = catalog.parse_fit_projection(output, "CUDA0", dict(self.model, projector=None), {})
        self.assertEqual(28710 * mib + overhead, plain["bytes"])
        vision = dict(self.model, projector=projector, role="general")
        full = catalog.parse_fit_projection(output, "CUDA0", vision, {"mtpMode": "embedded"})
        self.assertEqual(28710 * mib + overhead + 4096 + 3421 * mib, full["bytes"])
        self.assertEqual((22724 * mib, 3421 * mib, 2564 * mib), (full["weights"], full["context"], full["compute"]))
        self.assertIsNone(catalog.parse_fit_projection(output, "CUDA1", vision, {}))

    def test_linked_adapter_gpus_get_their_own_node_memory_after_the_first_single_gpu_load(self):
        catalog._LINKED_NODES.clear()
        self.addCleanup(catalog._LINKED_NODES.clear)
        gib = 1024**3
        node0, node1 = "luid_0x00000000_0x00015577_phys_0", "luid_0x00000000_0x00015577_phys_1"

        def devices():
            return [dict(index=0, device="CUDA0", free=46 * gib, total=48 * gib),
                    dict(index=1, device="CUDA1", free=46 * gib, total=48 * gib)]

        before, loaded = {node0: 2 * gib, node1: 2 * gib}, {node0: 2 * gib, node1: 35 * gib}
        # Until a load shows which node is which GPU, both are charged with the fullest node.
        self.assertEqual([13 * gib, 13 * gib], [gpu["free"] for gpu in catalog.apply_linked_adapter_memory(devices(), loaded)])
        self.assertEqual(node1, catalog.learn_linked_node("CUDA0", before, loaded, devices()))
        self.assertEqual({"CUDA0": node1, "CUDA1": node0}, catalog._LINKED_NODES)
        self.assertEqual([13 * gib, 46 * gib], [gpu["free"] for gpu in catalog.apply_linked_adapter_memory(devices(), loaded)])
        # Separate adapters keep NVML's own per-GPU values; small changes teach nothing.
        self.assertEqual(46 * gib, catalog.apply_linked_adapter_memory(devices(), {node0: 30 * gib})[0]["free"])
        self.assertIsNone(catalog.learn_linked_node("CUDA1", loaded, dict(loaded, **{node0: 2 * gib + 1}), devices()))
        # NVML reports the second GPU for both: the subagent's copy there must not count against an empty first GPU.
        copy = [dict(gpu, free=3 * gib) for gpu in devices()]
        self.assertEqual([47 * gib, 3 * gib], [gpu["free"] for gpu in catalog.apply_linked_adapter_memory(
            copy, {node0: 45 * gib, node1: 1 * gib})])
        # An image drawn on the first GPU while a small copy loads on the second one does not swap the two.
        self.assertEqual(node0, catalog.learn_linked_node(
            "CUDA1", {node0: 1 * gib, node1: 9 * gib}, {node0: 9 * gib, node1: 40 * gib}, devices()))
        self.assertEqual({"CUDA0": node1, "CUDA1": node0}, catalog._LINKED_NODES)

    def test_linked_gpus_are_told_apart_by_their_pci_bus_before_the_first_load(self):
        self.addCleanup(catalog._LINKED_NODES.clear)
        mib = 1024**2
        node0, node1 = "luid_0x00000000_0x00016CAA_phys_0", "luid_0x00000000_0x00016CAA_phys_1"
        smi = type("Result", (), {"stdout": "0, 00000000:01:00.0, 46974, 49152\n1, 00000000:4D:00.0, 46974, 49152\n"})()

        def free(located):
            catalog._LINKED_NODES.clear()
            with patch.object(catalog.subprocess, "run", return_value=smi), patch.object(
                    catalog, "linked_adapter_usage", return_value={node0: 2178 * mib, node1: 1572 * mib}), patch.object(
                    catalog, "linked_node_buses", return_value=located) as asked:
                devices = catalog.gpu_inventory()
                catalog.gpu_inventory()
            return [gpu["free"] // mib for gpu in devices], asked.call_count

        # The desktop runs on the second GPU: it must not count against the first one.
        self.assertEqual(([47580, 46974], 1), free({node0: (0x4D, 0), node1: (1, 0)}))
        self.assertEqual({"CUDA0": node1, "CUDA1": node0}, catalog._LINKED_NODES)
        for unknown in ({}, {node0: (9, 0), node1: (1, 0)}):
            self.assertEqual([46974, 46974], free(unknown)[0])
            self.assertEqual({}, catalog._LINKED_NODES)

    def test_a_load_without_a_fixed_gpu_records_the_gpus_it_really_took(self):
        manager, _, _ = self.successful_manager()
        gib = 1024**3
        after = [dict(self.gpus[0], free=2 * gib), dict(self.gpus[1], free=self.gpus[1]["free"] - gib // 8)]
        projection = dict(bytes=self.gpus[0]["free"], weights=0, context=0, compute=0, extra=0)
        with patch.object(catalog, "gpu_inventory", side_effect=[[dict(gpu) for gpu in self.gpus], after, after, after]), patch.object(
                manager, "project_device_bytes", return_value=projection), patch.object(
                manager, "_preload_copy", return_value={}):
            manager.load(self.model["id"], 16384)
        self.assertIsNone(manager.placements[self.model["id"]])
        self.assertEqual([self.gpus[0]["device"]], manager.occupied[self.model["id"]])

    def test_single_gpu_load_measures_its_allocation_on_the_linked_node(self):
        catalog._LINKED_NODES.clear()
        self.addCleanup(catalog._LINKED_NODES.clear)
        gib = 1024**3
        node0, node1 = "luid_0x00000000_0x00015577_phys_0", "luid_0x00000000_0x00015577_phys_1"
        manager, placements = self.placement_manager()
        with patch.object(catalog, "gpu_inventory", return_value=self.gpus), patch.object(
                catalog, "linked_adapter_usage", side_effect=[{node0: 2 * gib, node1: 2 * gib},
                                                              {node0: 2 * gib, node1: 32 * gib}]), patch.object(
                manager, "_preload_copy", return_value={}):
            manager.load(self.model["id"])
        self.assertEqual(["CUDA0"], placements)
        self.assertEqual(30 * gib, manager.allocations[self.model["id"]])
        self.assertEqual(node1, catalog._LINKED_NODES["CUDA0"])


class MeasuredModelProfileTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        environment = patch.dict(catalog.os.environ, {}, clear=True)
        environment.start()
        self.addCleanup(environment.stop)
        gguf(self.root / "DeepSeek-00001-of-00003.gguf", architecture="deepseek4", tensors=0, context=1048576)
        for index in (2, 3):
            gguf(self.root / f"DeepSeek-{index:05d}-of-00003.gguf", architecture="deepseek4", context=1048576)
        gguf(self.root / "mmproj-F16.gguf", architecture="clip")
        self.model = next(model for model in catalog.discover_models(self.root) if model["role"] == "general")
        self.binary = self.root / "bin" / "llama-server.exe"
        self.binary.parent.mkdir()
        self.binary.write_bytes(b"validated executable")
        (self.binary.parent / "llama.dll").write_bytes(b"validated llama library")
        (self.binary.parent / "ggml-cuda.dll").write_bytes(b"validated CUDA library")
        self.gpus = [dict(pciBusId=f"00000000:{bus}:00.0", uuid=f"GPU-{index}", name="Quadro RTX 8000", memoryTotalMiB=49152)
                     for index, bus in enumerate(("20", "80"))]
        self.profile = dict(id="deepseek-validated", architecture="deepseek4", split="tensor", context="model-maximum",
                            cacheK="q8_0", cacheV="q8_0", allReduce="none", mmprojDevice="CUDA1", batchSize=1024, ubatchSize=256,
                            modelFiles=catalog.model_file_identity(self.model), runtimeFiles=catalog.runtime_file_identity(self.binary),
                            gpuPciBusIds=[gpu["pciBusId"] for gpu in self.gpus], gpuIdentities=self.gpus)

    def write_profile(self, profile=None):
        (self.root / "model-load-policy.json").write_text(
            json.dumps(dict(version=1, profiles=[profile or self.profile])), encoding="utf-8")

    def manager(self, failures=()):
        manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081, binary=self.binary)
        state, attempts = {"loaded": False, "failed": False}, []

        def router(path, body=None):
            if path == "models/load":
                attempts.append(dict(manager.policies[self.model["id"]]))
                failure = failures[len(attempts) - 1] if len(attempts) <= len(failures) else None
                state.update(loaded=not failure, failed=bool(failure))
                if failure:
                    with (self.root / "llama.stderr.log").open("a") as stream:
                        stream.write(failure + "\n")
                return {}
            if path.startswith("v1/models"):
                return dict(data=[dict(id=self.model["id"], status=dict(
                    value="loaded" if state["loaded"] else "unloaded", failed=state["failed"]))])
            raise AssertionError(path)

        manager.router = router
        return manager, state, attempts

    def load(self, manager, source=None):
        with patch.object(catalog, "gpu_inventory", return_value=[]), patch.object(
                catalog, "gpu_profile_inventory", return_value=self.gpus):
            child_environment = manager.configure_router_environment(source or {})
            result = manager.load(self.model["id"])
        return result, child_environment

    def test_existing_limited_resident_keeps_preset_and_cache_fingerprint_on_refresh(self):
        self.write_profile()
        manager, _, _ = self.manager()
        self.load(manager)
        manager.policies[self.model["id"]].update(
            context=258_000, contextMaximum=258_000, contextPolicy="application-limit")
        manager.refresh()
        frozen = copy.deepcopy(manager.session_fingerprint(self.model["id"]))
        preset = manager.preset.read_text()
        self.assertEqual(frozen["context"], 258_000)
        with patch.object(manager.sessions, "invalidate") as invalidate:
            manager.refresh()
            self.assertEqual(frozen, manager.session_fingerprint(self.model["id"]))
            self.assertEqual(preset, manager.preset.read_text())
            invalidate.assert_not_called()

    def test_exact_profile_sets_child_only_allreduce_and_full_context_parameters(self):
        self.write_profile()
        manager, _, attempts = self.manager()
        source = {"UNCHANGED": "value"}
        result, child = self.load(manager, source)
        self.assertTrue(result["success"])
        self.assertEqual(child["GGML_CUDA_ALLREDUCE"], "none")
        self.assertNotIn("GGML_CUDA_ALLREDUCE", source)
        self.assertNotIn("GGML_CUDA_ALLREDUCE", catalog.os.environ)
        self.assertNotIn("GGML_CUDA_DISABLE_GRAPHS", child)
        policy, = attempts
        self.assertEqual((policy["split"], policy["context"], policy["fit"], policy["gpuLayers"]),
                         ("tensor", 1048576, "off", "999"))
        block = manager.preset.read_text().split("[" + self.model["id"] + "]", 1)[1].split("\n[")[0]
        for parameter in ("mmproj-device = CUDA1", "batch-size = 256", "ubatch-size = 256", "ctx-size = 1048576",
                          "device = CUDA0,CUDA1", "tensor-split = 1,1"):
            self.assertIn(parameter, block)
        fingerprint = manager.session_fingerprint(self.model["id"])
        self.assertEqual(fingerprint["runtimePolicy"]["batchSize"], 256)
        self.assertEqual(fingerprint["runtimePolicy"]["ubatchSize"], 256)
        self.assertEqual(fingerprint["runtimePolicy"]["allReduce"], "none")
        self.assertEqual(fingerprint["runtimePolicy"]["devices"], "CUDA0,CUDA1")
        self.assertEqual(fingerprint["runtimePolicy"]["tensorSplit"], "1,1")
        self.assertNotIn("profileId", fingerprint["runtimePolicy"])

    def test_profile_matches_same_weights_in_text_and_vision_but_not_other_models(self):
        self.write_profile()
        profiles, diagnostic = catalog.read_model_load_profiles(self.root)
        self.assertIsNone(diagnostic)
        models = catalog.discover_models(self.root)
        for model in models:
            self.assertEqual(catalog.matching_model_load_profile(profiles, model, self.binary, self.gpus), self.profile)
        gguf(self.root / "Qwen.gguf")
        qwen = next(model for model in catalog.discover_models(self.root) if "Qwen" in model["id"])
        self.assertIsNone(catalog.matching_model_load_profile(profiles, qwen, self.binary, self.gpus))

    def test_profile_freezes_settings_and_snapshot_when_local_file_changes(self):
        self.write_profile()
        manager, _, attempts = self.manager()
        self.load(manager)
        fingerprint, preset = manager.session_fingerprint(self.model["id"]), manager.preset.read_text()
        revised = dict(self.profile, batchSize=512, ubatchSize=128, mmprojDevice="CUDA0")
        self.write_profile(revised)
        with patch.object(catalog, "gpu_profile_inventory", return_value=self.gpus):
            manager.refresh()
            self.assertTrue(manager.load(self.model["id"])["reused"])
        self.assertEqual(preset, manager.preset.read_text())
        self.assertEqual(fingerprint, manager.session_fingerprint(self.model["id"]))
        self.assertEqual(len(attempts), 1)

    def test_human_allreduce_override_is_preserved_and_disables_unverified_profile_mode(self):
        self.write_profile()
        manager, _, attempts = self.manager()
        _, child = self.load(manager, {"GGML_CUDA_ALLREDUCE": "internal", "GGML_CUDA_DISABLE_GRAPHS": "1"})
        self.assertEqual(child["GGML_CUDA_ALLREDUCE"], "internal")
        self.assertEqual(child["GGML_CUDA_DISABLE_GRAPHS"], "1")
        self.assertEqual(attempts[0]["split"], "layer")
        self.assertIn("restart", (self.root / "gpu-placement.jsonl").read_text())

    def test_human_graphs_disable_skips_profile_even_with_validated_allreduce(self):
        self.write_profile()
        manager, _, attempts = self.manager()
        _, child = self.load(manager, {"GGML_CUDA_ALLREDUCE": "none", "GGML_CUDA_DISABLE_GRAPHS": "1"})
        self.assertEqual(child["GGML_CUDA_DISABLE_GRAPHS"], "1")
        self.assertEqual(attempts[0]["split"], "layer")
        self.assertIn("graphs-disable override", (self.root / "gpu-placement.jsonl").read_text())

    def test_explicit_split_environment_override_takes_precedence_over_local_profile(self):
        self.write_profile()
        manager, _, attempts = self.manager()
        with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "layer"}):
            self.load(manager)
        self.assertEqual(attempts[0]["split"], "layer")
        self.assertNotIn("runtimePolicy", manager.session_fingerprint(self.model["id"]))

    def test_profile_added_after_startup_requires_restart_before_collective_override(self):
        manager, _, attempts = self.manager()
        manager.configure_router_environment({})
        self.write_profile()
        with patch.object(catalog, "gpu_inventory", return_value=[]), patch.object(
                catalog, "gpu_profile_inventory", return_value=self.gpus):
            manager.load(self.model["id"])
        self.assertEqual(attempts[0]["split"], "layer")
        self.assertIn("restart", (self.root / "gpu-placement.jsonl").read_text())

    def test_changed_shard_projector_runtime_or_gpu_identity_never_applies_profile(self):
        variants = []
        for key, position in (("modelFiles", 0), ("modelFiles", -1), ("runtimeFiles", 0), ("runtimeFiles", -1)):
            profile = copy.deepcopy(self.profile)
            profile[key][position][1] += 1
            variants.append(profile)
        for key, value in (("uuid", "GPU-replacement"), ("name", "Another GPU"), ("memoryTotalMiB", 24576)):
            profile = copy.deepcopy(self.profile)
            profile["gpuIdentities"][0][key] = value
            variants.append(profile)
        for index, profile in enumerate(variants):
            with self.subTest(index=index):
                self.write_profile(profile)
                manager, _, attempts = self.manager()
                _, child = self.load(manager)
                self.assertEqual(attempts[0]["split"], "layer")
                self.assertNotIn("GGML_CUDA_ALLREDUCE", child)

    def test_actual_new_runtime_dll_or_changed_model_file_invalidates_saved_profile(self):
        self.write_profile()
        (self.binary.parent / "new-runtime.dll").write_bytes(b"new library")
        manager, _, attempts = self.manager()
        _, child = self.load(manager)
        self.assertEqual(attempts[0]["split"], "layer")
        self.assertNotIn("GGML_CUDA_ALLREDUCE", child)
        self.profile["runtimeFiles"] = catalog.runtime_file_identity(self.binary)
        self.write_profile()
        shard = self.root / "DeepSeek-00003-of-00003.gguf"
        with shard.open("ab") as stream:
            stream.write(b"changed tensor bytes")
        manager, _, attempts = self.manager()
        _, child = self.load(manager)
        self.assertEqual(attempts[0]["split"], "layer")
        self.assertNotIn("GGML_CUDA_ALLREDUCE", child)

    def test_malformed_profile_reports_diagnostic_and_retains_default_layer(self):
        variants = ["not JSON", json.dumps(dict(version=2, profiles=[]))]
        for key, value in (("batchSize", 0), ("ubatchSize", 2048), ("architecture", "qwen3"), ("gpuIdentities", [])):
            profile = dict(self.profile, **{key: value})
            variants.append(json.dumps(dict(version=1, profiles=[profile])))
        for payload in variants:
            with self.subTest(payload=payload[:60]):
                (self.root / "model-load-policy.json").write_text(payload)
                manager, _, attempts = self.manager()
                self.load(manager)
                self.assertEqual(attempts[0]["split"], "layer")
                self.assertIn("ignored", (self.root / "gpu-placement.jsonl").read_text())

    def test_tensor_allocation_or_explicit_unsupported_failure_has_one_full_context_layer_fallback(self):
        for error in ("CUDA error: out of memory", "LLAMA_SPLIT_MODE_TENSOR not implemented for architecture 'deepseek4'"):
            with self.subTest(error=error):
                self.write_profile()
                manager, _, attempts = self.manager((error,))
                result, _ = self.load(manager)
                self.assertTrue(result["fallback"])
                self.assertEqual([policy["split"] for policy in attempts], ["tensor", "layer"])
                self.assertTrue(all(policy["context"] == 1048576 and policy["fit"] == "off" for policy in attempts))
                self.assertEqual(attempts[1]["mmprojDevice"], "CUDA1")

    def test_unrelated_model_error_has_no_tensor_fallback(self):
        self.write_profile()
        manager, _, attempts = self.manager(("invalid model tensor",))
        with self.assertRaises(RuntimeError):
            self.load(manager)
        self.assertEqual(len(attempts), 1)

    def test_full_context_layer_allocation_failure_is_terminal_without_reduction_or_loop(self):
        self.write_profile()
        manager, _, attempts = self.manager(("CUDA error: out of memory", "CUDA error: out of memory"))
        with self.assertRaises(RuntimeError):
            self.load(manager)
        self.assertEqual([policy["split"] for policy in attempts], ["tensor", "layer"])
        self.assertTrue(all(policy["context"] == 1048576 for policy in attempts))

    def layer_profile(self):
        profile = dict(self.profile, split="layer", batchSize=512, ubatchSize=128)
        profile.pop("allReduce")
        return profile

    def test_layer_profile_uses_full_context_and_no_collective_environment_changes(self):
        self.write_profile(self.layer_profile())
        manager, _, attempts = self.manager()
        source = {"GGML_CUDA_ALLREDUCE": "internal", "GGML_CUDA_DISABLE_GRAPHS": "1"}
        result, child = self.load(manager, source)
        self.assertTrue(result["success"])
        self.assertEqual(child["GGML_CUDA_ALLREDUCE"], "internal")
        self.assertEqual(child["GGML_CUDA_DISABLE_GRAPHS"], "1")
        policy, = attempts
        self.assertEqual((policy["split"], policy["context"], policy["fit"], policy["gpuLayers"]),
                         ("layer", 1048576, "off", "999"))
        self.assertNotIn("allReduce", policy)
        fingerprint = manager.session_fingerprint(self.model["id"])
        self.assertEqual(fingerprint["runtimePolicy"]["batchSize"], 128)
        self.assertEqual(fingerprint["runtimePolicy"]["ubatchSize"], 128)
        self.assertEqual(fingerprint["runtimePolicy"]["mmprojDevice"], "CUDA1")
        self.assertEqual(fingerprint["runtimePolicy"]["devices"], "CUDA0,CUDA1")
        self.assertEqual(fingerprint["runtimePolicy"]["tensorSplit"], "1,1")
        block = manager.preset.read_text().split("[" + self.model["id"] + "]", 1)[1].split("\n[")[0]
        self.assertIn("device = CUDA0,CUDA1\ntensor-split = 1,1", block)

    def test_layer_profile_added_after_startup_matches_without_environment_restart(self):
        manager, _, attempts = self.manager()
        environment = manager.configure_router_environment({})
        self.assertNotIn("GGML_CUDA_ALLREDUCE", environment)
        self.write_profile(self.layer_profile())
        with patch.object(catalog, "gpu_inventory", return_value=[]), patch.object(
                catalog, "gpu_profile_inventory", return_value=self.gpus):
            manager.load(self.model["id"])
        self.assertEqual(attempts[0]["profileId"], self.profile["id"])
        self.assertEqual(attempts[0]["batchSize"], 128)
        self.assertEqual(manager.router_allreduce, None)

    def test_layer_profile_settings_freeze_until_next_load_and_change_cache_identity(self):
        profile = self.layer_profile()
        self.write_profile(profile)
        manager, state, attempts = self.manager()
        self.load(manager)
        fingerprint = manager.session_fingerprint(self.model["id"])
        self.write_profile(dict(profile, batchSize=1024, ubatchSize=256, mmprojDevice="CUDA0"))
        manager.refresh()
        self.assertTrue(manager.load(self.model["id"])["reused"])
        self.assertEqual(fingerprint, manager.session_fingerprint(self.model["id"]))
        self.assertEqual(len(attempts), 1)
        state["loaded"] = False
        with patch.object(catalog, "gpu_inventory", return_value=[]), patch.object(
                catalog, "gpu_profile_inventory", return_value=self.gpus):
            manager.load(self.model["id"])
        self.assertNotEqual(fingerprint, manager.session_fingerprint(self.model["id"]))
        self.assertEqual(attempts[1]["batchSize"], 256)
        self.assertEqual(attempts[1]["mmprojDevice"], "CUDA0")

    def test_layer_profile_inherits_only_to_same_weight_aliases_and_stale_profile_keeps_legacy_identity(self):
        profile = self.layer_profile()
        self.write_profile(profile)
        profiles, diagnostic = catalog.read_model_load_profiles(self.root)
        self.assertIsNone(diagnostic)
        for model in catalog.discover_models(self.root):
            self.assertEqual(catalog.matching_model_load_profile(profiles, model, self.binary, self.gpus), profile)
        profile = copy.deepcopy(profile)
        profile["gpuIdentities"][0]["uuid"] = "GPU-replacement"
        self.write_profile(profile)
        manager, _, attempts = self.manager()
        _, child = self.load(manager)
        self.assertNotIn("GGML_CUDA_ALLREDUCE", child)
        self.assertEqual(attempts[0]["split"], "layer")
        self.assertEqual(attempts[0]["fit"], "on")
        self.assertNotIn("runtimePolicy", manager.session_fingerprint(self.model["id"]))

    def test_layer_profile_rejects_collective_setting_instead_of_injecting_it(self):
        self.write_profile(dict(self.layer_profile(), allReduce="none"))
        manager, _, attempts = self.manager()
        _, child = self.load(manager)
        self.assertNotIn("GGML_CUDA_ALLREDUCE", child)
        self.assertEqual(attempts[0]["fit"], "on")
        self.assertIn("layer profiles leave AllReduce unset", (self.root / "gpu-placement.jsonl").read_text())

    def test_startup_layer_match_does_not_hide_later_tensor_profile_for_another_model(self):
        gguf(self.root / "Z-DeepSeek.gguf", architecture="deepseek4", context=1048576)
        second = next(model for model in catalog.discover_models(self.root)
                      if "Z-DeepSeek" in model["id"] and model["role"] == "general")
        tensor = dict(self.profile, id="second-model-tensor", modelFiles=catalog.model_file_identity(second))
        (self.root / "model-load-policy.json").write_text(json.dumps(
            dict(version=1, profiles=[self.layer_profile(), tensor])), encoding="utf-8")
        manager, _, _ = self.manager()
        with patch.object(catalog, "gpu_profile_inventory", return_value=self.gpus):
            environment = manager.configure_router_environment({})
        self.assertEqual(environment["GGML_CUDA_ALLREDUCE"], "none")
        events = [json.loads(line) for line in (self.root / "gpu-placement.jsonl").read_text().splitlines()]
        self.assertTrue(any(event["detail"].get("split") == "layer" for event in events))
        self.assertTrue(any(event["detail"].get("profileId") == "second-model-tensor" for event in events))
        self.assertFalse(any(event["outcome"] == "profile-ignored" for event in events))

    def test_layer_only_startup_retains_environment_without_false_no_match_diagnostic(self):
        self.write_profile(self.layer_profile())
        manager, _, _ = self.manager()
        with patch.object(catalog, "gpu_profile_inventory", return_value=self.gpus):
            environment = manager.configure_router_environment({"UNCHANGED": "value"})
        self.assertEqual(environment["UNCHANGED"], "value")
        self.assertNotIn("GGML_CUDA_ALLREDUCE", environment)
        events = [json.loads(line) for line in (self.root / "gpu-placement.jsonl").read_text().splitlines()]
        self.assertTrue(events)
        self.assertTrue(all(event["outcome"] == "profile-environment" for event in events))

    def test_unprofiled_multi_gpu_load_keeps_automatic_device_allocation(self):
        manager, _, attempts = self.manager()
        with patch.dict(catalog.os.environ, {"MISSUM_NATIVE_MULTI_GPU_SPLIT": "layer"}):
            self.load(manager)
        self.assertNotIn("devices", attempts[0])
        self.assertNotIn("tensorSplit", attempts[0])
        block = manager.preset.read_text().split("[" + self.model["id"] + "]", 1)[1].split("\n[")[0]
        self.assertNotIn("device =", block)
        self.assertNotIn("tensor-split =", block)

    def test_installed_layer_profile_lowers_vision_batch_without_growing_microbatch_or_changing_profile(self):
        profile = dict(self.layer_profile(), batchSize=1024, ubatchSize=256)
        self.write_profile(profile)
        original = (self.root / "model-load-policy.json").read_bytes()
        manager, _, attempts = self.manager()
        self.load(manager)
        policy, = attempts
        self.assertEqual((policy["batchSize"], policy["ubatchSize"]), (256, 256))
        self.assertEqual((policy["context"], policy["contextMaximum"], policy["contextPolicy"]),
                         (1048576, 1048576, "model-maximum"))
        self.assertEqual((policy["cacheK"], policy["cacheV"], policy["split"], policy["mmprojDevice"]),
                         ("q8_0", "q8_0", "layer", "CUDA1"))
        self.assertEqual((policy["devices"], policy["tensorSplit"]), ("CUDA0,CUDA1", "1,1"))
        fingerprint = manager.session_fingerprint(self.model["id"])
        self.assertEqual(fingerprint["visionBatch"], dict(batchSize=256, ubatchSize=256))
        self.assertEqual(fingerprint["runtimePolicy"]["batchSize"], 256)
        self.assertEqual(fingerprint["runtimePolicy"]["ubatchSize"], 256)
        self.assertEqual(original, (self.root / "model-load-policy.json").read_bytes())

    def test_every_same_weight_vision_alias_and_subagent_uses_safe_measured_batch(self):
        models = catalog.discover_models(self.root)
        models += [dict(model, id=model["id"] + "@subagent", baseModel=model["id"], instance="subagent")
                   for model in models[:]]
        resolved = {model["id"]: catalog.measured_model_policy(model, self.profile, "2048") for model in models}
        catalog.write_presets(self.root, self.root / "models.ini", managed_gpu=True,
                              resolved_policies=resolved, agent_instances=True)
        text = (self.root / "models.ini").read_text()
        for model in models:
            with self.subTest(alias=model["id"]):
                block = text.split("[" + model["id"] + "]", 1)[1].split("\n[")[0]
                self.assertIn("batch-size = 256\nubatch-size = 256", block)
                self.assertIn("mmproj-device = CUDA1", block)
                self.assertIn("ctx-size = 1048576", block)

    def test_same_effective_vision_batch_has_same_cache_identity_after_actual_reload(self):
        profile = dict(self.layer_profile(), batchSize=1024, ubatchSize=256)
        self.write_profile(profile)
        manager, state, _ = self.manager()
        self.load(manager)
        fingerprint = manager.session_fingerprint(self.model["id"])
        self.write_profile(dict(profile, batchSize=512))
        state["loaded"] = False
        with patch.object(catalog, "gpu_inventory", return_value=[]), patch.object(
                catalog, "gpu_profile_inventory", return_value=self.gpus):
            manager.load(self.model["id"])
        self.assertEqual(fingerprint, manager.session_fingerprint(self.model["id"]))

    def test_text_only_measured_profile_retains_its_logical_batch_and_original_fields(self):
        text_model = dict(self.model)
        text_model.pop("projector")
        policy = catalog.measured_model_policy(text_model, self.profile, "2048")
        self.assertEqual((policy["batchSize"], policy["ubatchSize"]), (1024, 256))
        self.assertEqual((policy["context"], policy["split"], policy["mmprojDevice"]),
                         (1048576, "tensor", "CUDA1"))


if __name__ == "__main__":
    unittest.main()
