#!/usr/bin/env python3
"""Model bridge: a llama.cpp-router-compatible endpoint whose "model" is an external agent.

A Missum gateway talks to MISSUM_AI_MODEL_RUNTIME_URL exactly as it talks to llama.cpp's router.
This bridge answers the catalog and control calls itself and hands every chat completion to an
agent: it writes the request to <state>/requests/NNNN.json and waits until
<state>/responses/NNNN.json appears, then streams that answer back as server-sent events.
Nothing here loads a model or touches a GPU.

Ports: <port> is the runtime (v1/models, props, v1/chat/completions ...), <port>+1 the
supervisor control port the gateway derives from it (runtime, sessions, placement).
Both bind to 127.0.0.1 only; Docker Desktop still reaches them through host.docker.internal.

See docs/MODEL-BRIDGE.md and tools/model-bridge/ctl.py (the agent's side).
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

MODEL_ID = "coding/Agent-Bridge~external"
CONTEXT_LENGTH = 262_144
KEEPALIVE_SECONDS = 10.0
POLL_SECONDS = 0.15


class State:
    def __init__(self, root: Path) -> None:
        self.root = root
        self.requests = root / "requests"
        self.responses = root / "responses"
        self.images = root / "images"
        for folder in (self.requests, self.responses, self.images):
            folder.mkdir(parents=True, exist_ok=True)
        self._lock = threading.Lock()
        existing = [int(path.stem) for path in self.requests.glob("[0-9]*.json") if path.stem.isdigit()]
        self._sequence = max(existing, default=0)
        self._log = (root / "bridge.log").open("a", encoding="utf-8")

    def next_sequence(self) -> int:
        with self._lock:
            self._sequence += 1
            return self._sequence

    def log(self, text: str) -> None:
        line = time.strftime("%H:%M:%S ") + text
        with self._lock:
            self._log.write(line + "\n")
            self._log.flush()
        if sys.stdout is not None:
            try:
                print(line, flush=True)
            except OSError:
                pass  # no console (started detached): the log file is the record


def write_json(path: Path, value: object) -> None:
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=1), encoding="utf-8")
    os.replace(temporary, path)


def message_hash(message: dict) -> str:
    return hashlib.sha256(json.dumps(message, ensure_ascii=False, sort_keys=True).encode("utf-8")).hexdigest()[:16]


def estimate_tokens(body: dict) -> int:
    """Rough, monotonic and never zero: the gateway only budgets with it."""
    characters = 0
    images = 0
    for message in body.get("messages") or []:
        content = message.get("content")
        if isinstance(content, str):
            characters += len(content)
        elif isinstance(content, list):
            for part in content:
                if part.get("type") == "text":
                    characters += len(part.get("text") or "")
                elif part.get("type") == "image_url":
                    images += 1
        for call in message.get("tool_calls") or []:
            characters += len(json.dumps(call, ensure_ascii=False))
    characters += len(json.dumps(body.get("tools") or [], ensure_ascii=False))
    return max(16, characters // 3 + images * 1200)


def extract_images(state: State, sequence: int, body: dict) -> list[str]:
    """Stores data-URL images as files so the agent can look at them; the request keeps a short marker."""
    files: list[str] = []
    for message in body.get("messages") or []:
        content = message.get("content")
        if not isinstance(content, list):
            continue
        for part in content:
            if part.get("type") != "image_url":
                continue
            url = (part.get("image_url") or {}).get("url") or ""
            match = re.match(r"data:(image/[a-z0-9.+-]+);base64,(.*)$", url, re.IGNORECASE | re.DOTALL)
            if not match:
                continue
            raw = base64.b64decode(match.group(2))
            digest = hashlib.sha256(raw).hexdigest()[:12]
            extension = {"image/jpeg": ".jpg", "image/png": ".png", "image/webp": ".webp"}.get(match.group(1).lower(), ".bin")
            # Content-addressed: the same picture in a later request is the same file.
            path = state.images / f"{digest}{extension}"
            if not path.exists():
                path.write_bytes(raw)
            part["image_url"] = {"url": f"bridge-image://{path.name}", "bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()}
            files.append(str(path))
    return files


def tool_names(body: dict) -> list[str]:
    return [tool.get("function", {}).get("name", "") for tool in body.get("tools") or []]


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "MissumModelBridge/1"
    state: State

    def log_message(self, format: str, *args) -> None:  # noqa: A002 - signature of the base class
        return

    # ---- helpers -------------------------------------------------------------------------
    def _json(self, value: object, status: int = 200) -> None:
        payload = json.dumps(value, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def _body(self) -> dict:
        if "chunked" in (self.headers.get("Transfer-Encoding") or "").lower():
            # .NET's HttpClient streams unbuffered JSON content with chunked transfer encoding.
            parts = []
            while True:
                size = int(self.rfile.readline().split(b";", 1)[0].strip() or b"0", 16)
                if size == 0:
                    while self.rfile.readline().strip():
                        pass  # trailers up to the closing blank line
                    break
                parts.append(self.rfile.read(size))
                self.rfile.readline()  # CRLF after the chunk
            raw = b"".join(parts)
        else:
            length = int(self.headers.get("Content-Length") or 0)
            raw = self.rfile.read(length) if length else b""
        if not raw:
            return {}
        return json.loads(raw.decode("utf-8"))

    def _catalog(self) -> dict:
        return {
            "object": "list",
            "data": [
                {
                    "id": MODEL_ID,
                    "object": "model",
                    "owned_by": "model-bridge",
                    "tags": [
                        f"missum-context-train:{CONTEXT_LENGTH}",
                        "missum-vision:projector",
                    ],
                    "status": {"value": "loaded"},
                }
            ],
        }

    # ---- GET -----------------------------------------------------------------------------
    def do_GET(self) -> None:  # noqa: N802
        url = urlparse(self.path)
        path = url.path.rstrip("/")
        if path in ("/v1/models", "/models"):
            self._json(self._catalog())
        elif path == "/props":
            self._json({
                "default_generation_settings": {"n_ctx": CONTEXT_LENGTH},
                "model_path": MODEL_ID,
                "modalities": {"vision": True, "audio": False},
                "total_slots": 4,
            })
        elif path == "/health":
            self._json({"status": "ok"})
        elif path == "/runtime":
            # The Windows supervisor reports its model folder here; the bridge has none.
            self._json({"error": "not a supervisor"}, 404)
        else:
            self.state.log(f"GET {self.path} -> 404 (not implemented)")
            self._json({"error": {"message": "not implemented by the model bridge", "type": "not_found"}}, 404)

    # ---- POST ----------------------------------------------------------------------------
    def do_POST(self) -> None:  # noqa: N802
        url = urlparse(self.path)
        path = url.path.rstrip("/")
        try:
            body = self._body()
        except (ValueError, UnicodeDecodeError) as error:
            self._json({"error": {"message": f"invalid JSON: {error}"}}, 400)
            return
        if path in ("/models/load", "/models/unload"):
            self._json({"success": True})
        elif path == "/v1/chat/completions/input_tokens":
            self._json({"input_tokens": estimate_tokens(body)})
        elif path == "/v1/chat/completions":
            self._chat(body)
        elif path.startswith("/sessions/"):
            # Session cache control of the Windows supervisor: an optimisation the bridge does not have.
            self._json({"status": "unsupported", "detail": "model bridge keeps no KV cache"})
        elif path == "/placement/plan":
            self._json({"error": "not a supervisor"}, 404)
        else:
            self.state.log(f"POST {self.path} -> 404 (not implemented) keys={sorted(body)[:12]}")
            self._json({"error": {"message": "not implemented by the model bridge", "type": "not_found"}}, 404)

    # ---- chat ----------------------------------------------------------------------------
    def _chat(self, body: dict) -> None:
        state = self.state
        sequence = state.next_sequence()
        name = f"{sequence:04d}"
        stream = bool(body.get("stream"))
        images = extract_images(state, sequence, body)
        messages = body.get("messages") or []
        meta = {
            "sequence": sequence,
            "receivedAt": time.strftime("%Y-%m-%dT%H:%M:%S"),
            "stream": stream,
            "model": body.get("model"),
            "messages": len(messages),
            "messageHashes": [message_hash(message) for message in messages],
            "tools": tool_names(body),
            "toolChoice": body.get("tool_choice"),
            "parallelToolCalls": body.get("parallel_tool_calls"),
            "maxTokens": body.get("max_tokens"),
            "responseFormat": body.get("response_format"),
            "images": images,
            "estimatedInputTokens": estimate_tokens(body),
            "otherKeys": sorted(key for key in body if key not in ("messages", "tools")),
        }
        write_json(state.requests / f"{name}.json", body)
        write_json(state.requests / f"{name}.meta.json", meta)
        state.log(f"chat {name}: {len(messages)} messages, {len(meta['tools'])} tools, {len(images)} images, stream={stream}")

        if stream:
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "close")
            self.end_headers()
            self.close_connection = True

        response_path = state.responses / f"{name}.json"
        done_path = state.requests / f"{name}.done"
        last_keepalive = time.monotonic()
        while not response_path.exists():
            time.sleep(POLL_SECONDS)
            if stream and time.monotonic() - last_keepalive >= KEEPALIVE_SECONDS:
                last_keepalive = time.monotonic()
                try:
                    # A comment line: keeps the connection alive, the gateway skips it.
                    self.wfile.write(b": waiting for the agent\n\n")
                    self.wfile.flush()
                except OSError:
                    done_path.write_text("cancelled", encoding="utf-8")
                    state.log(f"chat {name}: the gateway closed the request (cancelled)")
                    return
        # The agent writes through a temporary file and renames it, so the content is complete here.
        try:
            answer = json.loads(response_path.read_text(encoding="utf-8"))
        except (ValueError, OSError) as error:
            state.log(f"chat {name}: unreadable response file: {error}")
            answer = {"content": f"[model bridge: unreadable response file: {error}]"}
        try:
            if stream:
                self._stream_answer(name, body, meta, answer)
            else:
                self._json(self._complete_answer(name, body, meta, answer))
            done_path.write_text("answered", encoding="utf-8")
            calls = [call.get("name") for call in answer.get("tool_calls") or []]
            state.log(f"chat {name}: answered ({'tools ' + ', '.join(calls) if calls else 'text'})")
        except OSError as error:
            done_path.write_text("cancelled", encoding="utf-8")
            state.log(f"chat {name}: the gateway closed the request while answering: {error}")

    @staticmethod
    def _tool_calls(body: dict, answer: dict) -> list[dict]:
        offered = tool_names(body)
        normalized = {re.sub(r"[^a-z0-9]+", "_", name.lower()).strip("_"): name for name in offered}
        calls = []
        for index, call in enumerate(answer.get("tool_calls") or []):
            requested = str(call.get("name") or "")
            # The gateway offers transport names (unreal_status); the logical name (unreal.status) is accepted too.
            transport = requested if requested in offered else normalized.get(
                re.sub(r"[^a-z0-9]+", "_", requested.lower()).strip("_"), requested)
            arguments = call.get("arguments")
            text = arguments if isinstance(arguments, str) else json.dumps(arguments if arguments is not None else {}, ensure_ascii=False)
            calls.append({
                "index": index,
                "id": call.get("id") or f"call_{hashlib.sha256((transport + text + str(time.time_ns())).encode()).hexdigest()[:20]}",
                "type": "function",
                "function": {"name": transport, "arguments": text},
            })
        return calls

    def _usage(self, meta: dict, answer: dict) -> dict:
        generated = len(answer.get("content") or "") + len(answer.get("reasoning") or "") + sum(
            len(json.dumps(call, ensure_ascii=False)) for call in answer.get("tool_calls") or [])
        completion = max(1, generated // 4)
        prompt = int(meta["estimatedInputTokens"])
        return {"prompt_tokens": prompt, "completion_tokens": completion, "total_tokens": prompt + completion}

    def _complete_answer(self, name: str, body: dict, meta: dict, answer: dict) -> dict:
        calls = self._tool_calls(body, answer)
        message: dict = {"role": "assistant", "content": answer.get("content") or None}
        if answer.get("reasoning"):
            message["reasoning_content"] = answer["reasoning"]
        if calls:
            message["tool_calls"] = [{key: value for key, value in call.items() if key != "index"} for call in calls]
        return {
            "id": f"chatcmpl-bridge-{name}",
            "object": "chat.completion",
            "created": int(time.time()),
            "model": body.get("model") or MODEL_ID,
            "choices": [{"index": 0, "message": message, "finish_reason": answer.get("finish_reason") or ("tool_calls" if calls else "stop")}],
            "usage": self._usage(meta, answer),
        }

    def _stream_answer(self, name: str, body: dict, meta: dict, answer: dict) -> None:
        created = int(time.time())
        model = body.get("model") or MODEL_ID

        def send(delta: dict | None, finish: str | None = None, extra: dict | None = None) -> None:
            chunk = {
                "id": f"chatcmpl-bridge-{name}",
                "object": "chat.completion.chunk",
                "created": created,
                "model": model,
                "choices": [{"index": 0, "delta": delta or {}, "finish_reason": finish}],
            }
            if extra:
                chunk.update(extra)
            self.wfile.write(b"data: " + json.dumps(chunk, ensure_ascii=False).encode("utf-8") + b"\n\n")
            self.wfile.flush()

        prompt = int(meta["estimatedInputTokens"])
        if body.get("return_progress"):
            self.wfile.write(b"data: " + json.dumps({"prompt_progress": {"total": prompt, "cache": 0, "processed": prompt, "time_ms": 1}}).encode() + b"\n\n")
        send({"role": "assistant", "content": None})
        reasoning = answer.get("reasoning") or ""
        for start in range(0, len(reasoning), 400):
            send({"reasoning_content": reasoning[start:start + 400]})
        content = answer.get("content") or ""
        for start in range(0, len(content), 400):
            send({"content": content[start:start + 400]})
        calls = self._tool_calls(body, answer)
        for call in calls:
            arguments = call["function"]["arguments"]
            send({"tool_calls": [{"index": call["index"], "id": call["id"], "type": "function",
                                  "function": {"name": call["function"]["name"], "arguments": ""}}]})
            for start in range(0, len(arguments), 2000):
                send({"tool_calls": [{"index": call["index"], "function": {"arguments": arguments[start:start + 2000]}}]})
        usage = self._usage(meta, answer)
        send({}, answer.get("finish_reason") or ("tool_calls" if calls else "stop"), {
            "usage": usage,
            "timings": {"prompt_n": prompt, "prompt_ms": 1.0, "predicted_n": usage["completion_tokens"], "predicted_ms": 1.0},
        })
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--state", required=True, help="folder for requests, responses, images and the log")
    parser.add_argument("--port", type=int, default=18191, help="runtime port; the control port is this plus one")
    arguments = parser.parse_args()
    state = State(Path(arguments.state).resolve())
    Handler.state = state
    servers = [ThreadingHTTPServer(("127.0.0.1", port), Handler) for port in (arguments.port, arguments.port + 1)]
    for server in servers:
        server.daemon_threads = True
    (state.root / "bridge.pid").write_text(str(os.getpid()), encoding="utf-8")
    state.log(f"model bridge listening on 127.0.0.1:{arguments.port} (runtime) and :{arguments.port + 1} (control), state {state.root}")
    for server in servers[1:]:
        threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        servers[0].serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        for server in servers:
            server.server_close()
        try:
            (state.root / "bridge.pid").unlink()
        except OSError:
            pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
