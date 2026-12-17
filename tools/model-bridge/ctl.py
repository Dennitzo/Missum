#!/usr/bin/env python3
"""The agent's side of the model bridge: read the next model request, answer it.

  ctl.py wait                      block until the gateway asks the model something, then show it
  ctl.py show 12 [--full]          show request 12 again (--full: every message, not only the new ones)
  ctl.py show 12 --tools           the tool definitions offered in request 12 (names and descriptions)
  ctl.py show 12 --tool unreal_asset   one tool's full JSON schema
  ctl.py show 12 --message 3       one message in full
  ctl.py respond 12 --text "..."   answer with text (ends the model turn)
  ctl.py respond 12 --call unreal_status "{}"            answer with a tool call
  ctl.py respond 12 --call a "{...}" --call b "{...}"    several tool calls in one turn
  ctl.py respond 12 --stdin        answer JSON from stdin: {"content": "...", "reasoning": "...",
                                   "tool_calls": [{"name": "...", "arguments": {...}}]}
  ctl.py respond 12 ... --wait     answer, then wait for the next request (one round trip less)
  ctl.py status                    open and recent requests

The state folder defaults to artifacts/model-bridge/state below the repository (see --state).
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
import time
from pathlib import Path

DEFAULT_STATE = Path(__file__).resolve().parents[2] / "artifacts" / "model-bridge" / "state"


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def sequences(state: Path) -> list[int]:
    return sorted(int(path.name[:-len(".meta.json")]) for path in (state / "requests").glob("[0-9]*.meta.json"))


def is_open(state: Path, sequence: int) -> bool:
    name = f"{sequence:04d}"
    return not (state / "requests" / f"{name}.done").exists() and not (state / "responses" / f"{name}.json").exists()


def logical_key(name: str) -> str:
    return re.sub(r"[^a-z0-9]+", "_", name.lower()).strip("_")


def resolve_tool(requested: str, offered: list[str]) -> str | None:
    """The gateway offers transport names (missum_unreal_asset_a8fab9cb); the logical name (unreal.asset) works too."""
    if requested in offered:
        return requested
    key = logical_key(requested)
    for name in offered:
        bare = re.sub(r"_[0-9a-f]{8}$", "", name)
        if key in (logical_key(name), logical_key(bare), logical_key(bare.removeprefix("missum_"))):
            return name
    return None


def clip(text: str, limit: int) -> str:
    if limit <= 0 or len(text) <= limit:
        return text
    head = limit * 2 // 3
    return text[:head] + f"\n… [{len(text) - limit} of {len(text)} characters left out] …\n" + text[-(limit - head):]


def render_content(content, limit: int) -> str:
    if content is None:
        return ""
    if isinstance(content, str):
        return clip(content, limit)
    parts = []
    for part in content:
        if part.get("type") == "text":
            parts.append(clip(part.get("text") or "", limit))
        elif part.get("type") == "image_url":
            image = part.get("image_url") or {}
            parts.append(f"[image {image.get('url')} · {image.get('bytes', '?')} bytes]")
        else:
            parts.append("[" + json.dumps(part, ensure_ascii=False)[:200] + "]")
    return "\n".join(parts)


def render_message(index: int, message: dict, limit: int) -> str:
    role = message.get("role", "?")
    head = f"--- [{index}] {role}"
    if message.get("tool_call_id"):
        head += f" (result of {message['tool_call_id']})"
    lines = [head]
    if message.get("reasoning_content"):
        lines.append("(reasoning) " + clip(message["reasoning_content"], min(limit, 600)))
    text = render_content(message.get("content"), limit)
    if text:
        lines.append(text)
    for call in message.get("tool_calls") or []:
        function = call.get("function") or {}
        lines.append(f"→ call {function.get('name')} id={call.get('id')}\n  {clip(function.get('arguments') or '', limit)}")
    return "\n".join(lines)


def base_prefix(state: Path, sequence: int, hashes: list[str]) -> tuple[int, int]:
    """The earlier request sharing the longest message prefix: only what follows it is new."""
    best = (0, 0)
    for earlier in reversed([number for number in sequences(state) if number < sequence][-40:]):
        other = read_json(state / "requests" / f"{earlier:04d}.meta.json").get("messageHashes") or []
        common = 0
        for mine, theirs in zip(hashes, other):
            if mine != theirs:
                break
            common += 1
        if common > best[1]:
            best = (earlier, common)
    return best


def show(state: Path, sequence: int, arguments) -> None:
    name = f"{sequence:04d}"
    meta = read_json(state / "requests" / f"{name}.meta.json")
    body = read_json(state / "requests" / f"{name}.json")
    messages = body.get("messages") or []
    if getattr(arguments, "tool", None):
        wanted = resolve_tool(arguments.tool, meta.get("tools") or [])
        for tool in body.get("tools") or []:
            if tool.get("function", {}).get("name") == wanted:
                print(json.dumps(tool, ensure_ascii=False, indent=1))
                return
        print(f"Tool {arguments.tool} is not offered in request {name}.")
        return
    if getattr(arguments, "tools", False):
        for tool in body.get("tools") or []:
            function = tool.get("function") or {}
            properties = (function.get("parameters") or {}).get("properties") or {}
            print(f"* {function.get('name')}({', '.join(properties)})\n    {clip(function.get('description') or '', arguments.limit)}")
        return
    if getattr(arguments, "message", None) is not None:
        print(render_message(arguments.message, messages[arguments.message], 0))
        return
    earlier, common = (0, 0) if getattr(arguments, "full", False) else base_prefix(state, sequence, meta.get("messageHashes") or [])
    state_text = "open" if is_open(state, sequence) else "closed"
    print(f"=== request {name} ({state_text}) · {meta['messages']} messages · {len(meta['tools'])} tools · stream={meta['stream']}"
          f" · tool_choice={meta.get('toolChoice')} · parallel={meta.get('parallelToolCalls')} · max_tokens={meta.get('maxTokens')}"
          f" · ~{meta['estimatedInputTokens']} tokens")
    if meta.get("responseFormat"):
        print("response_format: " + clip(json.dumps(meta["responseFormat"], ensure_ascii=False), 1500))
    if meta.get("images"):
        print("images: " + " | ".join(meta["images"]))
    if common:
        base_tools = read_json(state / "requests" / f"{earlier:04d}.meta.json").get("tools") or []
        print(f"(messages 0..{common - 1} unchanged since request {earlier:04d}; showing the new ones)")
        if base_tools != meta["tools"]:
            print("tools changed: " + ", ".join(meta["tools"]))
    else:
        print("tools: " + (", ".join(meta["tools"]) or "none"))
    for index in range(common, len(messages)):
        print(render_message(index, messages[index], arguments.limit))


def wait(state: Path, arguments) -> int:
    deadline = time.monotonic() + arguments.timeout
    while True:
        pending = [number for number in sequences(state) if is_open(state, number)]
        if pending:
            for number in pending:
                show(state, number, arguments)
            return 0
        if time.monotonic() >= deadline:
            print(f"No model request within {arguments.timeout} s.")
            return 3
        time.sleep(0.2)


def respond(state: Path, arguments) -> int:
    name = f"{arguments.sequence:04d}"
    meta_path = state / "requests" / f"{name}.meta.json"
    if not meta_path.exists():
        print(f"Request {name} does not exist.")
        return 2
    if not is_open(state, arguments.sequence):
        print(f"Request {name} is already closed (answered or cancelled by the gateway).")
        return 2
    if arguments.stdin:
        answer = json.loads(sys.stdin.read())
    else:
        answer = {}
        if arguments.text is not None:
            answer["content"] = arguments.text
        if arguments.text_file:
            answer["content"] = Path(arguments.text_file).read_text(encoding="utf-8")
        if arguments.reasoning:
            answer["reasoning"] = arguments.reasoning
        calls = []
        for tool, raw in arguments.call or []:
            calls.append({"name": tool, "arguments": json.loads(raw)})
        if calls:
            answer["tool_calls"] = calls
    if not answer.get("content") and not answer.get("tool_calls"):
        print("An answer needs text or at least one tool call.")
        return 2
    offered = read_json(meta_path).get("tools") or []
    for call in answer.get("tool_calls") or []:
        transport = resolve_tool(call["name"], offered)
        if transport is None and not arguments.force:
            print(f"Tool {call['name']} is not offered in request {name}. Offered: {', '.join(offered) or 'none'}. (--force sends it anyway.)")
            return 2
        call["name"] = transport or call["name"]
    target = state / "responses" / f"{name}.json"
    temporary = target.with_suffix(".json.tmp")
    temporary.write_text(json.dumps(answer, ensure_ascii=False, indent=1), encoding="utf-8")
    os.replace(temporary, target)
    print(f"Answered request {name}.")
    if arguments.wait:
        # Let the bridge stream this answer and the gateway run the tool before looking for the next request.
        end = time.monotonic() + 10
        while time.monotonic() < end and not (state / "requests" / f"{name}.done").exists():
            time.sleep(0.1)
        return wait(state, arguments)
    return 0


def status(state: Path) -> int:
    numbers = sequences(state)
    for number in numbers[-15:]:
        name = f"{number:04d}"
        meta = read_json(state / "requests" / f"{name}.meta.json")
        done = state / "requests" / f"{name}.done"
        outcome = done.read_text(encoding="utf-8") if done.exists() else ("answer written" if (state / "responses" / f"{name}.json").exists() else "OPEN")
        print(f"{name}  {meta['receivedAt']}  {meta['messages']:>3} messages  {len(meta['tools']):>2} tools  {outcome}")
    if not numbers:
        print("No model request yet.")
    return 0


def main() -> int:
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8", errors="replace")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--state", default=os.environ.get("MISSUM_MODEL_BRIDGE_STATE") or str(DEFAULT_STATE))
    commands = parser.add_subparsers(dest="command", required=True)

    def common(command) -> None:
        command.add_argument("--limit", type=int, default=6000, help="characters shown per message (0 = all)")
        command.add_argument("--timeout", type=float, default=540, help="seconds to wait for a request")
        command.add_argument("--full", action="store_true", help="show every message, not only the new ones")

    waiting = commands.add_parser("wait")
    common(waiting)
    showing = commands.add_parser("show")
    showing.add_argument("sequence", type=int)
    showing.add_argument("--tools", action="store_true")
    showing.add_argument("--tool")
    showing.add_argument("--message", type=int)
    common(showing)
    responding = commands.add_parser("respond")
    responding.add_argument("sequence", type=int)
    responding.add_argument("--text")
    responding.add_argument("--text-file")
    responding.add_argument("--reasoning")
    responding.add_argument("--call", nargs=2, action="append", metavar=("TOOL", "JSON"))
    responding.add_argument("--stdin", action="store_true")
    responding.add_argument("--force", action="store_true")
    responding.add_argument("--wait", action="store_true")
    common(responding)
    commands.add_parser("status")
    arguments = parser.parse_args()
    state = Path(arguments.state).resolve()
    if not (state / "requests").is_dir():
        print(f"No bridge state at {state}. Start the bridge first (tools/model-bridge/start.ps1).")
        return 2
    if arguments.command == "wait":
        return wait(state, arguments)
    if arguments.command == "show":
        show(state, arguments.sequence, arguments)
        return 0
    if arguments.command == "respond":
        return respond(state, arguments)
    return status(state)


if __name__ == "__main__":
    sys.exit(main())
