"""Measured KV cache bytes per token, per native llama build and model architecture.

The memory estimates of the supervisor and the Model Hub used to rely on header formulas and a calibration table
measured with the official llama.cpp build (b12991). What a build really stores can differ from both (DeepSeek-V4.1
on the Unsloth build: 2,020 bytes per token in a real snapshot, against about 46 KB in the former table). Every
successful session snapshot is therefore a measurement of the build that wrote it: bytes divided by saved tokens. Snapshot files also carry context checkpoints
and draft state of fixed size, so the snapshot with the most tokens (the fixed part spread thinnest) is kept per
architecture; short snapshots below MINIMUM_TOKENS are ignored. The file kv-measurements.json in the native state
directory is read by the Missum app as well (Model Hub).
"""
from __future__ import annotations

import hashlib
import json
import threading
import time
from pathlib import Path

MINIMUM_TOKENS = 8192
# Measured snapshots are an exact lower bound of what the cache holds; estimates add this margin.
MARGIN = 1.25
FILE_NAME = "kv-measurements.json"


def runtime_key(identity):
    """A stable key for one native build (its binary and DLL identities)."""
    return hashlib.sha256(json.dumps(identity, sort_keys=True, default=str).encode()).hexdigest()[:16]


class KvMeasurements:
    def __init__(self, state, binary=None, identity=None):
        self.path = Path(state) / FILE_NAME
        self.binary = str(binary) if binary else None
        self.key = runtime_key(identity or [])
        self.lock = threading.Lock()
        self.data = self._read()
        runtimes = self.data.setdefault("runtimes", {})
        current = runtimes.setdefault(self.key, {"architectures": {}})
        current["binary"] = self.binary
        self.data["currentRuntime"] = self.key
        self._write()

    def _read(self):
        try:
            value = json.loads(self.path.read_text(encoding="utf-8"))
            if isinstance(value, dict) and value.get("version") == 1 and isinstance(value.get("runtimes"), dict):
                return value
        except (OSError, ValueError):
            pass
        return {"version": 1, "runtimes": {}}

    def _write(self):
        try:
            temporary = self.path.with_suffix(".new")
            temporary.write_text(json.dumps(self.data, indent=1, sort_keys=True), encoding="utf-8")
            temporary.replace(self.path)
        except OSError:
            pass  # Only a refinement of estimates; formulas remain without it.

    def observe(self, architecture, tokens, size):
        """Record one saved snapshot of this build; keeps the one with the most tokens per architecture."""
        if not architecture or type(tokens) is not int or type(size) is not int or tokens < MINIMUM_TOKENS or size <= 0:
            return
        with self.lock:
            known = self.data["runtimes"][self.key]["architectures"]
            previous = known.get(architecture)
            if previous and previous.get("tokens", 0) >= tokens:
                return
            known[architecture] = {"tokens": tokens, "bytes": size, "bytesPerToken": round(size / tokens, 1),
                                   "time": time.time()}
            self._write()

    def bytes_per_token(self, architecture):
        """Measured KV bytes per token of this build and architecture, or None."""
        with self.lock:
            value = self.data["runtimes"][self.key]["architectures"].get(architecture or "")
        return value["bytesPerToken"] if value else None

    def session_bytes(self, architecture, tokens):
        """A KV estimate for `tokens` from the measurement, with margin and slot metadata; None without one."""
        per_token = self.bytes_per_token(architecture)
        return None if per_token is None else int(tokens * per_token * MARGIN) + 128 * 1024**2
