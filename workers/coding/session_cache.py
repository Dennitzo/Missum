"""Best-effort native KV snapshots. Conversation history remains authoritative.

Only opaque, hashed keys become filenames. llama.cpp validates restored state and
still compares prompt tokens before reusing it. No model is loaded by this module.

Threads: the caller holds the lock of the native instance whose slot an operation
uses (catalog.InstanceLocks), so both instances work here at the same time.
``_state`` guards what they share: the ownership ledger, the event journal, the
snapshot directory's pruning and pins, and dropping a resident owner. It is a leaf
lock: never held across a router call, a snapshot copy or another lock.
"""
from collections import Counter
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import threading
import time
import urllib.parse
import uuid


# A Stop arrives while llama is inside a prompt batch. Large models process a
# 2048-token batch in tens of seconds, so the slot reports is_processing long
# after the client disconnected. The gateway keeps its turn gate until this save
# returns; waiting here costs nothing the follow-up prompt would not wait for
# anyway (the single slot cannot start it earlier) and keeps the snapshot exact.
INTERRUPTED_SAVE_IDLE_SECONDS = 90.0
PREPARATION_IDLE_SECONDS = 300.0
# llama.cpp reports prompt progress only after a whole batch. Right after a model load the first batch of a large,
# partly CPU-offloaded model also pages its weights in from disk: observed 215-230 s for 2048 tokens, and more
# than five minutes for DeepSeek-V4.1-Flash, which the old five-minute budget cancelled mid-batch. Until the
# first batch has advanced, preparation may therefore stay silent this long.
PREPARATION_FIRST_PROGRESS_SECONDS = 30 * 60.0
# After that a stall is several times the slowest batch seen so far, never less than the idle budget.
PREPARATION_STALL_FACTOR = 3.0
# A cancelled prefill stops only after llama finishes its current batch; the barrier waits that long.
PREPARATION_DRAIN_SECONDS = PREPARATION_FIRST_PROGRESS_SECONDS
PREPARATION_MAXIMUM_SECONDS = 2 * 60 * 60.0
# Checkpoint only long uncached portions. Each checkpoint writes the entire KV
# prefix, so short intervals can turn a long prefill into quadratic disk I/O.
PREFILL_CHECKPOINT_TOKENS = 65536
# Tool turns inside an agent loop: save only after this much new work or time.
DEFERRED_SAVE_TOKENS = 24576
DEFERRED_SAVE_SECONDS = 600.0
# Shorter shared child prefixes are evaluated faster than a base snapshot is written, copied and restored.
SHARED_PREFIX_MINIMUM_TOKENS = 1024
# Stand-ins for the task text: they start differently, so their common tokens end before any task text.
SHARED_PREFIX_PROBES = ("0", "A")
# Windows refuses to replace a snapshot while the other instance still copies it. Retry every 50 ms for ten seconds.
PUBLISH_ATTEMPTS = 200
SUBAGENT_SUFFIX = "@subagent"
# Native versions 3 and 4 retain the same leading token payload layout. Their
# KV tensors differ and remain bound to the native binary/model fingerprint;
# accepting this header for bounded inspection does not make KV interchangeable.
NATIVE_SEQUENCE_TOKEN_LAYOUT_VERSIONS = (3, 4)


class PreparationCancelledError(RuntimeError):
    pass


class PreparationTimeoutError(TimeoutError):
    pass


class PreparationProgress:
    """Only advancing native token counts extend the preparation idle budget.

    Until the first batch has advanced (a first report may only state the cached prefix), the budget is
    PREPARATION_FIRST_PROGRESS_SECONDS; afterwards PREPARATION_STALL_FACTOR times the slowest batch interval,
    at least PREPARATION_IDLE_SECONDS.
    """
    def __init__(self, total, cancelled=None, clock=None, report=None):
        self.total, self.cancelled = total, cancelled
        self.report = report
        self.clock = clock or time.monotonic
        self.started = self.updated = self.clock()
        self.processed = -1
        self.first_reported = None
        self.slowest_batch = 0.0

    def idle_budget(self):
        if self.first_reported is None or self.processed <= self.first_reported:
            return PREPARATION_FIRST_PROGRESS_SECONDS
        return max(PREPARATION_IDLE_SECONDS, PREPARATION_STALL_FACTOR * self.slowest_batch)

    def check(self):
        if self.cancelled and self.cancelled():
            raise PreparationCancelledError("Subagent preparation was cancelled by its caller")
        now = self.clock()
        if now - self.started >= PREPARATION_MAXIMUM_SECONDS:
            raise PreparationTimeoutError("Subagent preparation exceeded its two-hour maximum")
        budget = self.idle_budget()
        if now - self.updated >= budget:
            raise PreparationTimeoutError(f"Native preparation made no token progress for {int(budget)} seconds")

    def observe(self, event):
        self.check()
        progress = event.get("prompt_progress")
        if not isinstance(progress, dict):
            return
        processed = progress.get("processed")
        if type(processed) is int and self.processed < processed <= self.total:
            now = self.clock()
            if self.first_reported is None:
                self.first_reported = processed
            elif self.processed > self.first_reported:
                # The cold first batch (weights paged in from disk) is not a measure for the following ones.
                self.slowest_batch = max(self.slowest_batch, now - self.updated)
            self.processed = processed
            self.updated = now
            if self.report:
                self.report(processed)


class NativeSessionCache:
    def __init__(self, directory, router, fingerprint, maximum_bytes=64 * 1024**3,
                 free_reserve=4 * 1024**3, estimate_bytes=None, prepare_completion=None,
                 fingerprint_aliases=None, measured=None, stopping=None):
        self.directory = Path(directory).resolve()
        # Called with (model, saved tokens, bytes) after every written snapshot: a KV measurement of this build.
        self.measured = measured
        self.directory.mkdir(parents=True, exist_ok=True)
        self.router, self.fingerprint = router, fingerprint
        # Earlier fingerprints of the same loaded configuration (a single-GPU model used to be
        # keyed by its GPU index). Their snapshots are adopted instead of evaluated again.
        self.fingerprint_aliases = fingerprint_aliases
        self.maximum_bytes, self.free_reserve = maximum_bytes, free_reserve
        self.estimate_bytes = estimate_bytes
        self.prepare_completion = prepare_completion
        # Tells whether the runtime is shutting down; nobody waits for a native batch then.
        self.stopping = stopping
        self.resident = {}
        self.owners = {}
        self.deleted_keys = set()
        self.deleted_sessions = set()
        self.lifecycle_error = None
        self.save_progress = {}
        self._state = threading.RLock()
        # File names in use by a running operation, which the other instance's pruning must keep.
        self._pins = Counter()
        self._read_ownership()

    @contextmanager
    def _pin(self, *names):
        with self._state:
            self._pins.update(names)
        try:
            yield
        finally:
            with self._state:
                self._pins.subtract(names)
                self._pins += Counter()

    @staticmethod
    def _sibling(model):
        """The other instance of the same model: the GPU0 main instance or its GPU1 copy."""
        base = model.removesuffix(SUBAGENT_SUFFIX)
        return base if base != model else model + SUBAGENT_SUFFIX

    @staticmethod
    def _identity_of(model, canonical_key, fingerprint):
        return hashlib.sha256(json.dumps([model, canonical_key, fingerprint], sort_keys=True).encode()).hexdigest()

    @staticmethod
    def _canonical_key(key):
        if isinstance(key, str) and re.fullmatch(r"missum-session-v2-[0-9a-f]{64}", key):
            return "go-session-v2-" + key[len("missum-session-v2-"):]
        return key

    def _read_ownership(self):
        path = self.directory / "ownership.json"
        if not path.exists():
            return
        try:
            value = json.loads(path.read_text(encoding="utf-8"))
            if not isinstance(value, dict) or value.get("version") != 1 or not isinstance(value.get("entries"), dict):
                raise ValueError("Invalid native cache ownership ledger")
            self.owners = {identity: entry for identity, entry in value["entries"].items()
                           if re.fullmatch(r"[0-9a-f]{64}", identity)
                           and isinstance(entry, dict) and any(isinstance(entry.get(field), str)
                               for field in ("sessionKey", "sessionId", "parentSessionId"))}
            if not isinstance(value.get("deletedSessionKeys", []), list) or not isinstance(value.get("deletedSessionIds", []), list):
                raise ValueError("Invalid native cache deletion tombstones")
            self.deleted_keys = set(value.get("deletedSessionKeys", []))
            self.deleted_sessions = set(value.get("deletedSessionIds", []))
            if any(not isinstance(item, str) for item in self.deleted_keys | self.deleted_sessions):
                raise ValueError("Invalid native cache deletion tombstones")
        except (OSError, ValueError, TypeError) as error:
            # A damaged ledger must never revive deleted state. Inference can
            # continue cold, but snapshot reuse/writes wait for ledger repair.
            self.lifecycle_error = str(error)

    def _write_ownership(self):
        target = self.directory / "ownership.json"
        temporary = self.directory / ("ownership." + uuid.uuid4().hex + ".pending")
        try:
            with temporary.open("w", encoding="utf-8") as stream:
                json.dump(dict(version=1, entries=self.owners,
                               deletedSessionKeys=sorted(self.deleted_keys),
                               deletedSessionIds=sorted(self.deleted_sessions)), stream, sort_keys=True)
                stream.flush()
                os.fsync(stream.fileno())
            temporary.replace(target)
        finally:
            temporary.unlink(missing_ok=True)

    def _remember(self, model, key, identity, session_id=None, parent_session_id=None):
        if self.lifecycle_error:
            raise RuntimeError("Native cache ownership is unavailable: " + self.lifecycle_error)
        if key is None:
            return
        key = self._canonical_key(key)
        with self._state:
            if key in self.deleted_keys or session_id in self.deleted_sessions or parent_session_id in self.deleted_sessions:
                raise ValueError("Native cache session was deleted")
            entry = dict(self.owners.get(identity, {}), model=model, sessionKey=key)
            if session_id is not None and entry.get("sessionId") not in (None, session_id):
                raise ValueError("Native cache key is already bound to a different session owner")
            if session_id is not None and entry.get("sessionId") != session_id:
                if any(owner.get("sessionId") not in (None, session_id)
                       for owner in self.owners.values() if self._canonical_key(owner.get("sessionKey")) == key):
                    raise ValueError("Native cache key is already bound to a different session owner")
            if (parent_session_id is not None and entry.get("parentSessionId") not in (None, parent_session_id)):
                raise ValueError("Native cache session is already bound to a different parent owner")
            for name, value in (("sessionId", session_id), ("parentSessionId", parent_session_id)):
                if value is not None:
                    if not isinstance(value, str) or not 1 <= len(value) <= 2048:
                        raise ValueError("Invalid native cache owner")
                    entry[name] = value
            if entry.get("sessionId") in self.deleted_sessions or entry.get("parentSessionId") in self.deleted_sessions:
                raise ValueError("Native cache session was deleted")
            if self.owners.get(identity) != entry:
                self.owners[identity] = entry
                self._write_ownership()

    def delete(self, session_ids=(), session_keys=(), known_models=()):
        """Erase only the selected logical owners, including all delegated children.

        Tombstones commit before files or resident slots are touched. A delayed
        cancelled turn therefore cannot recreate its snapshot after deletion.
        Fingerprint/model revisions remain addressable through the owner ledger.
        """
        if self.lifecycle_error:
            raise RuntimeError("Native cache ownership is unavailable: " + self.lifecycle_error)
        if not isinstance(session_ids, (list, tuple)) or not isinstance(session_keys, (list, tuple)):
            raise ValueError("Cache deletion requires owner/key lists")
        if not 0 < len(session_ids) + len(session_keys) <= 4096:
            raise ValueError("Cache deletion requires 1..4096 owners/keys")
        if any(not isinstance(item, str) or not 1 <= len(item) <= 2048 for item in (*session_ids, *session_keys)):
            raise ValueError("Invalid native cache deletion owner")
        selected_sessions = set(session_ids)
        selected_keys = {self._canonical_key(key) for key in session_keys}
        # Metadata is a second ownership record, including snapshots recovered
        # after a ledger write failed. Never turn arbitrary JSON paths into files.
        for path in self.directory.glob("*.json"):
            if not re.fullmatch(r"[0-9a-f]{64}\.json", path.name):
                continue
            try:
                entry = json.loads(path.read_text(encoding="utf-8"))
                if isinstance(entry, dict) and any(isinstance(entry.get(field), str)
                        for field in ("sessionKey", "sessionId", "parentSessionId")):
                    self.owners.setdefault(path.stem, entry)
            except (OSError, ValueError):
                pass
        while True:
            previous = (len(selected_sessions), len(selected_keys))
            for entry in self.owners.values():
                if (entry.get("sessionId") in selected_sessions or entry.get("parentSessionId") in selected_sessions
                        or self._canonical_key(entry.get("sessionKey")) in selected_keys
                        or self._canonical_key(entry.get("parentSessionKey")) in selected_keys):
                    if isinstance(entry.get("sessionKey"), str):
                        selected_keys.add(self._canonical_key(entry["sessionKey"]))
                    if entry.get("sessionId"):
                        selected_sessions.add(entry["sessionId"])
            if previous == (len(selected_sessions), len(selected_keys)):
                break
        identities = {identity for identity, entry in self.owners.items()
                      if entry.get("sessionId") in selected_sessions or entry.get("parentSessionId") in selected_sessions
                      or self._canonical_key(entry.get("sessionKey")) in selected_keys}
        # Existing v2 snapshots predate owner metadata. The exact currently
        # installed fingerprint can still be removed without broad directory wipes.
        for model in known_models:
            try:
                fingerprint = self.fingerprint(model)
            except (OSError, ValueError):
                continue
            for key in selected_keys:
                identities.add(self._identity_of(model, self._canonical_key(key), fingerprint))
        self.deleted_sessions.update(selected_sessions)
        self.deleted_keys.update(selected_keys)
        self._write_ownership()
        pending_models, removed, removed_bytes = [], 0, 0
        for model, current in list(self.resident.items()):
            if current["identity"] not in identities and self._canonical_key(current["key"]) not in selected_keys:
                continue
            current["deleted"] = True
            try:
                self._idle_slot(model)
                self.router("slots/0?action=erase", dict(model=model))
                self.resident.pop(model, None)
            except Exception:
                # Do not kill another request/model to clear a busy slot. A
                # subsequent save or prepare drains it before any cache reuse.
                pending_models.append(model)
        for identity in identities:
            for path in (self.directory / (identity + ".bin"), self.directory / (identity + ".prefill.bin"), self.directory / (identity + ".json"),
                         *self.directory.glob(identity + ".*.pending")):
                if path.exists():
                    size = path.stat().st_size
                    path.unlink()
                    removed_bytes += size
                    if path.suffix == ".bin":
                        removed += 1
        return self._record(None, "delete", dict(status="pending" if pending_models else "deleted",
                            removedSnapshots=removed, removedBytes=removed_bytes, pendingModels=pending_models,
                            sessionIds=sorted(selected_sessions), sessionKeys=sorted(selected_keys)))

    def invalidate(self, model):
        self.resident.pop(model, None)

    def _identity(self, model, key):
        if key is None:
            return None
        if not isinstance(key, str) or not 1 <= len(key) <= 2048:
            raise ValueError("Invalid native session cache key")
        # Legacy hash compatibility: only the wire prefix changed. Reuse the exact
        # existing opaque snapshot filenames, including cached interrupted turns.
        key = self._canonical_key(key)
        return self._identity_of(model, key, self.fingerprint(model))

    def _record(self, model, operation, result):
        try:
            with self._state:
                log = self.directory / "events.jsonl"
                if log.exists() and log.stat().st_size > 10 * 1024**2:
                    log.replace(self.directory / "events.previous.jsonl")
                with log.open("a", encoding="utf-8") as stream:
                    stream.write(json.dumps(dict(time=time.time(), model=model,
                                      operation=operation, **result)) + "\n")
        except OSError:
            pass  # Cache diagnostics must not break inference on a full disk.
        return result

    def _slots(self, model):
        return self.router("slots?model=" + urllib.parse.quote(model, safe=""))

    def _idle_slot(self, model, timeout=2, cancelled=None):
        # Closing a streaming HTTP request is acknowledged before llama.cpp has
        # necessarily finished cancelling its slot. Briefly drain that race;
        # never erase the session identity or restore an older snapshot over it.
        deadline = time.monotonic() + timeout
        while True:
            slot = next((item for item in self._slots(model) if item.get("id") == 0), None)
            if slot is None:
                raise RuntimeError("Native slot is not available")
            if not slot.get("is_processing"):
                return slot
            if time.monotonic() >= deadline or cancelled and cancelled():
                raise RuntimeError("Native slot is not idle")
            time.sleep(0.05)

    @staticmethod
    def _slot_tokens(slot):
        return slot.get("n_prompt_tokens", slot.get("n_past", slot.get("n_tokens", 0)))

    def _remember_idle_tokens(self, model, current):
        """Record the slot length this owner left behind after its completed turn.

        Every cache action of this manager starts from that state. A different
        length at the next action means a client that bypasses the manager (for
        example a tool talking to the OpenAI endpoint directly) used the slot.
        """
        try:
            tokens = self._slot_tokens(self._idle_slot(model))
            if type(tokens) is int and tokens > 0:
                current["idle_tokens"] = tokens
                return
        except Exception:
            pass
        current.pop("idle_tokens", None)

    def _foreign_slot(self, model, current, tokens):
        """True when the slot no longer holds what its owner left there; the owner is then dropped."""
        expected = current.get("idle_tokens") if current else None
        if type(expected) is not int or tokens == expected:
            return False
        # Never save foreign KV over the owner's snapshot and never report it resident:
        # the next prepare restores the durable snapshot instead.
        self.resident.pop(model, None)
        self._record(model, "foreignSlot", dict(status="detected", expectedTokens=expected, slotTokens=tokens))
        return True

    def release_external(self, model):
        """A client outside this manager is about to use the single slot directly.

        Persist the resident session completely (including a deferred tail) and
        give the slot up, so the owner's next prepare restores its snapshot
        instead of reprocessing the whole prompt over foreign KV.
        """
        try:
            current = self.resident.get(model)
            if current is None:
                return self._record(model, "external", dict(status="unowned"))
            saved = self._save(model)
            self.resident.pop(model, None)
            return self._record(model, "external", dict(status="released", saveStatus=saved.get("status"),
                                                          savedTokens=saved.get("savedTokens")))
        except Exception as error:
            self.resident.pop(model, None)
            return self._record(model, "external", dict(status="unavailable", detail=str(error)[:500]))

    def prepare(self, model, key, session_id=None, parent_session_id=None):
        try:
            identity = self._identity(model, key)
            self._remember(model, key, identity, session_id, parent_session_id)
            if identity is not None:
                self.save_progress.setdefault(identity, dict(time=time.monotonic(), new_tokens=0))
            current = self.resident.get(model)
            # A model can also disappear through an external router unload. A
            # fresh empty slot must restore even when its logical key is equal.
            slot = self._idle_slot(model)
            if current and current.get("deleted"):
                self.router("slots/0?action=erase", dict(model=model))
                self.resident.pop(model, None)
                current = None
                slot = self._idle_slot(model)
            tokens = self._slot_tokens(slot)
            if self._foreign_slot(model, current, tokens):
                current = None
            if (current and current["identity"] == identity and tokens > 0
                    and not current.get("restore_preserved_snapshot")):
                current["dirty"] = True
                current.pop("restored_token_count", None)
                # This turn changes the slot itself; the next completed turn records it again.
                current.pop("idle_tokens", None)
                return self._record(model, "prepare", dict(status="resident", residentTokens=tokens))
            if current and tokens > 0 and not current.get("restore_preserved_snapshot"):
                self._save(model)
            self.resident.pop(model, None)
            result = dict(status="bypass" if identity is None else "miss")
            if identity:
                path = self.directory / (identity + ".bin")
                # The restored session owns no slot yet, so only the pin protects its file.
                with self._pin(path.name):
                    if not path.is_file():
                        self._adopt_alias_snapshot(model, key, identity)
                    if path.is_file():
                        try:
                            response = self.router("slots/0?action=restore",
                                         dict(model=model, filename=path.name), timeout=120)
                            restored = response.get("n_restored")
                            if not isinstance(restored, int) or restored <= 0:
                                raise RuntimeError("Native server did not restore reusable session tokens")
                            path.touch()
                            result = dict(status="restored", restoredTokens=restored)
                        except Exception as error:
                            # A partial/incompatible cache is disposable; saved messages
                            # still permit a correct cold prompt, with a visible reason.
                            result = dict(status="unavailable", detail=str(error)[:500])
                    owner = dict(identity=identity, key=key, dirty=True)
                    if result["status"] == "restored":
                        owner["restored_token_count"] = result["restoredTokens"]
                        # The slot now holds exactly this session's snapshot: a prefill needs no proof snapshot.
                        owner["clean"] = True
                    if (result["status"] == "unavailable" and current and current["identity"] == identity
                            and current.get("restore_preserved_snapshot")):
                        # A transient failed restore must not let a following
                        # shutdown save overwrite the still-preserved disk branch.
                        owner.update(restore_preserved_snapshot=True,
                            interrupted_prompt_tokens=current.get("interrupted_prompt_tokens"))
                    self.resident[model] = owner
            return self._record(model, "prepare", result)
        except Exception as error:
            # An unavailable/busy slot does not invalidate its logical owner.
            # A later call must be allowed to reuse the interrupted prefix once
            # cancellation has drained. Actual unloads call invalidate().
            return self._record(model, "prepare", dict(status="unavailable", detail=str(error)[:500]))

    def _adopt_alias_snapshot(self, model, key, identity):
        """Rename the newest snapshot saved under an earlier fingerprint to the current identity."""
        if not self.fingerprint_aliases:
            return False
        canonical = self._canonical_key(key)
        candidates = []
        try:
            aliases = self.fingerprint_aliases(model) or []
        except Exception:
            return False
        for alias in aliases:
            alias_identity = self._identity_of(model, canonical, alias)
            source = self.directory / (alias_identity + ".bin")
            if alias_identity != identity and source.is_file():
                candidates.append((source.stat().st_mtime, alias_identity))
        if not candidates:
            return False
        _, alias_identity = max(candidates)
        with self._state:
            for suffix in (".bin", ".json", ".prefill.bin"):
                source = self.directory / (alias_identity + suffix)
                if source.is_file():
                    source.replace(self.directory / (identity + suffix))
        self._record(model, "prepare", dict(status="adopted", fromIdentity=alias_identity[:12]))
        return True

    def _adopt_sibling_snapshot(self, model, key, identity):
        """Copy the snapshot this session left on the other instance of the same model.

        A slot snapshot does not depend on the GPU that wrote it; every other fingerprint
        component has to match. The other instance may be unloaded or unknown to this
        supervisor process, so its placement is tried instead of being looked up only.
        """
        sibling, canonical = self._sibling(model), self._canonical_key(key)
        own, fingerprints = self.fingerprint(model), []
        if not isinstance(own, dict):
            return False
        try:
            other = self.fingerprint(sibling)
            if dict(other, placement=None) == dict(own, placement=None):
                fingerprints.append(other)
        except (OSError, ValueError, TypeError):
            pass
        if "placement" in own:
            fingerprints += [dict(own, placement=placement) for placement in ("single-gpu", None)]
        for fingerprint in fingerprints:
            source = self.directory / (self._identity_of(sibling, canonical, fingerprint) + ".bin")
            with self._pin(source.name):
                if not source.is_file():
                    continue
                try:
                    self._copy_snapshot(source, identity)
                except (OSError, ValueError, struct.error) as error:
                    self._record(model, "prepare", dict(status="notAdopted", fromInstance=sibling, detail=str(error)[:500]))
                    return False
                self._record(model, "prepare", dict(status="adopted", fromInstance=sibling, fromIdentity=source.stem[:12]))
                return True
        return False

    def _copy_snapshot(self, source, identity):
        """Copy a complete snapshot, pinned by the caller, under another identity."""
        target = self.directory / (identity + ".bin")
        temporary = self.directory / (identity + "." + uuid.uuid4().hex + ".pending")
        tokens = self._snapshot_token_count(source)
        self._prune(required=source.stat().st_size, protected=[source.name, target.name])
        try:
            shutil.copyfile(source, temporary)
            self._publish(temporary, target, tokens)
        finally:
            temporary.unlink(missing_ok=True)

    def _publish(self, temporary, target, tokens, model=None, owner=None):
        """Atomically replace a snapshot and its metadata; False when `owner` was dropped meanwhile."""
        for attempt in range(PUBLISH_ATTEMPTS):
            try:
                with self._state:
                    if owner is not None and self.resident.get(model) is not owner:
                        return False
                    temporary.replace(target)
                    target.with_suffix(".json").write_text(json.dumps(dict(self.owners.get(target.stem, {}),
                        bytes=target.stat().st_size, tokens=tokens)), encoding="utf-8")
                    return True
            except PermissionError:
                if attempt == PUBLISH_ATTEMPTS - 1:
                    raise
            time.sleep(0.05)

    def _prune(self, required=0, protected=None, replacing=None):
        with self._state:
            # Every resident owner of both instances and every file in use stays.
            protected = set(protected or ()) | set(self._pins) | {
                value["identity"] + suffix for value in list(self.resident.values()) for suffix in (".bin", ".prefill.bin")}
            files, pending_bytes = [], 0
            for path in self.directory.iterdir():
                snapshot = re.fullmatch(r"[0-9a-f]{64}(?:\.prefill)?\.bin", path.name)
                if not snapshot and not re.fullmatch(r"[0-9a-f]{64}\.[0-9a-f]{32}\.pending", path.name):
                    continue
                try:
                    status = path.stat()
                except FileNotFoundError:
                    continue  # The other instance has just finished with this file.
                if snapshot:
                    files.append((status.st_mtime, path, status.st_size))
                    continue
                try:
                    if time.time() - status.st_mtime > 300:
                        path.unlink(missing_ok=True)
                        continue
                except OSError:
                    pass
                pending_bytes += status.st_size
            files.sort(key=lambda item: item[0])
            total = pending_bytes + sum(size for _, _, size in files)
            # The old snapshot survives until atomic replacement. It counts toward
            # peak filesystem use, but not toward the eventual snapshot allowance.
            replaced_bytes = replacing.stat().st_size if replacing and replacing.exists() else 0
            final_growth = required - replaced_bytes
            for _, path, size in files:
                if total + final_growth <= self.maximum_bytes and shutil.disk_usage(self.directory).free >= self.free_reserve + required:
                    break
                if path.name in protected:
                    continue
                try:
                    path.unlink()
                except FileNotFoundError:
                    pass
                except OSError:
                    continue  # Still open elsewhere; the next older snapshot has to go instead.
                total -= size
                path.with_suffix(".json").unlink(missing_ok=True)
            if total + final_growth > self.maximum_bytes or shutil.disk_usage(self.directory).free < self.free_reserve + required:
                raise OSError("Insufficient native session cache space; conversation remains saved")

    @staticmethod
    def _snapshot_token_count(path):
        """Read a saved token count without loading its token vector or KV state."""
        with path.open("rb") as stream:
            magic, version, packed_count = struct.unpack("<III", stream.read(12))
            if (magic != 0x67677371 or version not in NATIVE_SEQUENCE_TOKEN_LAYOUT_VERSIONS
                    or not 0 < packed_count <= (path.stat().st_size - 12) // 4):
                raise ValueError("Unsupported native session token vector")
            marker = struct.unpack("<i", stream.read(4))[0]
            if marker == -1:
                server_version, token_count = struct.unpack("<II", stream.read(8))
                if server_version != 1 or not 0 < token_count <= packed_count - 4:
                    raise ValueError("Unsupported native server token vector")
                return token_count
            if marker < 0:
                raise ValueError("Invalid native plain token vector")
            return packed_count

    @staticmethod
    def _snapshot_tail(path, prompt_tokens, saved_tokens):
        # llama_state_seq_save_file v3/v4 store the same token vector before
        # their version-specific KV bytes. server_tokens::serialize v1 wraps it. Read
        # only that bounded vector tail, never the potentially huge KV state.
        with path.open("rb") as stream:
            header = stream.read(12)
            if len(header) != 12:
                raise ValueError("Incomplete native session header")
            magic, version, packed_count = struct.unpack("<III", header)
            if magic != 0x67677371 or version not in NATIVE_SEQUENCE_TOKEN_LAYOUT_VERSIONS:
                raise ValueError("Unsupported native session format")
            if packed_count < 1 or packed_count > (path.stat().st_size - 12) // 4:
                raise ValueError("Invalid native session token bounds")
            marker_bytes = stream.read(4)
            marker, = struct.unpack("<i", marker_bytes)
            if marker == -1:
                if packed_count < 4:
                    raise ValueError("Incomplete native server token header")
                server_version, token_count = struct.unpack("<II", stream.read(8))
                if server_version != 1 or token_count > packed_count - 4:
                    raise ValueError("Unsupported native server token vector")
                offset = 24
            else:
                if marker < 0:
                    raise ValueError("Invalid native plain token vector")
                token_count, offset = packed_count, 12  # Older plain token list.
            if token_count != saved_tokens or not 0 < prompt_tokens <= token_count:
                raise ValueError("Native snapshot and prompt token counts differ")
            tail_count = token_count - prompt_tokens
            if tail_count > 32768:
                raise ValueError("Native generated tail exceeds the recovery limit")
            stream.seek(offset + prompt_tokens * 4)
            encoded = stream.read(tail_count * 4)
            if len(encoded) != tail_count * 4:
                raise ValueError("Incomplete native generated token tail")
            tokens = list(struct.unpack("<" + "i" * tail_count, encoded))
            if any(token < 0 for token in tokens):
                raise ValueError("Native generated tail contains non-text tokens")
            return tokens

    def _save(self, model, prompt_tokens=None):
        current = self.resident.get(model)
        if not current or not current["dirty"]:
            return dict(status="unchanged")
        if (self.lifecycle_error or current.get("deleted")
                or self._canonical_key(current["key"]) in self.deleted_keys):
            if current.get("deleted"):
                try:
                    self._idle_slot(model)
                    self.router("slots/0?action=erase", dict(model=model))
                    self.resident.pop(model, None)
                except Exception:
                    pass
            return dict(status="deleted" if not self.lifecycle_error else "unavailable")
        if current.get("protect_prefill_snapshot"):
            return self._record(model, "save", dict(status="unchanged", reason="incompletePrefill"))
        identity = current["identity"]
        target = self.directory / (identity + ".bin")
        temporary = self.directory / (identity + "." + uuid.uuid4().hex + ".pending")
        try:
            slot = self._idle_slot(model, timeout=INTERRUPTED_SAVE_IDLE_SECONDS if prompt_tokens is not None else 2)
            token_count = self._slot_tokens(slot)
            if self._foreign_slot(model, current, token_count):
                return self._record(model, "save", dict(status="unchanged", reason="foreignSlot"))
            if token_count <= 0:
                raise RuntimeError("Native slot has no reusable tokens")
            metadata = target.with_suffix(".json")
            previous = None
            if metadata.exists():
                try:
                    previous = json.loads(metadata.read_text(encoding="utf-8"))
                except (OSError, ValueError, TypeError):
                    pass
            previous_tokens = None
            if target.is_file():
                try:
                    # The file is authoritative if a former process stopped
                    # between atomic cache replacement and metadata update.
                    previous_tokens = self._snapshot_token_count(target)
                except (OSError, ValueError, struct.error):
                    # Future native formats can still use the byte-bound
                    # metadata written alongside their successful snapshot.
                    if (isinstance(previous, dict) and type(previous.get("tokens")) is int
                            and previous["tokens"] > 0 and previous.get("bytes") == target.stat().st_size):
                        previous_tokens = previous["tokens"]
            interrupted_prompt = current.get("interrupted_prompt_tokens")

            def preserve_interrupted_prefill(saved_tokens):
                # Cancelling a replacement prompt can leave only its first few
                # batches in the slot, despite restoring a complete old turn
                # before inference. Never replace that durable, larger prefix
                # with the incomplete replacement. Keep the guard for shutdown,
                # unload and owner-switch saves as well as this explicit Stop.
                if (type(interrupted_prompt) is not int or saved_tokens >= interrupted_prompt
                        or previous_tokens is None or previous_tokens <= saved_tokens):
                    return None
                # On direct resume the partial slot is less useful than the
                # preserved durable branch, even if slot metadata still claims
                # the complete requested prompt. Restore that branch once.
                current["restore_preserved_snapshot"] = True
                return self._record(model, "save", dict(status="unchanged", reason="interruptedPrefill",
                    retainedTokens=previous_tokens, residentTokens=saved_tokens,
                    interruptedPromptTokens=interrupted_prompt,
                    detail="Incomplete interrupted prompt did not replace the larger saved session cache"))

            preserved = preserve_interrupted_prefill(token_count)
            if preserved is not None:
                return preserved
            # Reserve before the native writer starts. Subsequent snapshots use
            # measured bytes/token; the first uses GGUF cache dimensions when
            # available and an explicit conservative fallback otherwise.
            previous_bytes = target.stat().st_size if target.exists() else 0
            estimate = self.estimate_bytes(model, token_count) if self.estimate_bytes else None
            estimate = estimate if isinstance(estimate, int) and estimate > 0 else token_count * 256 * 1024
            if previous is not None:
                try:
                    estimate = int(max(1, previous["bytes"]) / max(1, previous["tokens"]) * token_count * 1.1)
                except (ValueError, TypeError, KeyError):
                    pass
            estimate = max(previous_bytes, estimate)
            self._prune(required=estimate, protected=[target.name], replacing=target)
            response = self.router("slots/0?action=save",
                         dict(model=model, filename=temporary.name), timeout=120)
            if not temporary.is_file() or type(response.get("n_saved")) is not int or response["n_saved"] <= 0:
                raise RuntimeError("Native server did not save a usable session cache")
            preserved = preserve_interrupted_prefill(response["n_saved"])
            if preserved is not None:
                return preserved
            if temporary.stat().st_size > self.maximum_bytes:
                raise OSError("Native session cache exceeds its disk allowance")
            if not self._publish(temporary, target, response["n_saved"], model, current):
                return self._record(model, "save", dict(status="unchanged", reason="discarded"))
            (self.directory / (identity + ".prefill.bin")).unlink(missing_ok=True)
            current["dirty"] = False
            self.save_progress[identity] = dict(time=time.monotonic(), new_tokens=0)
            self._prune(protected=[target.name])
            result = self._record(model, "save", dict(status="saved", savedTokens=response["n_saved"],
                                             bytes=response.get("n_written", target.stat().st_size)))
            if self.measured:
                try:
                    self.measured(model, result["savedTokens"], result["bytes"])
                except Exception:
                    pass  # A measurement only refines estimates; it never fails a save.
            if prompt_tokens is not None:
                try:
                    tokens = self._snapshot_tail(target, prompt_tokens, response["n_saved"])
                    decoded = self.router("detokenize", dict(model=model, tokens=tokens)) if tokens else {"content": ""}
                    tail = decoded.get("content")
                    if not isinstance(tail, str):
                        raise ValueError("Native generated tail was not decoded as text")
                    tail.encode("utf-8", errors="strict")
                    result["generatedTail"] = tail
                except Exception as error:
                    # A valid KV snapshot remains saved even if exact text
                    # recovery is unavailable. Never label the SSE tail exact.
                    result["generatedTailDetail"] = str(error)[:500]
            return result
        except Exception as error:
            return self._record(model, "save", dict(status="unavailable", detail=str(error)[:500]))
        finally:
            try:
                temporary.unlink(missing_ok=True)
            except OSError:
                pass  # A timed-out native write may still hold this unique file.

    def save(self, model, key, prompt_tokens=None, force=True, new_tokens=None):
        try:
            if prompt_tokens is not None and (type(prompt_tokens) is not int or prompt_tokens <= 0 or not key):
                raise ValueError("promptTokens requires a positive integer and a session key")
            current = self.resident.get(model)
            if current is None or (key is not None and current["identity"] != self._identity(model, key)):
                return dict(status="unchanged")
            completed = prompt_tokens is None and type(new_tokens) is int and new_tokens > 0
            if prompt_tokens is not None:
                current["interrupted_prompt_tokens"] = prompt_tokens
                current["clean"] = False
                current.pop("idle_tokens", None)
            elif completed:
                # A completed turn of this session: the slot holds exactly its
                # prompt plus generation, nothing foreign since prepare.
                current["clean"] = True
                # This counter is supplied only after a completed model turn.
                # A shorter completed prompt can be intentional compaction and
                # must replace the old cache. Flush/unload calls carry no
                # such completion evidence and cannot remove the Stop guard.
                current.pop("interrupted_prompt_tokens", None)
                current.pop("restore_preserved_snapshot", None)
                current.pop("protect_prefill_snapshot", None)
            progress = self.save_progress.get(current["identity"])
            if progress is None:
                progress = dict(time=time.monotonic(), new_tokens=0)
                self.save_progress[current["identity"]] = progress
            if type(new_tokens) is int and new_tokens > 0:
                progress["new_tokens"] += new_tokens
            # A full save writes the whole KV prefix (several GB at long contexts)
            # and blocks the next step for seconds. Within an agent loop the slot
            # stays resident, so intermediate tool turns save only after a lot of
            # new work or a long time; the gateway handles final answers the same way.
            # Interrupted turns, session switches (prepare), unloads and shutdown save at once,
            # so a crash costs at most the bounded work since the last save.
            if (prompt_tokens is None and not force and current.get("dirty")
                    and progress["new_tokens"] < DEFERRED_SAVE_TOKENS
                    and time.monotonic() - progress["time"] < DEFERRED_SAVE_SECONDS):
                result = self._record(model, "save", dict(status="deferred", pendingTokens=progress["new_tokens"]))
            else:
                result = self._save(model, prompt_tokens)
            if completed and self.resident.get(model) is current:
                self._remember_idle_tokens(model, current)
            return result
        except Exception as error:
            return self._record(model, "save", dict(status="unavailable", detail=str(error)[:500]))

    @staticmethod
    def _snapshot_tokens(path):
        """Read only the bounded text-token vector, never the KV tensors."""
        with path.open("rb") as stream:
            magic, version, packed_count = struct.unpack("<III", stream.read(12))
            if (magic != 0x67677371 or version not in NATIVE_SEQUENCE_TOKEN_LAYOUT_VERSIONS
                    or not 0 < packed_count <= 1_048_580):
                raise ValueError("Unsupported native session token vector")
            marker = struct.unpack("<i", stream.read(4))[0]
            if marker == -1:
                server_version, token_count = struct.unpack("<II", stream.read(8))
                if server_version != 1 or not 0 < token_count <= packed_count - 4:
                    raise ValueError("Unsupported native server token vector")
            else:
                token_count = packed_count
                stream.seek(12)
            encoded = stream.read(token_count * 4)
            if len(encoded) != token_count * 4:
                raise ValueError("Incomplete native session token vector")
            tokens = list(struct.unpack("<" + "i" * token_count, encoded))
            if any(token < 0 for token in tokens):
                raise ValueError("Cache preparation requires text tokens")
            return tokens

    @staticmethod
    def _check_preparation_cancelled(cancelled):
        if cancelled and cancelled():
            raise PreparationCancelledError("Subagent preparation was cancelled by its caller")

    @staticmethod
    def _text_only_chat(body, model):
        if not isinstance(body, dict) or body.get("model") != model or not isinstance(body.get("messages"), list):
            return False
        if body.get("add_generation_prompt", True) is not True:
            return False
        for message in body["messages"]:
            if not isinstance(message, dict):
                return False
            content = message.get("content")
            if content is None or isinstance(content, str):
                continue
            if not isinstance(content, list) or any(not isinstance(part, dict)
                    or part.get("type") != "text" or not isinstance(part.get("text"), str) for part in content):
                return False
        return bool(body["messages"])

    def prefill(self, model, key, body, cancelled=None, report=None, prompt_tokens=None):
        """Persist validated text-only prefix checkpoints without replacing the full branch.

        The caller must hold the model turn lease through the subsequent chat
        request; the manager serializes this operation with other cache actions.
        """
        temporary = None
        started = False
        initially_cached = None
        evaluated = 0
        checkpoint_tokens = 0
        active_completion = False
        try:
            if not key or not self._text_only_chat(body, model):
                return dict(status="skipped", reason="unsupportedPrompt", started=False)
            identity = self._identity(model, key)
            current = self.resident.get(model)
            if (self.lifecycle_error or self._canonical_key(key) in self.deleted_keys or not current
                    or current.get("deleted") or current["identity"] != identity):
                return dict(status="skipped", reason="unownedSession", started=False)
            self._check_preparation_cancelled(cancelled)
            # The gateway has just counted this exact prompt. A short tail on a slot that holds only
            # this session needs no checkpoint, so it skips a second template + tokenize pass.
            if type(prompt_tokens) is int and prompt_tokens > 0 and current.get("clean") \
                    and not (self.directory / (identity + ".prefill.bin")).is_file():
                slot = self._idle_slot(model)
                resident_tokens = slot.get("n_prompt_tokens", slot.get("n_past", slot.get("n_tokens", current.get("restored_token_count", 0))))
                if type(resident_tokens) is int and resident_tokens > 0 \
                        and 0 <= prompt_tokens - resident_tokens <= PREFILL_CHECKPOINT_TOKENS:
                    return self._record(model, "prefill", dict(status="skipped", reason="shortResidentTail",
                        promptTokens=prompt_tokens, residentTokens=resident_tokens, started=False))
            rendered = self.router("apply-template", body, timeout=120).get("prompt")
            if not isinstance(rendered, str) or not rendered or "<__media__>" in rendered:
                return dict(status="skipped", reason="unsupportedTemplate", started=False)
            tokens = self.router("tokenize", dict(model=model, content=rendered,
                add_special=True, parse_special=True), timeout=120).get("tokens")
            if (not isinstance(tokens, list) or not 1 <= len(tokens) <= 1_048_576
                    or any(type(token) is not int or token < 0 for token in tokens)):
                return dict(status="skipped", reason="unsupportedTokens", started=False)
            if len(tokens) <= PREFILL_CHECKPOINT_TOKENS:
                return dict(status="skipped", reason="shortPrefill", promptTokens=len(tokens), started=False)
            self._check_preparation_cancelled(cancelled)
            slot = self._idle_slot(model)
            resident_tokens = slot.get("n_prompt_tokens", slot.get("n_past", slot.get("n_tokens", current.get("restored_token_count", 0))))
            if type(resident_tokens) is not int or resident_tokens < 0:
                return dict(status="skipped", reason="unsupportedSlot", started=False)
            complete = self.directory / (identity + ".bin")
            partial = self.directory / (identity + ".prefill.bin")
            temporary = self.directory / (identity + "." + uuid.uuid4().hex + ".pending")
            common = 0
            # This session owns the slot and the prompt extends it by less than
            # one checkpoint interval: no checkpoint would be written, so proving
            # the resident tokens with a full snapshot (several GB) only costs time.
            # llama.cpp still compares the prompt with its cache token by token.
            if (current.get("clean") and resident_tokens
                    and 0 <= len(tokens) - resident_tokens <= PREFILL_CHECKPOINT_TOKENS
                    and not partial.is_file()):
                return self._record(model, "prefill", dict(status="skipped", reason="shortResidentTail",
                    promptTokens=len(tokens), residentTokens=resident_tokens, started=False))
            if resident_tokens:
                # A length or generation task ID cannot certify the vector; the
                # official llama.cpp runtime requires a native snapshot.
                estimate = self.estimate_bytes(model, resident_tokens) if self.estimate_bytes else None
                if type(estimate) is not int or estimate <= 0:
                    estimate = resident_tokens * 256 * 1024
                self._prune(required=estimate, protected=[complete.name, partial.name])
                saved = self.router("slots/0?action=save", dict(model=model, filename=temporary.name), timeout=120)
                if not temporary.is_file() or saved.get("n_saved") != resident_tokens:
                    raise RuntimeError("Unable to verify the resident prompt tokens")
                resident = self._snapshot_tokens(temporary)
                temporary.unlink()
                for left, right in zip(resident, tokens):
                    if left != right:
                        break
                    common += 1
            if partial.is_file():
                try:
                    saved = self._snapshot_tokens(partial)
                    if len(saved) > common and len(saved) < len(tokens) and tokens[:len(saved)] == saved:
                        started = True
                        current["protect_prefill_snapshot"] = True
                        current["dirty"] = True
                        restored = self.router("slots/0?action=restore", dict(model=model, filename=partial.name), timeout=120)
                        if restored.get("n_restored") != len(saved):
                            raise RuntimeError("Native server restored an incomplete prefill checkpoint")
                        common = len(saved)
                except (OSError, ValueError, struct.error):
                    pass  # Corrupt or unsupported snapshots are disposable.
            if len(tokens) - common <= PREFILL_CHECKPOINT_TOKENS:
                return dict(status="skipped", reason="shortPrefill", promptTokens=len(tokens), started=started)
            checkpoints = 0
            reported = 0

            def report_prefix(processed):
                nonlocal reported
                # Each completion evaluates a prefix of the same prompt. Its count
                # already includes cached tokens, so the denominator stays fixed.
                if processed > reported:
                    report(dict(total=len(tokens), processed=processed))
                    reported = processed

            for end in range(common + PREFILL_CHECKPOINT_TOKENS, len(tokens), PREFILL_CHECKPOINT_TOKENS):
                self._check_preparation_cancelled(cancelled)
                estimate = self.estimate_bytes(model, end) if self.estimate_bytes else None
                if type(estimate) is not int or estimate <= 0:
                    estimate = end * 256 * 1024
                self._prune(required=estimate, protected=[complete.name, partial.name], replacing=partial)
                prefix = tokens[:end]
                completion = dict(model=model, prompt=prefix, n_predict=1, cache_prompt=True,
                                  id_slot=0, temperature=0)
                started = True
                current["protect_prefill_snapshot"] = True
                current["dirty"] = True
                active_completion = True
                if self.prepare_completion and report:
                    response = self.prepare_completion(completion, cancelled, report_prefix)
                else:
                    response = (self.prepare_completion(completion, cancelled) if self.prepare_completion else
                                self.router("completion", dict(completion, stream=False), timeout=PREPARATION_MAXIMUM_SECONDS))
                timings = response.get("timings", {})
                cached, processed = timings.get("cache_n"), timings.get("prompt_n")
                if (type(cached) is not int or cached < 0 or type(processed) is not int or processed < 0
                        or cached + processed != end or response.get("tokens_predicted") != 1):
                    raise RuntimeError("Native prefill returned inconsistent token accounting")
                if initially_cached is None:
                    initially_cached = cached
                evaluated += processed
                active_completion = False
                self._check_preparation_cancelled(cancelled)
                self._idle_slot(model)
                self._check_preparation_cancelled(cancelled)
                saved = self.router("slots/0?action=save", dict(model=model, filename=temporary.name), timeout=120)
                if (not temporary.is_file() or saved.get("n_saved") != end
                        or self._snapshot_tokens(temporary) != prefix or temporary.stat().st_size > self.maximum_bytes):
                    raise RuntimeError("Native prefill checkpoint did not match the requested token prefix")
                self._check_preparation_cancelled(cancelled)
                temporary.replace(partial)
                checkpoints += 1
                checkpoint_tokens = end
            return dict(status="prepared", started=started, promptTokens=len(tokens), checkpoints=checkpoints,
                        checkpointTokens=end if checkpoints else 0, cachedTokens=initially_cached or 0,
                        evaluatedTokens=evaluated)
        except Exception as error:
            if started:
                # No incomplete prefill may overwrite a previously completed
                # snapshot during stop, shutdown, or a later owner switch.
                current = self.resident.get(model)
                if current and current.get("identity") == identity:
                    current.update(protect_prefill_snapshot=True, restore_preserved_snapshot=True)
                try:
                    self._idle_slot(model, timeout=INTERRUPTED_SAVE_IDLE_SECONDS)
                except Exception:
                    pass
            return self._record(model, "prefill", dict(
                status="cancelled" if isinstance(error, PreparationCancelledError) else "unavailable",
                started=started, detail=str(error)[:500], cachedTokens=initially_cached if active_completion else (initially_cached or 0),
                evaluatedTokens=None if active_completion else evaluated, checkpointTokens=checkpoint_tokens))
        finally:
            if temporary is not None:
                try:
                    temporary.unlink(missing_ok=True)
                except OSError:
                    pass

    def _render_tokens(self, model, body):
        """The exact prompt tokens of a chat request, rendered by the instance's own template and tokenizer."""
        rendered = self.router("apply-template", dict(body, model=model), timeout=120).get("prompt")
        if not isinstance(rendered, str) or not rendered:
            raise ValueError("Native template did not return a text prompt")
        tokens = self.router("tokenize", dict(model=model, content=rendered,
            add_special=True, parse_special=True), timeout=120).get("tokens")
        if (not isinstance(tokens, list) or not 1 <= len(tokens) <= 1_048_576
                or any(type(token) is not int or token < 0 for token in tokens)):
            raise ValueError("Native tokenizer did not return a bounded text prompt")
        return tokens

    def _evaluate_snapshot(self, model, tokens, target, temporary, cancelled, preparation):
        """Evaluate exactly these tokens in the instance's slot and publish them as a snapshot.

        The sampled terminal token is never decoded into KV; verify the serialized vector rather than assuming
        n_predict=0 means no sampling (current native servers still sample one token with that value).
        `preparation["started"]` tells the caller that the slot no longer holds what it did. Returns the
        number of tokens that were evaluated and not reused from the slot.
        """
        estimate = self.estimate_bytes(model, len(tokens)) if self.estimate_bytes else None
        estimate = estimate if type(estimate) is int and estimate > 0 else len(tokens) * 256 * 1024
        self._prune(required=max(target.stat().st_size if target.exists() else 0, estimate), protected=[target.name])
        self._check_preparation_cancelled(cancelled)
        completion = dict(model=model, prompt=tokens, n_predict=1, cache_prompt=True, id_slot=0, temperature=0)
        preparation["started"] = True
        response = (self.prepare_completion(completion, cancelled) if self.prepare_completion else
            self.router("completion", dict(completion, stream=False), timeout=PREPARATION_MAXIMUM_SECONDS))
        self._check_preparation_cancelled(cancelled)
        # Raw /completion's tokens_cached is the final slot length, not reuse.
        # Native timings separately count reused and newly evaluated tokens.
        processed = response.get("timings", {}).get("prompt_n")
        cached = response.get("timings", {}).get("cache_n")
        sampled = response.get("tokens_predicted")
        if (type(cached) is not int or cached < 0 or type(processed) is not int
                or processed < 0 or cached + processed != len(tokens)):
            raise RuntimeError("Native preparation returned inconsistent token accounting")
        if type(sampled) is not int or sampled != 1:
            raise RuntimeError("Native preparation did not honor its single sampled token limit")
        self._idle_slot(model)
        self._check_preparation_cancelled(cancelled)
        saved = self.router("slots/0?action=save", dict(model=model, filename=temporary.name), timeout=120)
        if not temporary.is_file() or saved.get("n_saved") != len(tokens) or self._snapshot_tokens(temporary) != tokens:
            raise RuntimeError("Prepared snapshot differs from the shared prefix or contains generated tokens")
        if temporary.stat().st_size > self.maximum_bytes:
            raise OSError("Native session cache exceeds its disk allowance")
        self._publish(temporary, target, len(tokens))
        return processed

    def prepare_child(self, model, key, session_id=None, parent_session_id=None, prefix_key=None,
                      prefix_request=None, cancelled=None):
        """Prepare a delegated session of its own on this instance.

        A child without a snapshot first takes over the one it left on the other instance, else the
        token prefix it shares with every child of the same kind. Both only save a cold prompt: any
        failure is recorded and leaves the ordinary preparation. Only a cancelled caller raises.
        """
        details = {}
        try:
            self._check_preparation_cancelled(cancelled)
            identity = self._identity(model, key)
            if identity is not None and not self._has_own_state(model, identity):
                self._remember(model, key, identity, session_id, parent_session_id)
                if not self._adopt_alias_snapshot(model, key, identity):
                    if self._adopt_sibling_snapshot(model, key, identity):
                        # The child has moved. Its old state would win over newer progress if it ever came back.
                        self._forget((self._sibling(model),), key)
                    elif prefix_key:
                        details = self._seed_shared_prefix(model, identity, prefix_key, prefix_request, cancelled)
        except PreparationCancelledError:
            raise
        except Exception as error:
            details = self._record(model, "childPrefix", dict(prefixStatus="unavailable", prefixDetail=str(error)[:500]))
        self._check_preparation_cancelled(cancelled)
        return dict(self.prepare(model, key, session_id, parent_session_id), **details)

    def _has_own_state(self, model, identity):
        if (self.directory / (identity + ".bin")).is_file():
            return True
        current = self.resident.get(model)
        return (current is not None and current["identity"] == identity and not current.get("deleted")
                and self._slot_tokens(self._idle_slot(model)) > 0)

    def _seed_shared_prefix(self, model, identity, prefix_key, request, cancelled=None):
        """Give a new child a copy of the base snapshot of its shared prefix, evaluating that once.

        Hybrid, recurrent and SWA caches cannot be cut back, so a base snapshot is only used when it is
        an exact token prefix of this child's prompt. If it is not (the first child's rendering still held
        something that differs between children), it is replaced by what both really have in common; the
        base therefore converges to the prefix of all children.
        """
        preparation = {"started": False}
        temporary = None
        try:
            prefix_identity = self._identity(model, prefix_key)
            if prefix_identity == identity:
                raise ValueError("The shared prefix needs a key of its own")
            base = self.directory / (prefix_identity + ".bin")
            with self._pin(base.name, identity + ".bin"):
                variants = self._task_variants(request)
                prompt = self._render_tokens(model, variants[0])
                self._remember(model, prefix_key, prefix_identity)
                if not base.is_file() and not self._adopt_alias_snapshot(model, prefix_key, prefix_identity):
                    self._adopt_sibling_snapshot(model, prefix_key, prefix_identity)
                known = None
                if base.is_file():
                    try:
                        known = self._snapshot_tokens(base)
                    except (OSError, ValueError, struct.error):
                        pass  # A corrupt base snapshot is replaced.
                status, prefix, evaluated = "reused", known, 0
                if known is None or len(known) >= len(prompt) or prompt[:len(known)] != known:
                    prefix = prompt
                    for variant in variants[1:]:
                        prefix = self._common_prefix(prefix, self._render_tokens(model, variant))
                    shared = self._common_prefix(prefix, known or [])
                    if len(shared) >= SHARED_PREFIX_MINIMUM_TOKENS:
                        prefix = shared
                    if len(prefix) < SHARED_PREFIX_MINIMUM_TOKENS:
                        return self._record(model, "childPrefix", dict(prefixStatus="skipped", prefixTokens=len(prefix)))
                    self._check_preparation_cancelled(cancelled)
                    self._release_slot_owner(model)
                    temporary = self.directory / (prefix_identity + "." + uuid.uuid4().hex + ".pending")
                    evaluated = self._evaluate_snapshot(model, prefix, base, temporary, cancelled, preparation)
                    status = "created"
                self._copy_snapshot(base, identity)
                base.touch()
            return self._record(model, "childPrefix", dict(prefixStatus=status, prefixTokens=len(prefix),
                                                           prefixEvaluatedTokens=evaluated))
        except Exception as error:
            detail = str(error)
            if preparation["started"]:
                # The slot may hold a partial prefix that belongs to nobody. Leave it empty, and keep the
                # instance until llama has finished its batch: the next session could not restore into a busy slot.
                try:
                    self._idle_slot(model, timeout=PREPARATION_DRAIN_SECONDS, cancelled=self.stopping)
                    self.router("slots/0?action=erase", dict(model=model))
                except Exception as cleanup_error:
                    detail += f"; slot cleanup: {cleanup_error}"
            result = self._record(model, "childPrefix", dict(prefixStatus="unavailable", prefixDetail=detail[:500]))
            if isinstance(error, PreparationCancelledError):
                raise
            return result
        finally:
            if temporary is not None:
                try:
                    temporary.unlink(missing_ok=True)
                except OSError:
                    pass  # An interrupted native writer can briefly retain it.

    def _release_slot_owner(self, model):
        """Persist the session in the slot and give the slot up, as an ordinary session switch does."""
        current = self.resident.get(model)
        if current is None:
            return
        if self._slot_tokens(self._idle_slot(model)) > 0 and not current.get("restore_preserved_snapshot"):
            saved = self._save(model)
            if saved["status"] not in ("saved", "unchanged", "deleted"):
                raise RuntimeError(saved.get("detail", "Previous session could not be saved"))
        self.resident.pop(model, None)

    @staticmethod
    def _common_prefix(left, right):
        length = next((index for index, (a, b) in enumerate(zip(left, right)) if a != b), min(len(left), len(right)))
        return left[:length]

    @staticmethod
    def _task_variants(request):
        """The child's own request and copies of it with another task text.

        The task is the last user message before any answer. Media (never part of a text prefix) is left
        out; when an earlier message holds some, the prefix has to end there.
        """
        messages = request.get("messages") if isinstance(request, dict) else None
        if not isinstance(messages, list) or not all(isinstance(message, dict) for message in messages):
            raise ValueError("The shared prefix requires chat messages")

        def is_text(part):
            return isinstance(part, dict) and part.get("type") == "text"

        opening = next((index for index, message in enumerate(messages) if message.get("role") in ("assistant", "tool")),
                       len(messages))
        position = max((index for index in range(opening) if messages[index].get("role") == "user"), default=None)
        if position is None:
            raise ValueError("The shared prefix requires a task message")
        media = [index for index, message in enumerate(messages)
                 if isinstance(message.get("content"), list) and not all(map(is_text, message["content"]))]
        position = min([position, *media])
        text = [dict(message, content=[part for part in message["content"] if is_text(part)]) if index in media else message
                for index, message in enumerate(messages)]
        return [dict(request, add_generation_prompt=True, messages=changed) for changed in (
            text, *([*text[:position], dict(text[position], content=probe), *text[position + 1:]]
                    for probe in SHARED_PREFIX_PROBES))]

    def discard(self, model, key):
        """Drop a finished session without saving it: its slot ownership and snapshots on both instances.

        Unlike delete() this leaves no tombstone, so the key stays usable. The caller holds only the lock
        of `model`'s instance: the sibling's owner is dropped atomically, and a save of it that is already
        running notices that before it publishes its file.
        """
        if not isinstance(key, str) or not 1 <= len(key) <= 2048:
            raise ValueError("Invalid native session cache key")
        removed, removed_bytes, failed = self._forget((model, self._sibling(model)), key)
        return self._record(model, "discard", dict(status="discarded", removedSnapshots=removed,
            removedBytes=removed_bytes, **(dict(detail="; ".join(failed)[:500]) if failed else {})))

    def _forget(self, instances, key):
        """Drop slot ownership, snapshots and ledger entries of a session on these instances."""
        canonical = self._canonical_key(key)
        identities, removed, removed_bytes, failed = set(), 0, 0, []
        for instance in instances:
            try:
                identities.add(self._identity(instance, key))
            except (OSError, ValueError):
                pass  # The model left the catalog; the ownership ledger still names its files.
        with self._state:
            for instance in instances:
                current = self.resident.get(instance)
                # An owner waiting for its deletion keeps its place until the slot is really erased.
                if current and not current.get("deleted") and self._canonical_key(current["key"]) == canonical:
                    identities.add(current["identity"])
                    del self.resident[instance]
            owned = {identity for identity, entry in self.owners.items()
                     if entry.get("model") in instances and self._canonical_key(entry.get("sessionKey")) == canonical}
            for identity in identities | owned:
                self.save_progress.pop(identity, None)
                for suffix in (".bin", ".prefill.bin", ".json"):
                    path = self.directory / (identity + suffix)
                    try:
                        size = path.stat().st_size
                        path.unlink()
                    except FileNotFoundError:
                        continue
                    except OSError as error:
                        failed.append(str(error))
                        continue
                    if suffix != ".json":
                        removed, removed_bytes = removed + 1, removed_bytes + size
            if owned and not self.lifecycle_error:
                for identity in owned:
                    del self.owners[identity]
                self._write_ownership()
        return removed, removed_bytes, failed

    def reset_epoch(self, epoch, loaded_models=None):
        """Discard optimization files while retaining real session tombstones/history."""
        if not isinstance(epoch, str) or not re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", epoch):
            raise ValueError("Invalid native cache epoch")
        target = self.directory / "epoch.json"
        if target.is_file() and json.loads(target.read_text(encoding="utf-8")).get("epoch") == epoch:
            return dict(status="unchanged", epoch=epoch)
        models = set(self.resident) if loaded_models is None else set(loaded_models)
        for model in models:
            if any(slot.get("is_processing") for slot in self._slots(model)):
                return dict(status="busy", epoch=epoch)
        for model in models:
            self.router("slots/0?action=erase", dict(model=model))
        removed = 0
        for path in self.directory.iterdir():
            if re.fullmatch(r"[0-9a-f]{64}\.(bin|json)", path.name):
                path.unlink()
                removed += 1
        self.resident.clear()
        self.owners.clear()
        self.save_progress.clear()
        self._write_ownership()
        temporary = target.with_suffix(".pending")
        temporary.write_text(json.dumps(dict(epoch=epoch)), encoding="utf-8")
        temporary.replace(target)
        return self._record(None, "reset-epoch", dict(status="reset", epoch=epoch, removedFiles=removed))

    def save_all(self, models=None):
        for model in list(self.resident) if models is None else models:
            self._save(model)
