import importlib.util
import io
import json
import struct
from pathlib import Path
import tempfile
import threading
import unittest
from unittest.mock import MagicMock, patch
from test_catalog import gguf
from session_cache import PreparationCancelledError

spec = importlib.util.spec_from_file_location("agent_catalog", Path(__file__).with_name("catalog.py"))
catalog = importlib.util.module_from_spec(spec)
spec.loader.exec_module(catalog)


class SubagentRuntimeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        gguf(self.root / "FutureLocalModel.gguf", architecture="llama", context=32768)
        # Supply real cache dimensions: admission must reject unknown layouts
        # instead of treating their context as zero bytes.
        with (self.root / "FutureLocalModel.gguf").open("r+b") as stream:
            _, _, _, count = struct.unpack("<4sIQQ", stream.read(24))
            for _ in range(count):
                catalog.read_string(stream)
                catalog.skip_value(stream, struct.unpack("<I", stream.read(4))[0])
            dimensions = {"llama.block_count": 32, "llama.embedding_length": 4096,
                          "llama.attention.head_count": 32, "llama.attention.head_count_kv": 8}
            for key, value in dimensions.items():
                key = key.encode()
                stream.write(struct.pack("<Q", len(key)) + key + struct.pack("<II", 4, value))
            stream.seek(16)
            stream.write(struct.pack("<Q", count + len(dimensions)))
        self.model = catalog.discover_models(self.root)[0]
        self.base = self.model["id"]
        self.child = self.base + "@subagent"
        self.manager = catalog.GpuLoadManager(self.root, self.root / "models.ini", self.root, 8081)
        self.devices = [dict(index=0, device="CUDA0", free=40 * 1024**3),
                        dict(index=1, device="CUDA1", free=40 * 1024**3)]
        self.primary = dict(id=self.base, status=dict(value="loaded", args=[
            "--device", "CUDA0", "--split-mode", "none", "--fit", "off", "--n-gpu-layers", "999"]))
        self.active = [self.primary]
        self.loads = []
        self.fail_loads = False
        self.failed_models = set()
        self.failure_detail = "CUDA error: out of memory"
        self.contexts = {}
        self.manager.router = self.router
        ram = patch.object(catalog, "available_host_memory", return_value=32 * 1024**3)
        ram.start()
        self.addCleanup(ram.stop)

    def add_resident_copy(self, *extra):
        self.active.append(dict(id=self.child, status=dict(value="loaded", args=[
            "--device", "CUDA1", "--split-mode", "none", "--fit", "off", "--n-gpu-layers", "999", *extra])))

    def admission(self):
        """Whether the supervisor may load the copy; agent_status only offers one that is already resident."""
        return self.manager._secondary_agent_status(self.base)

    def router(self, path, body=None, timeout=15):
        if path.startswith("v1/models"):
            return dict(data=self.active)
        if path.startswith("props?"):
            import urllib.parse
            model = urllib.parse.parse_qs(path.split("?", 1)[1])["model"][0]
            return dict(default_generation_settings=dict(n_ctx=self.contexts.get(model, 32768)))
        if path == "models/load":
            self.loads.append(body["model"])
            failed = self.fail_loads or body["model"] in self.failed_models
            if failed:
                (self.root / "llama.stderr.log").write_text(self.failure_detail)
            self.active.append(dict(id=body["model"], status=dict(value="failed" if failed else "loaded", failed=failed)))
            return dict(success=True)
        raise AssertionError(path)

    def load(self, context=None):
        """Loads the main model and waits for the copy it brings along in the background."""
        result = self.manager.load(self.base, context)
        if self.manager.preload is not None:
            self.manager.preload.join()
        return result

    def is_free(self, instance):
        """Whether another agent could work on this instance right now."""
        answers = []

        def work():
            def busy():
                raise TimeoutError
            try:
                with self.manager.locks.instance(instance, busy):
                    answers.append(True)
            except TimeoutError:
                answers.append(False)

        thread = threading.Thread(target=work)
        thread.start()
        thread.join()
        return answers[0]

    def test_cold_load_brings_the_copy_along_and_a_subagent_finds_it_ready(self):
        self.active.clear()
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            result = self.load()
            self.assertEqual([self.base, self.child], self.loads)
            self.assertTrue(result["subagent"]["allowed"])
            self.assertFalse(result["subagent"]["loaded"])
            with patch.object(self.manager.sessions, "prepare_child", return_value=dict(status="miss")):
                prepared = self.manager.agent_prepare(self.base, "child", "child-id", "parent-id")
        self.assertEqual([self.base, self.child], self.loads)
        self.assertEqual(("parallel", self.child), (prepared["executionMode"], prepared["instanceId"]))
        self.assertEqual("CUDA1", self.manager.placements[self.child])
        self.assertEqual(32768, self.manager.policies[self.child]["context"])

    def test_each_agent_works_on_while_the_model_of_the_other_one_loads(self):
        self.active.clear()
        original, free = self.router, []

        def router(path, body=None, timeout=15):
            if path == "models/load" and self.child in self.loads:
                # The main model returns after an image; its copy is at work.
                free.append(("main loads", self.is_free(self.child)))
            result = original(path, body, timeout)
            if path == "models/load" and body["model"] == self.child:
                self.active[-1]["status"]["value"] = "loading"
            elif path == "v1/models" and self.active and self.active[-1]["status"]["value"] == "loading" \
                    and threading.current_thread() is self.manager.preload:
                free.append(("copy loads", self.is_free(self.base)))
                self.active[-1]["status"]["value"] = "loaded"
            return result

        self.manager.router = router
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.load(32768)
            main = self.active.pop(0)
            for state in (None, "loading"):
                if state:
                    self.active.insert(0, dict(main, status=dict(value=state)))
                status = self.manager.agent_status(self.base)
                self.assertEqual((True, True, "parallel"), (status["allowed"], status["resident"], status["executionMode"]))
            self.active.pop(0)
            # An image on GPU1 does not hold up a main model that goes back to GPU0.
            self.manager.image_gpu = 1
            self.assertTrue(self.load(32768)["success"])
        self.assertEqual([self.base, self.child, self.base], self.loads)
        self.assertEqual([("copy loads", True), ("main loads", True)], free)

    def test_another_context_replaces_the_copy_together_with_its_main_model(self):
        self.active.clear()
        unloaded = []

        def unload(names, _):
            unloaded.extend(names)
            self.active[:] = [item for item in self.active if item["id"] not in names]

        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(
                self.manager.sessions, "_slots", return_value=[]), patch.object(self.manager.sessions, "save") as save, patch.object(
                self.manager, "_unload_and_wait", side_effect=unload):
            self.load(32768)
            self.active.pop(0)
            self.contexts = {self.base: 16384, self.child: 16384}
            self.load(16384)
        self.assertEqual([self.child], unloaded)
        save.assert_any_call(self.child, None)
        self.assertEqual([self.base, self.child] * 2, self.loads)
        self.assertEqual(16384, self.manager.policies[self.child]["context"])

    def test_explicit_runtime_stop_interrupts_wait_for_existing_network_load(self):
        self.primary["status"]["value"] = "loading"
        marker = self.root / "stop.requested"
        with patch.object(catalog, "model_load_deadline", return_value=float("inf")), patch.object(
                catalog.time, "sleep", side_effect=lambda _: marker.write_text("stop")):
            with self.assertRaisesRegex(PreparationCancelledError, "owning runtime stop"):
                self.manager.load(self.base)
        self.assertEqual([], self.loads)

    def test_explicit_runtime_stop_interrupts_new_network_model_load_without_retry(self):
        self.active.clear()
        original = self.router

        def router(path, body=None, timeout=15):
            result = original(path, body, timeout)
            if path == "models/load":
                self.active[-1]["status"]["value"] = "loading"
                (self.root / "stop.requested").write_text("stop")
            return result

        self.manager.router = router
        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(
                catalog, "model_load_deadline", return_value=float("inf")):
            with self.assertRaisesRegex(PreparationCancelledError, "owning runtime stop"):
                self.manager.load(self.base)
        self.assertEqual([self.base], self.loads)

    def test_reused_primary_reports_the_copy_without_loading_it(self):
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            first = self.manager.load(self.base)
            self.assertTrue(first["reused"])
            self.assertFalse(first["subagent"]["loaded"])
            self.manager.load(self.child)
            with patch.object(self.manager.sessions, "invalidate") as invalidate:
                second = self.manager.load(self.base)
            invalidate.assert_not_called()
        self.assertTrue(second["subagent"]["loaded"])
        self.assertEqual([self.child], self.loads)

    def test_multigpu_primary_stays_successful_without_any_replica_load(self):
        self.primary["status"]["args"] = ["--device", "CUDA0,CUDA1", "--split-mode", "layer"]
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            result = self.manager.load(self.base)
        self.assertTrue(result["success"])
        self.assertFalse(result["subagent"]["loaded"])
        self.assertEqual("subagent.primary_uses_multiple_gpus", result["subagent"]["reason"])
        self.assertEqual([], self.loads)

    def test_low_vram_admission_is_rechecked_after_memory_becomes_available(self):
        self.devices[1]["free"] = 1024**3
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            blocked = self.manager.load(self.base)
            self.assertEqual("subagent.vram_insufficient", blocked["subagent"]["reason"])
            self.assertEqual([], self.loads)
            self.assertNotIn(self.base, self.manager.agent_failures)
            self.devices[1]["free"] = 40 * 1024**3
            ready = self.manager.load(self.base)
        self.assertTrue(ready["subagent"]["allowed"])
        self.assertEqual([], self.loads)

    def test_replica_native_failure_keeps_primary_and_is_sticky_until_actual_reload(self):
        self.active.clear()
        self.failed_models.add(self.child)
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.assertTrue(self.load()["success"])
            self.assertEqual("loaded", self.active[0]["status"]["value"])
            self.assertEqual("CUDA1", self.manager.placements[self.child])
            self.active.pop()  # The failed child process has exited.
            self.failed_models.clear()
            reused = self.load()
            self.assertEqual("subagent.vram_allocation_failed", reused["subagent"]["reason"])
            self.assertEqual([self.base, self.child], self.loads)
            self.active.clear()  # A real unload/reload is the retry boundary.
            reloaded = self.load()
        self.assertTrue(reloaded["subagent"]["allowed"])
        self.assertEqual([self.base, self.child] * 2, self.loads)
        self.assertNotIn(self.base, self.manager.agent_failures)

    def test_non_memory_replica_failure_is_reported_without_retry_or_primary_failure(self):
        self.active.clear()
        self.failed_models.add(self.child)
        self.failure_detail = "invalid model tensor"
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.load()
            self.active.pop()
            reused = self.load()
        self.assertTrue(reused["success"])
        self.assertEqual("subagent.runtime_load_failed", reused["subagent"]["reason"])
        self.assertEqual([self.base, self.child], self.loads)
        self.assertEqual("loaded", self.active[0]["status"]["value"])

    def test_replica_estimate_leaves_lazy_host_tables_out_of_device_memory(self):
        full = catalog.estimate_replica_bytes(self.model, 32768)
        with patch.object(catalog, "model_lazy_bytes", return_value=10 * 1024**3):
            lean = catalog.estimate_replica_bytes(self.model, 32768)
        self.assertAlmostEqual(int(10 * 1024**3 * 1.05), full - lean, delta=1)

    def test_replica_preload_uses_measured_main_allocation_instead_of_small_fixture_estimate(self):
        self.active.clear()
        before = [dict(index=0, device="CUDA0", free=40 * 1024**3),
                  dict(index=1, device="CUDA1", free=36 * 1024**3)]
        after = [dict(index=0, device="CUDA0", free=5 * 1024**3), before[1]]
        with patch.object(catalog, "gpu_inventory", side_effect=[before, after, after]):
            result = self.manager.load(self.base)
        self.assertTrue(result["success"])
        self.assertEqual(35 * 1024**3, self.manager.allocations[self.base])
        self.assertEqual("subagent.vram_insufficient", result["subagent"]["reason"])
        self.assertEqual(37 * 1024**3, result["subagent"]["requiredBytes"])
        self.assertEqual([self.base], self.loads)

    def test_one_gpu_primary_load_succeeds_without_replica_request(self):
        self.active.clear()
        with patch.object(catalog, "gpu_inventory", return_value=self.devices[:1]):
            result = self.manager.load(self.base)
        self.assertTrue(result["success"])
        self.assertEqual("subagent.second_gpu_unavailable", result["subagent"]["reason"])
        self.assertEqual([self.base], self.loads)

    def test_resident_replica_with_different_actual_context_is_not_reconfigured(self):
        self.active.append(dict(id=self.child, status=dict(value="loaded", args=["--device", "CUDA1", "--split-mode", "none"])))
        self.contexts[self.child] = 16384
        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(
                self.manager.sessions, "invalidate") as invalidate:
            result = self.manager.load(self.base)
        self.assertTrue(result["success"])
        self.assertEqual("subagent.context_mismatch", result["subagent"]["reason"])
        self.assertEqual(16384, result["subagent"]["replicaContextLength"])
        self.assertEqual([], self.loads)
        invalidate.assert_not_called()

    def test_resident_replica_requires_positive_single_gpu1_placement_proof(self):
        for placement in ([], ["--device", "CUDA1"], ["--split-mode", "none"],
                          ["--device", "CUDA1", "--split-mode", "layer"],
                          ["--device", "CUDA0,CUDA1", "--split-mode", "none"]):
            with self.subTest(placement=placement), patch.object(catalog, "gpu_inventory", return_value=self.devices):
                self.active[:] = [self.primary, dict(id=self.child, status=dict(value="loaded", args=[
                    *placement, "--fit", "off", "--n-gpu-layers", "999"]))]
                result = self.manager.agent_status(self.base)
                self.assertFalse(result["allowed"])
                self.assertEqual("subagent.secondary_not_gpu1", result["reason"])
        # A supervisor-owned placement and policy provide the same proof when
        # the native router does not echo its command line arguments.
        self.manager.placements[self.child] = "CUDA1"
        self.manager.policies[self.child] = catalog.model_runtime_policy(self.model, "CUDA1")
        self.active[-1]["status"]["args"] = []
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.assertTrue(self.manager.agent_status(self.base)["allowed"])

    def test_loading_primary_finishes_before_replica_admission_without_rewriting_placement(self):
        self.primary["status"]["value"] = "loading"
        def finish(_):
            self.primary["status"]["value"] = "loaded"
        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(catalog.time, "sleep", side_effect=finish):
            result = self.load()
        self.assertTrue(result["reused"])
        self.assertTrue(result["subagent"]["allowed"])
        self.assertEqual([self.child], self.loads)
        self.assertNotIn(self.base, self.manager.policies)

    def test_embedding_load_does_not_create_agent_replica(self):
        gguf(self.root / "embedding.gguf", architecture="bert", context=8192)
        embedding = next(model for model in catalog.discover_models(self.root) if model["role"] == "embedding")
        self.active.clear()
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            result = self.manager.load(embedding["id"])
        self.assertTrue(result["success"])
        self.assertEqual("subagent.model_not_language", result["subagent"]["reason"])
        self.assertEqual([embedding["id"]], self.loads)

    def test_future_model_creates_two_exact_file_instances_with_independent_single_gpu_slots(self):
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.assertTrue(self.admission()["allowed"])
            self.manager.load(self.child)
        self.assertEqual([self.child], self.loads)
        self.assertEqual("CUDA1", self.manager.placements[self.child])
        self.assertEqual(32768, self.manager.policies[self.child]["context"])
        preset = self.manager.preset.read_text()
        block = preset.split("[" + self.child + "]", 1)[1].split("\n[")[0]
        self.assertIn("device = CUDA1", block)
        self.assertIn("missum-base-model:" + self.base, block)
        self.assertIn("split-mode = none", block)
        self.assertEqual(2, preset.count("model = " + self.model["path"].as_posix()))
        self.assertEqual(1, preset.count("parallel = 1"))

    def test_matching_projector_is_available_to_both_future_model_instances_and_cache_identity(self):
        gguf(self.root / "mmproj-F16.gguf", architecture="clip")
        self.manager.placements.update({self.base: "CUDA0", self.child: "CUDA1"})
        models = self.manager.refresh()
        for instance in (self.base, self.child):
            model = next(model for model in models if model["id"] == instance)
            self.assertEqual(self.root / "mmproj-F16.gguf", model["projector"])
            block = self.manager.preset.read_text().split("[" + instance + "]", 1)[1].split("\n[")[0]
            self.assertIn("missum-vision:projector", block)
            self.assertIn("mmproj-device = " + self.manager.placements[instance], block)
            self.assertTrue(any("mmproj-F16.gguf" in path for path, _, _ in self.manager.session_fingerprint(instance)["files"]))

    def test_vision_replica_inherits_primary_safe_batch_and_fingerprint_without_growing_gpu_buffers(self):
        gguf(self.root / "mmproj-F16.gguf", architecture="clip")
        model = next(model for model in catalog.discover_models(self.root) if model["id"] == self.base)
        self.manager.policies[self.base] = dict(catalog.model_runtime_policy(model, "CUDA0"),
                                               batchSize=256, ubatchSize=256)
        self.manager.placements[self.base] = "CUDA0"
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.manager.load(self.child)
        self.assertEqual([self.child], self.loads)
        for instance in (self.base, self.child):
            policy = self.manager.policies[instance]
            self.assertEqual((policy["batchSize"], policy["ubatchSize"]), (256, 256))
            fingerprint = self.manager.session_fingerprint(instance)
            self.assertEqual(fingerprint["visionBatch"], dict(batchSize=256, ubatchSize=256))
            block = self.manager.preset.read_text().split("[" + instance + "]", 1)[1].split("\n[")[0]
            self.assertIn("batch-size = 256\nubatch-size = 256", block)
        self.assertEqual(self.manager.placements, {self.base: "CUDA0", self.child: "CUDA1"})

    def test_multi_gpu_primary_runs_subagents_sequentially_on_itself(self):
        self.primary["status"]["args"] = ["--device", "CUDA0,CUDA1", "--split-mode", "layer"]
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            result = self.manager.agent_status(self.base)
        self.assertFalse(result["allowed"])
        self.assertEqual((self.base, 0, "sequential"),
                         (result["instanceId"], result["gpuIndex"], result["executionMode"]))
        self.assertEqual("subagent.primary_uses_multiple_gpus", result["reason"])
        self.assertEqual(32768, result["contextLength"])
        self.assertFalse(self.loads)

    def test_actual_free_vram_blocks_new_and_resident_replica_without_safety_headroom(self):
        self.devices[1]["free"] = 1024**3
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            blocked = self.manager.agent_status(self.base)
            self.assertFalse(blocked["allowed"])
            self.assertEqual("subagent.vram_insufficient", blocked["reason"])
            self.add_resident_copy()
            parallel = self.manager.agent_status(self.base)
            self.assertFalse(parallel["allowed"])
            self.assertEqual("subagent.vram_insufficient", parallel["reason"])
            self.devices[1]["free"] = 3 * 1024**3
            parallel = self.manager.agent_status(self.base)
            self.assertTrue(parallel["allowed"])
            self.assertEqual(self.child, parallel["instanceId"])
            self.assertEqual("parallel", parallel["executionMode"])

    def test_failed_replica_never_retries_using_primary_gpu(self):
        self.fail_loads = True
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            with self.assertRaisesRegex(RuntimeError, "subagent.vram_allocation_failed"):
                self.manager.load(self.child)
            available = self.admission()
            self.assertFalse(available["allowed"])
            self.assertEqual(self.child, available["instanceId"])
            self.assertEqual("subagent.vram_allocation_failed", available["reason"])
            # Subagents still work, one after another on the main instance.
            status = self.manager.agent_status(self.base)
            self.assertEqual(("sequential", "subagent.vram_allocation_failed"), (status["executionMode"], status["reason"]))
        self.assertEqual([self.child], self.loads)
        self.assertEqual("CUDA1", self.manager.placements[self.child])

    def test_admission_rejects_another_models_resident_slot_and_unfinished_primary_load(self):
        for status in ("loading", "failed"):
            with self.subTest(status=status), patch.object(catalog, "gpu_inventory", return_value=self.devices[:1]):
                self.primary["status"]["value"] = status
                result = self.manager.agent_status(self.base)
                self.assertFalse(result["allowed"])
                self.assertEqual("subagent.primary_not_loaded", result["reason"])
        self.active[:] = [dict(id="other-model", status=dict(value="loaded"))]
        self.assertEqual("subagent.primary_not_loaded", self.manager.agent_status(self.base)["reason"])

    def test_one_gpu_machine_rejects_delegation_without_touching_primary(self):
        with patch.object(catalog, "gpu_inventory", return_value=self.devices[:1]):
            result = self.manager.agent_status(self.base, 32768)
            self.assertFalse(result["allowed"])
            self.assertEqual("subagent.second_gpu_unavailable", result["reason"])
            rejected = self.manager.agent_status(self.base, 32769)
            self.assertFalse(rejected["allowed"])
            self.assertEqual("subagent.second_gpu_unavailable", rejected["reason"])

    def test_single_gpu_load_policy_proves_full_offload_without_router_argument_echo(self):
        # The normal small-model path fixes fit=off and all GPU layers. This
        # remains eligible when the native router omits those default args.
        self.primary["status"]["args"] = ["--device", "CUDA0", "--split-mode", "none"]
        self.manager.placements[self.base] = "CUDA0"
        self.manager.policies[self.base] = catalog.model_runtime_policy(self.model, "CUDA0")
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            result = self.admission()
            self.add_resident_copy()
            self.assertEqual("parallel", self.manager.agent_status(self.base)["executionMode"])
        self.assertTrue(result["allowed"])
        self.assertGreater(result["requiredBytes"], 0)
        self.assertGreaterEqual(result["freeBytes"], result["requiredBytes"])

    def test_cpu_backed_or_unknown_primary_is_never_admitted(self):
        cases = [(["--fit", "on", "--n-gpu-layers", "auto"], "subagent.primary_offload_unknown"),
                 (["--fit", "off", "--n-gpu-layers", "20"], "subagent.primary_cpu_offload"),
                 (["--fit", "off", "--n-gpu-layers", "999", "--no-kv-offload"], "subagent.primary_cpu_offload"),
                 ([], "subagent.primary_offload_unknown")]
        for arguments, expected in cases:
            with self.subTest(arguments=arguments), patch.object(catalog, "gpu_inventory", return_value=self.devices):
                self.primary["status"]["args"] = ["--device", "CUDA0", "--split-mode", "none", *arguments]
                result = self.manager.agent_status(self.base)
                self.assertFalse(result["allowed"])
                self.assertEqual(expected, result["reason"])
                self.assertEqual("sequential", result["executionMode"])
        self.assertEqual([], self.loads)

    def test_unknown_cache_dimensions_are_not_treated_as_zero_byte_context(self):
        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(
                catalog, "estimate_replica_bytes", return_value=None):
            result = self.manager.agent_status(self.base)
        self.assertFalse(result["allowed"])
        self.assertEqual("subagent.resource_estimate_unavailable", result["reason"])
        self.assertFalse(self.loads)

    def test_hybrid_replica_budget_keeps_recurrent_state_for_all_layers(self):
        metadata = {"general.architecture": "hybrid", "hybrid.block_count": 33,
                    "hybrid.full_attention_interval": 4, "hybrid.embedding_length": 4096,
                    "hybrid.attention.head_count": 32, "hybrid.attention.head_count_kv": 8,
                    "hybrid.ssm.state_size": 128, "hybrid.ssm.inner_size": 4096}
        dense = dict(metadata, **{"hybrid.block_count": 9})
        expected = (int(catalog.model_file_bytes(self.model) * 1.05)
                    + catalog.estimate_q8_session_bytes(dense, 32768)
                    + int(catalog.recurrent_state_bytes(metadata, 24) * 1.1) + 512 * 1024**2)
        with patch.object(catalog, "model_metadata", return_value=metadata):
            self.assertEqual(expected, catalog.estimate_replica_bytes(self.model, 32768))

    def test_full_context_budget_can_reject_an_otherwise_small_model(self):
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            accepted = self.admission()
            self.contexts[self.base] = 1048576
            rejected = self.admission()
        self.assertTrue(accepted["allowed"])
        self.assertFalse(rejected["allowed"])
        self.assertEqual("subagent.vram_insufficient", rejected["reason"])
        self.assertGreater(rejected["requiredBytes"], rejected["freeBytes"])

    def test_measured_primary_decides_a_long_context_replica_instead_of_the_header_estimate(self):
        # The finished GPU0 load is the truth for its exact copy: a long context the header
        # estimate rejects still fits GPU1 when the primary really took far less.
        self.contexts[self.base] = 1048576
        reserve = max(2048, int(self.manager.fit_target)) * 1024**2
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.assertFalse(self.admission()["allowed"])
            self.manager.allocations[self.base] = 30 * 1024**3
            fitted = self.admission()
            self.assertTrue(fitted["allowed"])
            self.assertEqual("measured", fitted["requiredBasis"])
            self.assertEqual(30 * 1024**3 + reserve, fitted["requiredBytes"])
            # Still nothing beyond what GPU1 really has free.
            self.manager.allocations[self.base] = 39 * 1024**3
            rejected = self.admission()
        self.assertEqual("subagent.vram_insufficient", rejected["reason"])
        self.assertEqual("measured", rejected["requiredBasis"])

    def test_measurement_smaller_than_the_weights_falls_back_to_the_estimate(self):
        # Memory freed elsewhere during the load makes a measurement too small to be real.
        self.manager.allocations[self.base] = 1024**3
        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(
                catalog, "model_file_bytes", return_value=30 * 1024**3):
            result = self.admission()
        self.assertEqual("estimated", result["requiredBasis"])
        self.assertGreater(result["requiredBytes"], 30 * 1024**3)

    def test_primary_safety_reserve_and_physical_ram_are_required(self):
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.devices[0]["free"] = 1024**3
            self.assertEqual("subagent.primary_vram_insufficient", self.manager.agent_status(self.base)["reason"])
            self.devices[0]["free"] = 40 * 1024**3
            with patch.object(catalog, "available_host_memory", return_value=1024**3):
                result = self.manager.agent_status(self.base)
                self.assertEqual("subagent.ram_insufficient", result["reason"])
                self.assertGreater(result["requiredHostBytes"], result["freeHostBytes"])
            with patch.object(catalog, "available_host_memory", return_value=None):
                self.assertEqual("subagent.ram_unavailable", self.manager.agent_status(self.base)["reason"])

    def test_prepare_uses_the_instance_that_is_usable_once_its_lock_is_free(self):
        # The copy loses its VRAM reserve while the preparation waits: the child runs on the main instance.
        self.add_resident_copy()
        original, answers = self.manager.agent_status, []

        def status(model_id, context_length=None):
            answers.append(original(model_id, context_length))
            self.devices[1]["free"] = 1024**3
            return answers[-1]

        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(
                self.manager, "agent_status", side_effect=status), patch.object(
                self.manager.sessions, "prepare_child", return_value=dict(status="miss")) as prepare:
            result = self.manager.agent_prepare(self.base, key="child")
        self.assertEqual(["parallel", "sequential", "sequential", "sequential"], [item["executionMode"] for item in answers])
        self.assertEqual(self.base, prepare.call_args.args[0])
        prepare.assert_called_once()
        self.assertEqual(("sequential", self.base, 0, "miss", 0), tuple(result[name] for name in (
            "executionMode", "instanceId", "gpuIndex", "cacheStatus", "cachedTokens")))
        self.assertEqual("subagent.vram_insufficient", result["reason"])

    def test_prepare_never_changes_from_the_instance_its_caller_holds(self):
        # The place changes between the caller's status and its preparation, or while that waits for the lock.
        self.add_resident_copy()
        original = self.manager.agent_status
        for requested, current, flips in ((self.child, self.base, 0), (self.child, self.base, 1), (self.base, self.child, 0)):
            calls = []

            def status(model_id, context_length=None):
                calls.append(context_length)
                self.devices[1]["free"] = 40 * 1024**3 if (len(calls) <= flips) != (current == self.child) else 1024**3
                return original(model_id, context_length)

            with self.subTest(requested=requested, flips=flips), patch.object(
                    catalog, "gpu_inventory", return_value=self.devices), patch.object(
                    self.manager, "agent_status", side_effect=status), patch.object(
                    self.manager.sessions, "prepare_child") as prepare:
                result = self.manager.agent_prepare(self.base, key="child", instance_id=requested, context_length=4096)
                self.assertEqual(current, result["instanceId"])
                self.assertNotIn("cacheStatus", result)
                self.assertEqual({4096}, set(calls))
                prepare.assert_not_called()

    def test_prepare_uses_the_resident_copy_and_passes_the_shared_prefix_on(self):
        self.add_resident_copy()
        request = dict(messages=[dict(role="user", content="task")])
        with patch.object(catalog, "gpu_inventory", return_value=self.devices), patch.object(
                self.manager.sessions, "prepare_child", return_value=dict(
                    status="restored", restoredTokens=2048, prefixStatus="created", prefixTokens=2048)) as prepare:
            result = self.manager.agent_prepare(self.base, key="child", session_id="child-session",
                parent_session_id="parent-session", prefix_key="prefix", prefix_request=request)
        self.assertEqual((self.child, "child", "child-session", "parent-session", "prefix", request),
                         prepare.call_args.args[:6])
        self.assertTrue(result["allowed"])
        self.assertEqual(("parallel", self.child, 1, "restored", 2048, "created"), tuple(result[name] for name in (
            "executionMode", "instanceId", "gpuIndex", "cacheStatus", "cachedTokens", "prefixStatus")))
        self.assertEqual([], self.loads)

    def test_prepare_without_a_loaded_primary_is_unavailable_and_loads_nothing(self):
        self.active.clear()
        with patch.object(self.manager.sessions, "prepare_child") as prepare:
            result = self.manager.agent_prepare(self.base, key="child")
        self.assertEqual(("unavailable", "subagent.primary_not_loaded", None, None), tuple(result[name] for name in (
            "executionMode", "reason", "instanceId", "gpuIndex")))
        self.assertEqual([], self.loads)
        prepare.assert_not_called()

    def test_eligible_but_missing_copy_is_offered_without_loading_it(self):
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            missing = self.manager.agent_status(self.base)
        self.assertEqual((True, "parallel", None, self.child, 1, False), tuple(missing[name] for name in (
            "allowed", "executionMode", "reason", "instanceId", "gpuIndex", "resident")))
        self.assertGreaterEqual(missing["freeBytes"], missing["requiredBytes"])
        self.assertEqual([], self.loads)

    def test_foreign_resident_model_keeps_subagents_off_gpu1(self):
        self.add_resident_copy()
        self.active.append(dict(id="coding/other", status=dict(value="loaded")))
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            result = self.manager.agent_status(self.base)
        self.assertEqual(("sequential", "subagent.other_model_resident"), (result["executionMode"], result["reason"]))

    def test_physical_primary_must_be_gpu_zero_even_when_cuda_device_order_differs(self):
        self.devices[0]["device"], self.devices[1]["device"] = "CUDA1", "CUDA0"
        with patch.object(catalog, "gpu_inventory", return_value=self.devices):
            self.assertEqual("subagent.primary_not_gpu0", self.manager.agent_status(self.base)["reason"])
            self.primary["status"]["args"] = ["--device", "CUDA1", "--split-mode", "none", "--fit", "off", "--n-gpu-layers", "999"]
            self.assertTrue(self.admission()["allowed"])

    def native_preparation_transport(self, events, cancelled=None):
        payload = b"".join(b"data: " + json.dumps(event).encode() + b"\n\n" for event in events)
        response = io.BytesIO(payload)
        response.status = 200
        connection = MagicMock()
        connection.getresponse.return_value = response
        with patch.object(catalog.http.client, "HTTPConnection", return_value=connection):
            try:
                return self.manager.prepare_completion(dict(model=self.base, prompt=[1, 2, 3], n_predict=1), cancelled)
            finally:
                connection.sock.shutdown.assert_called()
                connection.close.assert_called_once()
                self.assertTrue(response.closed)
                sent = json.loads(connection.request.call_args.args[2])
                self.assertTrue(sent["stream"])
                self.assertTrue(sent["return_progress"])
                self.assertEqual(1, sent["n_predict"])

    def test_native_preparation_stream_returns_final_accounting_and_closes_transport(self):
        final = dict(stop=True, tokens_predicted=1, timings=dict(cache_n=0, prompt_n=3))
        result = self.native_preparation_transport([
            dict(prompt_progress=dict(total=3, cache=0, processed=0, time_ms=0)),
            dict(prompt_progress=dict(total=3, cache=0, processed=3, time_ms=100)), final])
        self.assertEqual(final, result)

    def test_native_preparation_stream_missing_final_accounting_is_closed_and_rejected(self):
        with self.assertRaisesRegex(RuntimeError, "without final token accounting"):
            self.native_preparation_transport([dict(prompt_progress=dict(processed=3))])

    def test_native_preparation_stream_caller_cancel_closes_inference_connection(self):
        calls = []

        def cancelled():
            calls.append(True)
            return len(calls) >= 3

        with self.assertRaises(PreparationCancelledError):
            self.native_preparation_transport([dict(prompt_progress=dict(processed=0))], cancelled)


if __name__ == "__main__":
    unittest.main()
