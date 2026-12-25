"""Subagents as sessions of their own: shared prefix, adoption, discard and independent instance locks."""
import http.client
import json
import os
import struct
import threading
import time
import unittest
from unittest.mock import patch
import urllib.parse
import test_subagent_runtime as runtime
import session_cache
from session_cache import NativeSessionCache, PreparationCancelledError, PreparationTimeoutError

catalog = runtime.catalog
WAIT = 5
SYSTEM = "Du bist ein Subagent. " * 80  # 1760 characters; the fake tokenizer makes one token of each.


class NativePair(unittest.TestCase):
    """A main instance on GPU0 and its resident copy on GPU1 with real snapshot files and token vectors."""
    add_resident_copy = runtime.SubagentRuntimeTests.add_resident_copy

    def setUp(self):
        self.calls = []
        self.blocked = {}  # (model, action) -> (entered, release)
        runtime.SubagentRuntimeTests.setUp(self)
        self.add_resident_copy()
        gpus = patch.object(catalog, "gpu_inventory", return_value=self.devices)
        gpus.start()
        self.addCleanup(gpus.stop)
        self.slots = {self.base: [], self.child: []}
        self.cache = self.manager.sessions
        # The manager handed its real HTTP functions over when it was created.
        self.cache.router, self.cache.prepare_completion = self.router, None
        self.cache.free_reserve = 0
        self.cache.estimate_bytes = lambda *_: 1024
        self.directory = self.cache.directory

    def router(self, path, body=None, timeout=15):
        model = (body or {}).get("model") or urllib.parse.parse_qs(path.partition("?")[2]).get("model", [None])[0]
        action = path.partition("action=")[2] or path.partition("?")[0]
        self.calls.append((model, action))
        if gate := self.blocked.get((model, action)):
            gate[0].set()
            self.assertTrue(gate[1].wait(WAIT * 2), "a blocked native call was never released")
        if action == "slots":
            return [dict(id=0, is_processing=False, n_prompt_tokens=len(self.slots[model]))]
        if action == "apply-template":
            return dict(prompt="".join(f"<{message['role']}>" + (message["content"] if isinstance(message["content"], str)
                else "".join(part["text"] if part["type"] == "text" else "<__media__>" for part in message["content"]))
                for message in body["messages"]) + ("<assistant>" if body["add_generation_prompt"] else ""))
        if action == "tokenize":
            return dict(tokens=[ord(character) for character in body["content"]])
        if action == "completion":
            reused = len(NativeSessionCache._common_prefix(self.slots[model], body["prompt"]))
            self.slots[model] = list(body["prompt"])
            return dict(tokens_predicted=1, timings=dict(cache_n=reused, prompt_n=len(body["prompt"]) - reused))
        if action == "save":
            tokens = self.slots[model]
            (self.directory / body["filename"]).write_bytes(struct.pack("<III", 0x67677371, 3, len(tokens))
                + struct.pack(f"<{len(tokens)}i", *tokens) + b"KV")
            return dict(n_saved=len(tokens), n_written=12 + 4 * len(tokens))
        if action == "restore":
            self.slots[model] = NativeSessionCache._snapshot_tokens(self.directory / body["filename"])
            return dict(n_restored=len(self.slots[model]))
        if action == "erase":
            self.slots[model] = []
            return dict(success=True)
        return runtime.SubagentRuntimeTests.router(self, path, body, timeout)

    def lose_copy(self):
        """The copy is gone and GPU1 has no room to load it again."""
        self.devices[1]["free"] = 0
        return self.active.pop()

    def block(self, model, action):
        gate = self.blocked[(model, action)] = (threading.Event(), threading.Event())
        self.addCleanup(gate[1].set)
        return gate

    def start(self, function, *arguments, **options):
        """Run in another thread; the returned call waits for the result."""
        results, errors = [], []

        def run():
            try:
                results.append(function(*arguments, **options))
            except Exception as error:
                errors.append(error)

        thread = threading.Thread(target=run, daemon=True)
        thread.start()

        def finish(timeout=WAIT):
            thread.join(timeout)
            self.assertFalse(thread.is_alive(), "the operation is still waiting")
            if errors:
                raise errors[0]
            return results[0]

        finish.thread = thread
        return finish

    def request(self, task, runtime_data="", **options):
        messages = [dict(role="system", content=SYSTEM)]
        if runtime_data:
            messages.append(dict(role="user", content=runtime_data))
        return dict(options, messages=[*messages, dict(role="user", content=task)], tools=[])

    def prepare(self, key, request=None, **options):
        return self.manager.agent_prepare(self.base, key, key + "-id", "parent-id",
            "prefix" if request else None, request, **options)

    def snapshot(self, model, key):
        return self.directory / (self.cache._identity(model, key) + ".bin")

    def tokens(self, model, key):
        return "".join(map(chr, NativeSessionCache._snapshot_tokens(self.snapshot(model, key))))

    def count(self, model, action):
        return self.calls.count((model, action))


class SharedPrefixTests(NativePair):
    def test_first_child_evaluates_the_prefix_once_and_the_next_children_copy_it(self):
        expected = "<system>" + SYSTEM + "<user>"
        first = self.prepare("a", self.request("Prüfe A"))
        self.assertEqual(("restored", len(expected), "created", len(expected)), tuple(first[name] for name in (
            "cacheStatus", "cachedTokens", "prefixStatus", "prefixTokens")))
        self.assertEqual(expected, self.tokens(self.child, "prefix"))
        self.assertEqual(expected, self.tokens(self.child, "a"))
        self.assertEqual(expected, "".join(map(chr, self.slots[self.child])))
        second = self.prepare("b", self.request("Andere Aufgabe"))
        self.assertEqual(("restored", len(expected), "reused"), tuple(second[name] for name in (
            "cacheStatus", "cachedTokens", "prefixStatus")))
        self.assertEqual(1, self.count(self.child, "completion"))
        # Nothing of this touched the main instance.
        self.assertEqual(0, sum(self.count(self.base, action) for action in ("completion", "save", "restore", "erase")))

    def test_base_snapshot_is_an_exact_prefix_of_every_childs_first_prompt(self):
        for key, task in (("a", "0"), ("b", "A"), ("c", ""), ("d", "0A")):
            request = self.request(task)
            self.prepare(key, request)
            prompt = self.router("apply-template", dict(request, model=self.child, add_generation_prompt=True))["prompt"]
            self.assertTrue(prompt.startswith(self.tokens(self.child, key)), task)

    def test_volatile_data_before_the_task_converges_to_the_common_prefix(self):
        # The agent id stands in a message of its own, which the first child alone cannot recognise as volatile.
        self.prepare("a", self.request("Aufgabe", "Laufzeitdaten: agent-1"))
        second = self.prepare("b", self.request("Aufgabe", "Laufzeitdaten: agent-2"))
        common = "<system>" + SYSTEM + "<user>Laufzeitdaten: agent-"
        self.assertEqual(("created", len(common)), (second["prefixStatus"], second["prefixTokens"]))
        self.assertEqual(common, self.tokens(self.child, "b"))
        third = self.prepare("c", self.request("Aufgabe", "Laufzeitdaten: agent-3"))
        self.assertEqual(("reused", len(common)), (third["prefixStatus"], third["cachedTokens"]))
        self.assertEqual(2, self.count(self.child, "completion"))

    def test_media_in_the_task_never_enters_the_prefix(self):
        request = self.request([dict(type="image_url", image_url=dict(url="data:")), dict(type="text", text="Bild prüfen")])
        result = self.prepare("a", request)
        self.assertEqual("created", result["prefixStatus"])
        self.assertEqual("<system>" + SYSTEM + "<user>", self.tokens(self.child, "a"))
        early = self.request("Aufgabe")
        early["messages"].insert(1, dict(role="user", content=[dict(type="image_url", image_url={})]))
        self.assertEqual("reused", self.prepare("b", early)["prefixStatus"])

    def test_a_resumed_history_without_a_snapshot_shares_only_the_part_before_its_task(self):
        request = self.request("Erste Aufgabe")
        request["messages"] += [dict(role="assistant", content="Antwort"), dict(role="user", content="Weiter")]
        self.prepare("a", request)
        self.assertEqual("<system>" + SYSTEM + "<user>", self.tokens(self.child, "prefix"))

    def test_short_prefix_and_missing_prefix_start_cold(self):
        short = dict(messages=[dict(role="system", content="kurz"), dict(role="user", content="Aufgabe")])
        self.assertEqual(("miss", 0, "skipped"), tuple(self.prepare("a", short)[name] for name in (
            "cacheStatus", "cachedTokens", "prefixStatus")))
        plain = self.prepare("b")
        self.assertEqual("miss", plain["cacheStatus"])
        self.assertNotIn("prefixStatus", plain)
        self.assertEqual(0, self.count(self.child, "completion"))

    def test_invalid_prefix_requests_are_recorded_and_never_fail_the_child(self):
        for index, request in enumerate(("text", dict(messages=[]), dict(messages=["x"]),
                                         dict(messages=[dict(role="system", content=SYSTEM)]))):
            with self.subTest(request=request):
                result = self.prepare(f"child-{index}", request)
                self.assertEqual(("miss", "unavailable"), (result["cacheStatus"], result["prefixStatus"]))
        self.assertIn("childPrefix", (self.directory / "events.jsonl").read_text(encoding="utf-8"))

    def test_failed_prefill_leaves_an_empty_slot_and_no_files(self):
        def fail(body, cancelled):
            self.slots[body["model"]] = body["prompt"][:50]
            raise PreparationTimeoutError("no progress")

        self.cache.prepare_completion = fail
        result = self.prepare("a", self.request("Aufgabe"))
        self.assertTrue(result["allowed"])
        self.assertEqual(("miss", 0, "unavailable", "no progress"), tuple(result[name] for name in (
            "cacheStatus", "cachedTokens", "prefixStatus", "prefixDetail")))
        self.assertEqual([], self.slots[self.child])
        self.assertEqual([], [*self.directory.glob("*.bin"), *self.directory.glob("*.pending")])
        self.assertEqual("a", self.cache.resident[self.child]["key"])

    def test_cancelled_prefill_raises_and_leaves_no_partial_state(self):
        self.cache.prepare_completion = lambda body, cancelled: (_ for _ in ()).throw(PreparationCancelledError("gone"))
        with self.assertRaises(PreparationCancelledError):
            self.prepare("a", self.request("Aufgabe"))
        self.assertNotIn(self.child, self.cache.resident)
        self.assertEqual([], [*self.directory.glob("*.bin"), *self.directory.glob("*.pending")])

    def interrupt_in_batch(self):
        """The caller goes away while llama is inside a batch; the returned event ends that batch."""
        finished = threading.Event()

        def router(path, body=None, timeout=15):
            result = self.router(path, body, timeout)
            if path.startswith("slots?") and self.slots[self.child]:
                result[0]["is_processing"] = not finished.is_set()
            return result

        def prefill(body, cancelled):
            self.slots[body["model"]] = body["prompt"][:50]
            raise PreparationCancelledError("gone")

        self.cache.router, self.cache.prepare_completion = router, prefill
        self.addCleanup(finished.set)
        return finished

    def test_a_cancelled_prefill_keeps_the_instance_until_its_batch_has_ended(self):
        finished = self.interrupt_in_batch()
        with patch.object(session_cache, "INTERRUPTED_SAVE_IDLE_SECONDS", 0.1):
            prepare = self.start(self.prepare, "a", self.request("Aufgabe"))
            time.sleep(0.4)
            following = self.start(self.manager.session_prepare, self.child, "next")
            time.sleep(0.1)
            self.assertTrue(prepare.thread.is_alive() and following.thread.is_alive())
            finished.set()
            with self.assertRaises(PreparationCancelledError):
                prepare()
            self.assertEqual("miss", following()["status"])
        self.assertEqual([], self.slots[self.child])

    def test_a_stopping_runtime_does_not_wait_for_an_interrupted_batch(self):
        self.interrupt_in_batch()
        prepare = self.start(self.prepare, "a", self.request("Aufgabe"))
        time.sleep(0.1)
        self.assertTrue(prepare.thread.is_alive())
        self.manager.stopping.set()
        with self.assertRaises(PreparationCancelledError):
            prepare()

    def test_a_cancelled_caller_changes_nothing(self):
        with self.assertRaises(PreparationCancelledError):
            self.prepare("a", self.request("Aufgabe"), cancelled=lambda: True)
        self.assertEqual([], self.calls)

    def test_generated_or_wrong_tokens_and_inconsistent_accounting_never_become_a_snapshot(self):
        def native(change=lambda tokens: tokens, sampled=1, missing=0):
            def completion(body, cancelled):
                self.slots[body["model"]] = change(list(body["prompt"]))
                return dict(tokens_predicted=sampled, timings=dict(cache_n=0, prompt_n=len(body["prompt"]) - missing))
            return completion

        for name, completion in (("generated", native(lambda tokens: [*tokens, 7])), ("sampled", native(sampled=2)),
                                 ("corrupt", native(lambda tokens: [*tokens[:-1], 7])), ("accounting", native(missing=1))):
            with self.subTest(name):
                self.cache.prepare_completion = completion
                result = self.prepare(name, self.request("Aufgabe"))
                self.assertEqual(("miss", "unavailable"), (result["cacheStatus"], result["prefixStatus"]))
                self.assertEqual([], self.slots[self.child])
                self.assertEqual([], [*self.directory.glob("*.bin"), *self.directory.glob("*.pending")])

    def test_a_failed_prefill_keeps_the_previous_sessions_snapshot(self):
        for failure in (PreparationTimeoutError("no progress"), RuntimeError("native stream lost")):
            with self.subTest(type(failure).__name__):
                self.manager.session_prepare(self.child, "previous")
                self.slots[self.child] = [1, 2, 3]

                def interrupted(body, cancelled):
                    self.slots[body["model"]] = body["prompt"][:50]
                    raise failure

                self.cache.prepare_completion = interrupted
                self.assertEqual("miss", self.prepare(type(failure).__name__, self.request("Aufgabe"))["cacheStatus"])
                self.assertEqual("restored", self.manager.session_prepare(self.child, "previous")["status"])
                self.assertEqual([1, 2, 3], self.slots[self.child])

    def test_no_prefix_is_evaluated_over_a_session_that_cannot_be_saved(self):
        self.manager.session_prepare(self.child, "previous")
        self.slots[self.child] = [1, 2, 3]

        def router(path, body=None, timeout=15):
            if "action=save" in path:
                raise OSError("previous session cannot be saved")
            return self.router(path, body, timeout)

        self.cache.router = router
        result = self.prepare("a", self.request("Aufgabe"))
        self.assertEqual("unavailable", result["prefixStatus"])
        self.assertIn("previous session cannot be saved", result["prefixDetail"])
        self.assertEqual(0, self.count(self.child, "completion"))
        self.assertEqual([1, 2, 3], self.slots[self.child])

    def test_a_failed_restore_of_the_copied_prefix_still_lets_the_child_start(self):
        def router(path, body=None, timeout=15):
            if "action=restore" in path:
                raise RuntimeError("restore failed")
            return self.router(path, body, timeout)

        self.cache.router = router
        result = self.prepare("a", self.request("Aufgabe"))
        self.assertTrue(result["allowed"])
        self.assertEqual(("unavailable", 0, "restore failed"), tuple(result[name] for name in (
            "cacheStatus", "cachedTokens", "detail")))
        self.assertEqual("a", self.cache.resident[self.child]["key"])

    def test_a_corrupt_base_snapshot_is_replaced(self):
        self.snapshot(self.child, "prefix").write_bytes(b"broken")
        self.assertEqual("created", self.prepare("a", self.request("Aufgabe"))["prefixStatus"])
        self.assertEqual("<system>" + SYSTEM + "<user>", self.tokens(self.child, "prefix"))

    def test_the_session_in_the_slot_is_saved_before_the_prefix_replaces_it(self):
        self.manager.session_prepare(self.child, "previous")
        self.slots[self.child] = [1, 2, 3]
        self.prepare("a", self.request("Aufgabe"))
        self.assertEqual([1, 2, 3], NativeSessionCache._snapshot_tokens(self.snapshot(self.child, "previous")))

    def test_sequential_child_saves_the_paused_main_session_and_uses_a_prefix_of_its_own_instance(self):
        self.lose_copy()  # only the main instance is loaded
        self.manager.session_prepare(self.base, "parent")
        self.slots[self.base] = [1, 2, 3]
        result = self.prepare("a", self.request("Aufgabe"))
        self.assertEqual(("sequential", self.base, 0, "restored", "created"), tuple(result[name] for name in (
            "executionMode", "instanceId", "gpuIndex", "cacheStatus", "prefixStatus")))
        self.assertEqual("restored", self.manager.session_prepare(self.base, "parent")["status"])
        self.assertEqual([1, 2, 3], self.slots[self.base])
        self.assertEqual([], self.loads)

    def test_a_child_with_own_progress_is_never_reset_to_the_prefix(self):
        self.prepare("a", self.request("Aufgabe"))
        progress = [*self.slots[self.child], 7, 8, 9]
        self.slots[self.child] = progress
        self.manager.session_save(self.child, "a", new_tokens=3)
        self.assertEqual("resident", self.prepare("a", self.request("Aufgabe"))["cacheStatus"])
        self.manager.session_prepare(self.child, "other")
        self.assertEqual("restored", self.prepare("a", self.request("Aufgabe"))["cacheStatus"])
        self.assertEqual(progress, self.slots[self.child])

    def test_pruning_keeps_pinned_files_and_treats_an_unused_prefix_as_ordinary(self):
        self.prepare("a", self.request("Aufgabe"))
        self.manager.session_prepare(self.child, None)
        base = self.snapshot(self.child, "prefix")
        self.cache.maximum_bytes = 1
        with self.cache._pin(base.name):
            with self.assertRaises(OSError):
                self.cache._prune()
            self.assertTrue(base.is_file())
        self.cache._prune()
        self.assertFalse(base.is_file())


class SiblingSnapshotTests(NativePair):
    def progress(self, model, key, tokens):
        self.manager.session_prepare(model, key, key + "-id", "parent-id")
        self.slots[model] = list(tokens)
        self.assertEqual("saved", self.manager.session_save(model, key)["status"])

    def test_a_child_continues_from_the_snapshot_it_left_on_the_other_instance(self):
        self.progress(self.child, "a", range(1, 60))
        self.lose_copy()
        result = self.prepare("a", self.request("Aufgabe"))
        self.assertEqual((self.base, "restored", 59), tuple(result[name] for name in (
            "instanceId", "cacheStatus", "cachedTokens")))
        self.assertNotIn("prefixStatus", result)
        self.assertEqual(0, self.count(self.base, "completion"))
        # The child has moved: only one instance holds its state.
        self.assertFalse(self.snapshot(self.child, "a").exists())
        self.assertNotIn(self.child, self.cache.resident)

    def test_a_child_that_returns_to_the_copy_brings_its_newest_state(self):
        copy = self.active[-1]
        self.progress(self.child, "a", range(1, 101))
        free = self.devices[1]["free"]
        self.lose_copy()
        self.assertEqual(100, self.prepare("a")["cachedTokens"])
        self.slots[self.base] = list(range(1, 5001))
        self.assertEqual("saved", self.manager.session_save(self.base, "a")["status"])
        # The copy stayed resident all the time and its slot still holds the old tokens.
        self.active.append(copy)
        self.devices[1]["free"] = free
        self.assertEqual(100, len(self.slots[self.child]))
        result = self.prepare("a")
        self.assertEqual((self.child, "restored", 5000), tuple(result[name] for name in (
            "instanceId", "cacheStatus", "cachedTokens")))

    def test_the_sibling_is_found_after_a_restart_that_never_loaded_the_copy(self):
        self.manager.placements.update({self.base: "CUDA0", self.child: "CUDA1"})
        self.progress(self.child, "a", range(1, 60))
        self.manager.placements.pop(self.child)
        self.lose_copy()
        self.assertEqual("restored", self.prepare("a")["cacheStatus"])

    def test_an_incompatible_sibling_snapshot_is_not_adopted(self):
        self.progress(self.child, "a", range(1, 60))
        self.lose_copy()
        self.cache.fingerprint = lambda model: dict(files="new", placement=None)
        self.assertEqual("miss", self.prepare("a")["cacheStatus"])

    def test_the_prefix_itself_is_adopted_from_the_other_instance(self):
        self.prepare("a", self.request("Aufgabe"))
        self.lose_copy()
        result = self.prepare("b", self.request("Andere"))
        self.assertEqual(("reused", "restored"), (result["prefixStatus"], result["cacheStatus"]))
        self.assertEqual(0, self.count(self.base, "completion"))


class DiscardTests(NativePair):
    def test_discard_drops_owner_and_files_on_both_instances_without_a_tombstone(self):
        for model in (self.child, self.base):
            self.manager.session_prepare(model, "a", "a-id", "parent-id")
            self.slots[model] = [1, 2, 3]
            self.manager.session_save(model, "a")
        self.manager.session_prepare(self.base, "parent", "parent-id")
        saves = self.count(self.child, "save")
        result = self.manager.session_discard(self.child, "a")
        self.assertEqual(("discarded", 2), (result["status"], result["removedSnapshots"]))
        self.assertEqual(saves, self.count(self.child, "save"))
        self.assertNotIn(self.child, self.cache.resident)
        self.assertEqual("parent", self.cache.resident[self.base]["key"])
        self.assertFalse(self.snapshot(self.child, "a").exists() or self.snapshot(self.base, "a").exists())
        self.assertFalse(any(owner["sessionKey"] == "a" for owner in self.cache.owners.values()))
        self.assertEqual(("discarded", 0), tuple(self.manager.session_discard(self.child, "a")[name]
                                               for name in ("status", "removedSnapshots")))
        self.assertEqual("miss", self.manager.session_prepare(self.child, "a", "a-id", "parent-id")["status"])

    def test_a_save_running_on_the_other_instance_cannot_bring_a_discarded_session_back(self):
        self.manager.session_prepare(self.base, "a")
        self.slots[self.base] = [1, 2, 3]
        entered, release = self.block(self.base, "save")
        save = self.start(self.manager.session_save, self.base, "a")
        self.assertTrue(entered.wait(WAIT))
        self.assertEqual("discarded", self.start(self.manager.session_discard, self.child, "a")()["status"])
        release.set()
        self.assertEqual("discarded", save()["reason"])
        self.assertFalse(self.snapshot(self.base, "a").exists())
        self.assertEqual([], list(self.directory.glob("*.pending")))

    def test_discard_works_after_the_model_left_the_catalog(self):
        self.manager.session_prepare(self.child, "a")
        self.slots[self.child] = [1, 2, 3]
        self.manager.session_save(self.child, "a")
        path = self.snapshot(self.child, "a")
        self.model["path"].unlink()
        self.assertEqual(1, self.manager.session_discard(self.child, "a")["removedSnapshots"])
        self.assertFalse(path.exists())

    def test_control_endpoints_carry_the_discard_and_prefix_fields(self):
        server = catalog.start_gpu_control(self.manager, "127.0.0.1", 0)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

        def post(path, body):
            connection = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=WAIT)
            self.addCleanup(connection.close)
            connection.request("POST", path, json.dumps(body), {"Content-Type": "application/json"})
            response = connection.getresponse()
            return response.status, json.loads(response.read())

        status, prepared = post("/agents/prepare", dict(model=self.base, childSessionCacheKey="a", childSessionId="a-id",
            parentSessionId="parent-id", prefixKey="prefix", prefixRequest=self.request("Aufgabe"),
            instanceId=self.child, contextLength=4096))
        self.assertEqual((200, "parallel", self.child, 1, "restored", "created"), (status, *(prepared[name] for name in (
            "executionMode", "instanceId", "gpuIndex", "cacheStatus", "prefixStatus"))))
        status, elsewhere = post("/agents/prepare", dict(model=self.base, childSessionCacheKey="b", instanceId=self.base))
        self.assertEqual((200, self.child, False), (status, elsewhere["instanceId"], "cacheStatus" in elsewhere))
        self.assertEqual((200, "discarded"), (lambda code, body: (code, body["status"]))(
            *post("/sessions/discard", dict(model=self.child, sessionKey="a"))))
        self.assertEqual(500, post("/sessions/discard", dict(model=self.child))[0])


class InstanceLockTests(NativePair):
    def blocked_child_prefill(self):
        entered, release = self.block(self.child, "completion")
        prepare = self.start(self.prepare, "a", self.request("Aufgabe"))
        self.assertTrue(entered.wait(WAIT))
        return prepare, release

    def test_a_blocked_gpu1_prefill_delays_nothing_the_main_agent_needs(self):
        prepare, release = self.blocked_child_prefill()
        self.assertEqual("miss", self.start(self.manager.session_prepare, self.base, "main")()["status"])
        self.slots[self.base] = [1, 2, 3]
        self.assertEqual("saved", self.start(self.manager.session_save, self.base, "main")()["status"])
        self.assertEqual("idle", self.start(self.manager.session_barrier, self.base)()["status"])
        loaded = self.start(self.manager.load, self.base)()
        self.assertEqual((True, True), (loaded["reused"], loaded["subagent"]["loaded"]))
        self.assertEqual("parallel", self.start(self.manager.agent_status, self.base)()["executionMode"])
        self.manager.preset.write_text("")
        writer = self.start(self.manager.refresh)  # presets that really change wait, without holding the main lock
        time.sleep(0.1)
        self.assertTrue(writer.thread.is_alive())
        self.assertEqual("resident", self.start(self.manager.session_prepare, self.base, "main")()["status"])
        self.assertTrue(prepare.thread.is_alive())
        release.set()
        self.assertEqual("restored", prepare()["cacheStatus"])
        writer()
        self.start(self.manager.refresh)()
        self.assertEqual([], self.loads)

    def test_blocked_main_work_does_not_delay_the_subagent(self):
        self.manager.session_prepare(self.base, "main")
        self.slots[self.base] = [1, 2, 3]
        entered, release = self.block(self.base, "save")
        save = self.start(self.manager.session_save, self.base, "main")
        self.assertTrue(entered.wait(WAIT))
        self.assertEqual("created", self.start(self.prepare, "a", self.request("Aufgabe"))()["prefixStatus"])
        self.assertTrue(self.start(self.manager.load, self.child)()["reused"])
        self.assertEqual("discarded", self.start(self.manager.session_discard, self.child, "a")()["status"])
        self.assertTrue(save.thread.is_alive())
        release.set()
        self.assertEqual("saved", save()["status"])

    def test_exclusive_operations_wait_for_both_instances_and_block_neither_meanwhile(self):
        prepare, release = self.blocked_child_prefill()
        delete = self.start(self.manager.session_delete, ["unrelated"], [])
        reset = self.start(self.manager.session_reset_epoch, "epoch-1")
        time.sleep(0.2)
        self.assertTrue(delete.thread.is_alive() and reset.thread.is_alive())
        self.assertEqual("miss", self.start(self.manager.session_prepare, self.base, "main")()["status"])
        release.set()
        self.assertEqual("restored", prepare()["cacheStatus"])
        self.assertEqual("deleted", delete()["status"])
        self.assertEqual("reset", reset()["status"])
        self.assertEqual({}, self.manager.locks._holders)

    def test_a_load_that_waits_for_gpu1_ends_when_its_requester_is_gone(self):
        prepare, release = self.blocked_child_prefill()
        gone = threading.Event()
        load = self.start(self.manager.load, self.base, 4096, gone.is_set)  # another context: a real reload
        time.sleep(0.1)
        self.assertTrue(load.thread.is_alive())
        gone.set()
        with self.assertRaises(PreparationCancelledError):
            load()
        release.set()
        prepare()
        self.assertEqual([], self.loads)

    def test_stop_saves_the_main_session_first_and_cancels_a_running_preparation(self):
        self.manager.session_prepare(self.base, "main")
        self.slots[self.base] = [1, 2, 3]
        entered = threading.Event()

        def prefill(body, cancelled):
            entered.set()
            deadline = time.monotonic() + WAIT
            while not cancelled():
                self.assertLess(time.monotonic(), deadline)
                time.sleep(0.01)
            raise PreparationCancelledError("stopping")

        self.cache.prepare_completion = prefill
        prepare = self.start(self.prepare, "a", self.request("Aufgabe"))
        self.assertTrue(entered.wait(WAIT))
        stopped = []
        self.start(self.manager.save_sessions, lambda: stopped.append(dict(self.manager.locks._holders)))()
        self.assertEqual([{"main", "copy"}], [set(holders) for holders in stopped])
        self.assertTrue(self.snapshot(self.base, "main").is_file())
        with self.assertRaises(PreparationCancelledError):
            prepare()

    def test_locks_are_reentrant_and_refuse_the_order_that_could_deadlock(self):
        locks = catalog.InstanceLocks()
        with locks.exclusive(), locks.instance(self.base), locks.instance(self.child), locks.exclusive():
            pass
        with locks.instance(self.base), locks.exclusive():
            pass
        with locks.instance(self.child):
            with self.assertRaisesRegex(RuntimeError, "before its copy"):
                with locks.exclusive():
                    pass
        self.assertEqual({}, locks._holders)

    def test_both_instances_share_ledger_journal_and_pruning_under_load(self):
        self.cache.maximum_bytes = 60_000  # a few snapshots: every save prunes the other instance's old ones
        stop = time.monotonic() + 2
        failures = []

        def work(model):
            number = 0
            while time.monotonic() < stop:
                number += 1
                key = f"{model}-{number % 9}"
                prepared = self.manager.session_prepare(model, key)
                self.slots[model] = list(range(1, 1500))
                saved = self.manager.session_save(model, key, new_tokens=5)
                if prepared["status"] == "unavailable" or saved["status"] != "saved":
                    failures.append((prepared, saved))
                if number % 5 == 0:
                    self.manager.session_discard(model, key)
                if number % 11 == 0:
                    self.manager.session_delete([f"nobody-{model}-{number}"], [])
            return number

        for finish in [self.start(work, model) for model in (self.base, self.child)]:
            self.assertGreater(finish(WAIT * 3), 5)
        self.assertEqual([], failures[:3])
        json.loads((self.directory / "ownership.json").read_text(encoding="utf-8"))
        for line in (self.directory / "events.jsonl").read_text(encoding="utf-8").splitlines():
            json.loads(line)

    @unittest.skipUnless(os.name == "nt", "only Windows refuses to replace an open file")
    def test_a_snapshot_that_the_other_instance_still_reads_is_replaced_once_it_is_free(self):
        self.manager.session_prepare(self.base, "main")
        self.slots[self.base] = [1, 2, 3]
        self.manager.session_save(self.base, "main")
        self.manager.session_prepare(self.base, "main")
        self.slots[self.base] = [1, 2, 3, 4]
        with self.snapshot(self.base, "main").open("rb"):
            save = self.start(self.manager.session_save, self.base, "main")
            time.sleep(0.2)
            self.assertTrue(save.thread.is_alive())
        self.assertEqual("saved", save()["status"])
        self.assertEqual([1, 2, 3, 4], NativeSessionCache._snapshot_tokens(self.snapshot(self.base, "main")))


if __name__ == "__main__":
    unittest.main()
