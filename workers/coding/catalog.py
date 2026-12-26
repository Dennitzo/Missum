"""Discover complete local GGUF models and supervise the native llama.cpp router.

Model files are only read. Generated presets and logs use a separate state directory.
No network access, downloads, model conversion, or Unsloth code is used here.
"""
from __future__ import annotations

import argparse
import ast
import base64
from contextlib import contextmanager
import ctypes
import csv
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import select
import signal
import socket
import struct
import subprocess
import sys
import threading
import time
import urllib.request
import urllib.error
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from image_runtime import (COMPANION_MODEL, ImageCancelled, RuntimeInstaller, discover_image_models, draw, find_server,
                           required_bytes)
from kv_measurements import KvMeasurements
from projector_precision import prepare_copies, usable_projector
from session_cache import NativeSessionCache, PreparationCancelledError, PreparationProgress, PreparationTimeoutError, \
    PREPARATION_DRAIN_SECONDS, PREPARATION_FIRST_PROGRESS_SECONDS, SUBAGENT_SUFFIX

SHARD = re.compile(r"^(.*)-([0-9]{5})-of-([0-9]{5})\.gguf$", re.IGNORECASE)
# One named accelerator ("CUDA0", "Vulkan1"): the model's KV cache does not depend on which one.
SINGLE_DEVICE_PLACEMENT = re.compile(r"(?:CUDA|Vulkan|ROCm|SYCL|Metal)\d+", re.IGNORECASE)
# Installed native runtime folders: "b13171" or "b13171-mix-036ab38-cuda13-older" (release, then the patch mix).
RUNTIME_RELEASE = re.compile(r"(b\d+)(?:-|$)")
MTP_MARKER = re.compile(r"(?:^|[-_.])mtp(?=[-_.]|$)", re.IGNORECASE)
QUANTIZATION = r"(?:ud[-_.])?(?:(?:iq|tq|q|bf|f|fp)\d+(?:_[a-z0-9]+)*|mxfp\d+(?:_[a-z0-9]+)*)"
QUANTIZATION_SUFFIX = re.compile(r"(?:^|[-_.])" + QUANTIZATION + r"$", re.IGNORECASE)
NEXTN_TENSOR = re.compile(r"^blk\.(\d+)\.(.*)$")
NON_TEXT = re.compile(r"(?:^|[-_./])(?:mmproj|ggml-vocab|embedding|embed|asr|whisper|clip|vae|diffusion|mtp)(?:[-_./]|$)", re.IGNORECASE)
NON_TEXT_ARCHITECTURES = ("bert", "nomic-bert", "jina-bert", "embedding", "t5", "clip", "mclip", "wavtokenizer", "whisper", "dflash")
EMBEDDING_ARCHITECTURES = ("bert", "nomic-bert", "jina-bert", "embedding")
MTP_DRAFT_TOKENS = 2
MOE_PROMPT_LOOKUP_TOKENS = 5
MTP_TOKENS_ENVIRONMENT = "MISSUM_MTP_DRAFT_TOKENS"
MTP_SWITCH_ENVIRONMENT = "MISSUM_MTP_DISABLED"
# The exact spellings the installed router has to advertise before a preset may
# ask for speculation; verified against llama.cpp b12347-mix-241a0f3.
MTP_REQUIRED_FLAGS = ("--spec-type", "--spec-draft-model", "--spec-draft-n-max")
# Draft models of their own architecture (DFlash; DeepSeek ships it as "dspark-<model>.gguf"). They carry no NextN
# head, so mtp_kind cannot see them; the Unsloth llama.cpp build loads them with --spec-type draft-dspark or
# draft-dflash next to the target (--spec-draft-model). The official build lacks these speculation types.
DRAFT_ARCHITECTURES = ("dflash",)
_MTP_CAPABILITY = {}
_METADATA_CACHE = {}
# Counter instance of each GPU's physical node on a linked WDDM adapter ("CUDA0" -> instance),
# asked from Windows by PCI bus (identify_linked_nodes), else learned from the first single-GPU load.
_LINKED_NODES = {}
LINKED_NODE = re.compile(r"^(luid_0x[0-9a-f]+_0x[0-9a-f]+)_phys_(\d+)$", re.IGNORECASE)
LINKED_NODE_MINIMUM_GROWTH = 1024**3
# llama-fit-params projects weights, KV and compute buffers of the main context. Each native
# process also holds its own CUDA context, and the multimodal projector comes on top.
NATIVE_PROCESS_OVERHEAD_BYTES = 512 * 1024**2
SCALAR_SIZES = {0: 1, 1: 1, 2: 2, 3: 2, 4: 4, 5: 4, 6: 4, 7: 1, 10: 8, 11: 8, 12: 8}


def read_exact(stream, length):
    data = stream.read(length)
    if len(data) != length:
        raise ValueError("Truncated GGUF metadata")
    return data


def u64(stream):
    return struct.unpack("<Q", read_exact(stream, 8))[0]


def read_string(stream):
    size = u64(stream)
    if size > 16 * 1024 * 1024:
        raise ValueError("GGUF metadata string exceeds bound")
    return read_exact(stream, size).decode("utf-8", errors="replace")


def skip_bytes(stream, length):
    # BufferedReader.seek(…, SEEK_CUR) can query the underlying remote file
    # pointer for every token string. Consume small metadata values from the
    # read buffer instead, avoiding hundreds of thousands of SMB seeks.
    if length <= 64 * 1024:
        read_exact(stream, length)
    else:
        stream.seek(length, 1)


def skip_value(stream, kind):
    if kind == 8:
        length = u64(stream)
        if length > 16 * 1024 * 1024:
            raise ValueError("GGUF metadata string exceeds bound")
        skip_bytes(stream, length)
    elif kind == 9:
        element = struct.unpack("<I", read_exact(stream, 4))[0]
        count = u64(stream)
        if count > 10_000_000 or element == 9:
            raise ValueError("Invalid GGUF array")
        if element in SCALAR_SIZES:
            skip_bytes(stream, SCALAR_SIZES[element] * count)
        else:
            for _ in range(count):
                skip_value(stream, element)
    elif kind in SCALAR_SIZES:
        skip_bytes(stream, SCALAR_SIZES[kind])
    else:
        raise ValueError("Unknown GGUF value kind")


def model_metadata(path, allow_metadata_only=False, inspect_mtp=False):
    stat = path.stat()
    if stat.st_size < (24 if allow_metadata_only else 1024 * 1024):
        return None
    cache_key = (str(path), stat.st_size, stat.st_mtime_ns, allow_metadata_only, inspect_mtp)
    # One lookup: requests for both instances run at the same time and may clear a full cache.
    if (cached := _METADATA_CACHE.get(cache_key)) is not None:
        return cached
    with path.open("rb", buffering=64 * 1024) as stream:
        magic, version, tensors, count = struct.unpack("<4sIQQ", read_exact(stream, 24))
        if magic != b"GGUF" or version not in (2, 3) or (tensors == 0 and not allow_metadata_only) or count > 100_000:
            return None
        metadata = {"general.type": "model", "tensor_count": tensors}
        for _ in range(count):
            key = read_string(stream)
            kind = struct.unpack("<I", read_exact(stream, 4))[0]
            if key in ("general.architecture", "general.type", "general.name", "tokenizer.chat_template") and kind == 8:
                metadata[key] = read_string(stream)
            elif key.endswith((".context_length", ".pooling_type", ".block_count", ".embedding_length", ".vocab_size",
                               ".attention.head_count", ".attention.head_count_kv", ".attention.key_length",
                               ".attention.value_length", ".attention.indexer.key_length", ".ssm.state_size", ".ssm.inner_size",
                               ".ssm.group_count", ".ssm.conv_kernel", ".full_attention_interval",
                               ".nextn_predict_layers", ".expert_count",
                               "general.alignment")) and kind == 4:
                metadata[key] = struct.unpack("<I", read_exact(stream, 4))[0]
            else:
                skip_value(stream, kind)
        # A zero-tensor first shard can end exactly at its metadata boundary.
        # Seeking beyond EOF still indicates truncated metadata.
        end = stream.tell()
        if end > stat.st_size or (end == stat.st_size and not (allow_metadata_only and tensors == 0)):
            return None
        if inspect_mtp:
            if tensors > 1_000_000:
                return None
            block_indices = set()
            prediction_blocks = set()
            projection_blocks = set()
            offsets = []
            for _ in range(tensors):
                name = read_string(stream)
                dimensions = struct.unpack("<I", read_exact(stream, 4))[0]
                if not 1 <= dimensions <= 4:
                    return None
                read_exact(stream, dimensions * 8 + 4)
                offsets.append((u64(stream), name))
                if name == "per_layer_token_embd.weight":
                    metadata["has_engram_table"] = True
                if name == "token_embd.weight":
                    metadata["has_token_embedding"] = True
                if match := NEXTN_TENSOR.fullmatch(name):
                    index, tail = int(match[1]), match[2]
                    block_indices.add(index)
                    if tail.startswith("nextn."):
                        prediction_blocks.add(index)
                        if tail == "nextn.eh_proj.weight":
                            projection_blocks.add(index)
            # A prediction layer is a complete decoder layer that additionally
            # carries blk.N.nextn.* tensors. Block indices holding prediction
            # tensors are therefore head blocks and never base layers, even
            # though they also hold ordinary attention and feed-forward weights.
            metadata["mtp_projection_blocks"] = frozenset(projection_blocks)
            metadata["mtp_base_blocks"] = frozenset(block_indices - prediction_blocks)
            # llama.cpp keeps Qwen's lazy PLE lookup table file-backed.
            alignment = metadata.get("general.alignment", 32)
            if alignment > 0 and not alignment & (alignment - 1):
                payload = stat.st_size - ((stream.tell() + alignment - 1) // alignment * alignment)
                offsets.sort()
                if offsets and offsets[-1][0] < payload:
                    offsets.append((payload, ""))
                    metadata["lazy_ple_bytes"] = sum(end - begin
                        for (begin, name), (end, _) in zip(offsets, offsets[1:])
                        if name == "per_layer_token_embd.weight")
        if len(_METADATA_CACHE) > 512:
            _METADATA_CACHE.clear()
        _METADATA_CACHE[cache_key] = metadata
        return metadata


def is_text_model(path, allow_metadata_only=False):
    if NON_TEXT.search(path.name) or COMPANION_MODEL.match(path.name):
        return False
    metadata = model_metadata(path, allow_metadata_only)
    if metadata is None:
        return False
    architecture = metadata.get("general.architecture", "").lower()
    return bool(architecture) and metadata["general.type"] == "model" and not NON_TEXT.search(architecture) and not architecture.startswith(NON_TEXT_ARCHITECTURES)


def is_tensor_shard(path):
    # Unsloth may place tokenizer/architecture metadata in a zero-tensor first
    # shard. Subsequent shards carry tensors and only split metadata.
    if path.stat().st_size < 1024 * 1024:
        return False
    with path.open("rb") as stream:
        magic, version, tensors, count = struct.unpack("<4sIQQ", read_exact(stream, 24))
        return magic == b"GGUF" and version in (2, 3) and tensors > 0 and count <= 100_000


def matching_projector(path, root):
    # A quantization subfolder may use the projector beside it in the same HF
    # snapshot. Never borrow a projector from another snapshot or model repo.
    stop = path.parent
    for parent in path.parents:
        if parent.parent.name == "snapshots":
            stop = parent
            break
        if parent == root:
            break
    current = path.parent
    while current.is_relative_to(root):
        candidates = []
        for projector in current.glob("mmproj*.gguf"):
            if projector.is_file() and projector.resolve().is_relative_to(root):
                metadata = model_metadata(projector)
                if metadata and metadata.get("general.architecture") in ("clip", "mclip"):
                    candidates.append(projector)
        if candidates:
            return candidates[0] if len(candidates) == 1 else None
        if current == stop:
            break
        current = current.parent
    return None


JINJA_STRING = re.compile(r"'(?:\\.|[^'\\])*'|\"(?:\\.|[^\"\\])*\"", re.DOTALL)


def _jinja_statements(template):
    """Read statement blocks without interpreting comments, raw text or examples."""
    position = 0
    opening = re.compile(r"\{([%#{])")
    while match := opening.search(template, position):
        kind = match.group(1)
        end_token = {"%": "%}", "#": "#}", "{": "}}"}[kind]
        start = match.end()
        if kind == "#":
            end = template.find(end_token, start)
        else:
            cursor = start
            end = -1
            while cursor < len(template):
                if template[cursor] in "'\"":
                    literal = JINJA_STRING.match(template, cursor)
                    if literal is None:
                        break  # Malformed template: do not infer capabilities.
                    cursor = literal.end()
                elif template.startswith(end_token, cursor):
                    end = cursor
                    break
                else:
                    cursor += 1
        if end < 0:
            break
        position = end + len(end_token)
        if kind != "%":
            continue
        code = template[start:end].strip().strip("-+").strip()
        if code == "raw":
            raw_end = re.search(r"\{%[-+]?\s*endraw\s*[-+]?%\}", template[position:])
            if raw_end is None:
                break
            position += raw_end.end()
            continue
        yield code


def _jinja_thinking_controls(statements):
    """Read boolean inputs from executable Jinja conditions, not message data."""
    controls = set()
    for code in statements:
        condition = re.match(r"(?:if|elif)\s+(.+)", code, re.DOTALL)
        if condition is None:
            continue
        expression = JINJA_STRING.sub(" ", condition.group(1))
        tokens = re.findall(r"[A-Za-z_][A-Za-z0-9_]*|[^\s]", expression)
        for index, token in enumerate(tokens):
            if token not in ("thinking", "enable_thinking"):
                continue
            previous = tokens[index - 1] if index else None
            following = tokens[index + 1] if index + 1 < len(tokens) else None
            if previous != "." and following not in (".", "("):
                controls.add(token)
    return controls


def _mapped_reasoning_levels(statements):
    # Some templates validate the input against a named, literal dictionary of
    # effort levels to numeric strengths. Resolve that declaration, not words
    # in comments, system text, exception messages or tool schemas.
    maps = set()
    for statement in statements:
        if not re.match(r"(?:if|elif)\s", statement):
            continue
        expression = JINJA_STRING.sub(" ", statement)
        for use in re.finditer(r"\breasoning_effort\s+(?:not\s+)?in\s+([A-Za-z_]\w*)\b(?!\s*[.\[(])", expression):
            if not expression[:use.start()].rstrip().endswith("."):
                maps.add(use.group(1))
    if len(maps) != 1:
        return []
    name = maps.pop()
    declarations = [match.group(1) for code in statements
                    if (match := re.fullmatch(rf"set\s+{name}\s*=\s*(.+)", code, re.DOTALL))]
    if len(declarations) != 1 or len(declarations[0]) > 2048 or not declarations[0].startswith("{"):
        return []
    try:
        mapping = ast.literal_eval(declarations[0])
    except (ValueError, SyntaxError):
        return []
    if (not isinstance(mapping, dict) or not 1 <= len(mapping) <= 24
            or any(not isinstance(level, str) or not re.fullmatch(r"[a-z][a-z0-9_-]{0,31}", level)
                   or type(value) not in (int, float) for level, value in mapping.items())):
        return []
    return list(mapping)


def _aliased_reasoning_levels(statements):
    # Some templates copy the input first and validate the copy (NemoChonk:
    # "set effort = reasoning_effort | default('high', true)", then "if effort
    # not in ['low', 'high', 'max']"). Only a variable set from the input counts.
    aliases = {match.group(1) for code in statements
               if (match := re.match(r"set\s+([A-Za-z_]\w*)\s*=\s*\(?\s*reasoning_effort\b(?!\s*(?:[.\[(]|(?:not\s+)?in\b|[=!<>]))", code))}
    levels = []
    for code in statements:
        if not re.match(r"(?:if|elif)\s", code):
            continue
        for use in re.finditer(r"(?<![\w.])([A-Za-z_]\w*)\s+(?:not\s+)?in\s*[\[(]([^\])]{1,512})[\])]", code):
            if use.group(1) in aliases and not code[:use.start()].rstrip().endswith("."):
                levels.extend(re.findall(r"['\"]([a-z][a-z0-9_-]{0,31})['\"]", use.group(2)))
    return levels


DISABLED_REASONING_WORDS = ("off", "disabled")


def reasoning_profile(metadata):
    """Only select effort values supported by this model's actual template."""
    template = metadata.get("tokenizer.chat_template", "")
    architecture = metadata.get("general.architecture", "")
    statements = list(_jinja_statements(template))
    thinking_controls = _jinja_thinking_controls(statements)
    mapped = _mapped_reasoning_levels(statements)
    levels = list(mapped)
    if not levels:
        for match in re.finditer(r"(?:resolved_)?reasoning_(?:effort|strength)\s+(?:not\s+)?in\s*[\[(]([^\])]{1,512})[\])]", template):
            levels.extend(re.findall(r"['\"]([a-z][a-z0-9_-]{0,31})['\"]", match.group(1)))
    if not levels:
        levels = _aliased_reasoning_levels(statements)
    levels = list(dict.fromkeys(levels))
    if not levels and (architecture == "gpt-oss" or "gpt-oss" in metadata.get("general.name", "").lower()) and "reasoning_effort" in template:
        levels = ["low", "medium", "high"]
    if levels:
        # A template with its own word for "no reasoning" (Qwen4: xhigh, high, low, off) gets one
        # "none" in its place. The gateway sends the template's word, which the preset records.
        disabled = next((word for word in DISABLED_REASONING_WORDS if word in levels), None)
        if disabled is not None:
            levels = ["none"] + [level for level in levels if level not in (disabled, "none")]
        if not mapped and "enable_thinking" in thinking_controls and "none" not in levels:
            levels.insert(0, "none")
        highest = next((level for level in ("max", "ultra", "xhigh", "high", "medium", "low", "minimal") if level in levels), None)
        profile = {"enabled": True, "effort": highest, "budget": -1, "levels": levels, "mode": "llama-native"}
        if disabled is not None:
            profile["disabled"] = disabled
        return profile
    if "enable_thinking" in thinking_controls:
        return {"enabled": True, "effort": None, "budget": -1, "levels": ["none", "on"], "mode": "llama-toggle"}
    if "thinking" in thinking_controls:
        return {"enabled": True, "effort": None, "budget": -1, "levels": ["none", "on"], "mode": "llama-thinking-toggle"}
    if "<think>" in template or "<|channel>analysis" in template:
        return {"enabled": None, "effort": None, "budget": -1, "levels": ["on"], "mode": "llama-fixed"}
    return {"enabled": None, "effort": None, "budget": -1, "levels": [], "mode": "automatic"}


def resolve_model_catalog_root(root):
    """Accept either a GGUF/HF hub directory or its Hugging Face cache parent.

    Keep IDs relative to the actual hub, so selecting ``Huggingface`` instead
    of ``Huggingface/hub`` does not rename the same installed models. This also
    avoids walking datasets/xet caches on a network share.
    """
    root = Path(root).expanduser().resolve(strict=True)
    if not root.is_dir():
        raise NotADirectoryError(f"AI model directory is not a directory: {root}")
    if root.name.lower() != "hub":
        hub = root / "hub"
        try:
            hub.stat()
        except (FileNotFoundError, NotADirectoryError):
            return root
        if hub.is_dir() and any(child.name.startswith("models--") and child.is_dir() for child in hub.iterdir()):
            return hub.resolve(strict=True)
    return root


def mtp_tensor_layout(shards):
    """Measure block roles from tensor names: (base indices, head indices).

    Returns None when a shard cannot be inspected, so callers treat an unknown
    layout as unusable instead of guessing.
    """
    base_blocks, head_blocks = set(), set()
    for shard in shards:
        layout = model_metadata(shard, allow_metadata_only=True, inspect_mtp=True)
        if not layout:
            return None
        base_blocks |= layout["mtp_base_blocks"]
        head_blocks |= layout["mtp_projection_blocks"]
    return base_blocks, head_blocks


def mtp_kind(metadata, shards, marked=False):
    """Classify a GGUF by its tensor layout, not by arithmetic on its counters.

    The declared numbers disagree between exports and must not veto a measured
    head: the real unsloth prediction companion declares the full target depth
    plus one (block_count 49 for a 48 layer model) with nextn_predict_layers 1,
    other exports declare only their own single layer, and a target whose head
    was split into a companion file declares nothing at all. The tensor
    directory is what decides - exactly as in llama.cpp, which loads the draft
    only when the NextN projection tensor is really present.

    ``marked`` marks a name or path that announces a prediction companion; such
    a file is never offered as a chat model even if it carries base layers.
    """
    if not metadata.get("general.architecture"):
        return None
    try:
        layout = mtp_tensor_layout(shards)
    except (OSError, ValueError, struct.error):
        return None
    if not layout:
        return None
    base_blocks, head_blocks = layout
    if not head_blocks:
        # No projection tensor: no predictor, whatever the metadata claims.
        return None
    if not base_blocks or marked:
        return "sidecar"
    return "embedded"


def mtp_scope(path, root):
    for parent in path.parents:
        if parent == root:
            break
        if parent.parent.name.casefold() == "snapshots":
            return parent
    for parent in path.parents:
        if parent == root:
            break
        if parent.name.casefold() == "mtp":
            return parent.parent
    return path.parent.parent if QUANTIZATION_SUFFIX.fullmatch(path.parent.name) and path.parent != root else path.parent


def mtp_family(name):
    name = MTP_MARKER.sub("-", name)
    name = QUANTIZATION_SUFFIX.sub("", name)
    name = re.sub(r"(?:^|[-_.])(?:shared|gguf)$", "", name, flags=re.IGNORECASE)
    return re.sub(r"[^\w]+|_", "", name.casefold())


def matching_mtp(model, candidates, scopes):
    """Return every usable prediction companion for one model, best one first.

    A companion may carry no base layer of its own (the usual split export), the
    whole base stack, or the base stack minus its prediction layers, so all
    three relations are valid. Identity stays strict: same architecture, same
    cache scope and matching embedding width and vocabulary whenever both sides
    declare them. The base depth is measured from the tensor layout because a
    companion that shares embeddings with its target still declares the full
    target depth in its header.
    """
    scope, family, metadata, _ = model
    architecture = metadata["general.architecture"]
    blocks = metadata.get(f"{architecture}.block_count", 0)
    nextn = metadata.get(f"{architecture}.nextn_predict_layers", 0)
    matches = []
    for draft_scope, draft_family, draft, shards in candidates:
        if draft_scope != scope or draft["general.architecture"] != architecture:
            continue
        if draft_family != family and (draft_family or scopes[scope] != {family}):
            continue
        layout = mtp_tensor_layout(shards)
        if layout is None:
            continue
        # "shared-" heads borrow token_embd from the running target. The official
        # llama.cpp build cannot borrow tensors and rejects such a draft at load
        # time (check_tensor_dims: token_embd.weight not found), which would
        # silently cost the whole speculation. Only self-contained heads qualify.
        if not any((model_metadata(shard, allow_metadata_only=True, inspect_mtp=True) or {}).get("has_token_embedding")
                   for shard in shards):
            continue
        draft_base_blocks = len(layout[0])
        declared_base = draft.get(f"{architecture}.block_count", 0) - draft.get(f"{architecture}.nextn_predict_layers", 0)
        if draft_base_blocks not in (0, blocks, blocks - nextn) and declared_base not in (0, blocks, blocks - nextn):
            continue
        dimensions = (f"{architecture}.embedding_length", f"{architecture}.vocab_size")
        if any(metadata.get(key) and draft.get(key) and metadata[key] != draft[key] for key in dimensions):
            continue
        try:
            size = sum(shard.stat().st_size for shard in shards)
        except OSError:
            continue
        matches.append((not draft_family, size, str(shards[0]), shards))
    if not matches:
        return []
    # The main model verifies candidate tokens at load time. Among equally
    # specific companions the smallest one wins, to keep GPU memory for the main
    # model; the path keeps the order stable when two files are equally large.
    matches.sort(key=lambda item: (item[0], item[1], item[2]))
    return [item[3] for item in matches]


def matching_dflash(model, candidates):
    """The DFlash/DSpark draft of a model: same snapshot, same embedding width, same declared model name.

    Returns (shards, spec type, whether the draft has experts) for the smallest matching draft, or None.
    """
    scope, _, metadata, _ = model
    architecture = metadata["general.architecture"]
    width = metadata.get(f"{architecture}.embedding_length")
    # Releases spell the same name with spaces in one file and hyphens in the other.
    def normalized(value):
        return re.sub(r"[^0-9a-z]+", "", str(value or "").casefold())
    name = normalized(metadata.get("general.name"))
    matches = []
    for draft_scope, draft, shards, spec_type in candidates:
        draft_architecture = draft["general.architecture"]
        if draft_scope != scope or not width or draft.get(f"{draft_architecture}.embedding_length") != width:
            continue
        if name and normalized(draft.get("general.name")) not in ("", name):
            continue
        size = sum(shard.stat().st_size for shard in shards)
        experts = (draft.get(f"{draft_architecture}.expert_count") or 0) > 1
        matches.append((size, str(shards[0]), shards, spec_type, experts))
    if not matches:
        return None
    matches.sort(key=lambda item: (item[0], item[1]))
    return matches[0][2], matches[0][3], matches[0][4]


def matching_engram(path, root, metadata, shards):
    if metadata["general.architecture"] != "deepseek41" or len(shards) != 1:
        return None
    inspected = model_metadata(path, inspect_mtp=True)
    if not inspected or inspected.get("has_engram_table"):
        return None
    family = re.match(r"(DeepSeek-V4\.1-Flash-\d+)-", path.name, re.IGNORECASE)
    if not family:
        return None
    scope = mtp_scope(path, root)
    for directory in (path.parent, path.parent / "engram", scope / "engram"):
        matches = []
        for candidate in directory.glob(f"{family[1]}-engram-*.gguf_file"):
            if candidate.is_file() and candidate.resolve().is_relative_to(root):
                sidecar = model_metadata(candidate, inspect_mtp=True)
                if sidecar and sidecar.get("has_engram_table"):
                    matches.append(candidate)
        if matches:
            return matches[0] if len(matches) == 1 else None
    return None


def discover_models(root):
    root = resolve_model_catalog_root(root)
    found = []
    mtp_drafts = []
    dflash_drafts = []
    mtp_models = []
    mtp_families = {}
    for path in sorted(root.rglob("*.gguf")):
        try:
            # HF symlinks may target blobs within this mount, never other host paths.
            if not path.resolve().is_relative_to(root):
                continue
            match = SHARD.match(path.name)
            if match:
                stem, index, total = match.groups()
                if int(index) != 1 or not 1 <= int(total) <= 128:
                    continue
                shards = [path.with_name(f"{stem}-{part:05d}-of-{int(total):05d}.gguf") for part in range(1, int(total) + 1)]
                if not all(part.is_file() and part.resolve().is_relative_to(root) for part in shards):
                    continue
                metadata = model_metadata(shards[0], allow_metadata_only=True)
                if not metadata or (metadata["tensor_count"] == 0 and len(shards) == 1) or not all(is_tensor_shard(part) for part in shards[1:]):
                    continue
                name = stem
            else:
                shards = [path]
                metadata = model_metadata(path)
                if not metadata:
                    continue
                name = path.stem
            safe_name = re.sub(r"[^A-Za-z0-9_.-]", "_", name)[:160]
            digest = hashlib.sha256(path.relative_to(root).as_posix().encode()).hexdigest()[:12]
            architecture = metadata.get("general.architecture", "").lower()
            if not architecture or metadata["general.type"] != "model":
                continue
            scope = mtp_scope(path, root)
            if architecture in DRAFT_ARCHITECTURES:
                allowed_target = scope.parent.parent if scope.parent.name.casefold() == "snapshots" else scope
                if all(part.resolve().is_relative_to(allowed_target) and not any(char in str(part) for char in "\r\n")
                       for part in shards):
                    spec_type = "draft-dspark" if name.casefold().startswith("dspark") else "draft-dflash"
                    dflash_drafts.append((scope, metadata, tuple(shards), spec_type))
                continue
            marked = bool(MTP_MARKER.search(name)
                          or any(parent.casefold() == "mtp" for parent in path.relative_to(scope).parts[:-1]))
            kind = mtp_kind(metadata, shards, marked)
            if kind == "sidecar":
                allowed_target = scope.parent.parent if scope.parent.name.casefold() == "snapshots" else scope
                if all(part.resolve().is_relative_to(allowed_target) and not any(char in str(part) for char in "\r\n")
                       for part in shards):
                    mtp_drafts.append((scope, mtp_family(name), metadata, tuple(shards)))
                continue
            if marked:
                # Incomplete or incompatible prediction heads are not chat models.
                continue
            context = metadata.get(architecture + ".context_length")
            # Do not invent a supported context for incomplete/unknown metadata.
            if not isinstance(context, int) or not 1 <= context <= 2_147_483_647:
                continue
            is_embedding = architecture.startswith(EMBEDDING_ARCHITECTURES) or re.search(r"(?:^|[-_])(?:embedding|embed)(?:[-_]|$)", name, re.IGNORECASE)
            if is_embedding:
                pooling = {1: "mean", 2: "cls", 3: "last"}.get(metadata.get(architecture + ".pooling_type"), "cls" if architecture == "bert" else "last")
                found.append({"id": f"embedding/{safe_name}~{digest}", "path": path, "role": "embedding",
                              "context": context, "contextPolicy": "model-maximum", "pooling": pooling})
                continue
            if (NON_TEXT.search(path.name) or COMPANION_MODEL.match(path.name) or NON_TEXT.search(architecture)
                    or architecture.startswith(NON_TEXT_ARCHITECTURES)):
                continue
            reasoning = reasoning_profile(metadata)
            found.append({"id": f"coding/{safe_name}~{digest}", "path": path, "role": "general", "context": context,
                          "contextPolicy": "max-fit", "reasoning": reasoning})
            if engram := matching_engram(path, root, metadata, shards):
                found[-1]["engram"] = engram
            family = mtp_family(name)
            mtp_families.setdefault(scope, set()).add(family)
            model_aliases = [found[-1]]
            if kind == "embedded":
                found[-1]["mtp_embedded"] = True
            projector = matching_projector(path, root)
            if projector:
                # A matching projector makes this exact text/tool model vision
                # capable. Keep media requests on the same agent GPU/instance
                # instead of switching its weights to a second model role.
                found[-1]["projector"] = projector
            if projector:
                found.append({"id": f"vision/{safe_name}~{digest}", "path": path, "role": "vision",
                              "context": context, "contextPolicy": "max-fit", "reasoning": reasoning, "projector": projector})
                model_aliases.append(found[-1])
                if kind == "embedded":
                    found[-1]["mtp_embedded"] = True
            if kind != "embedded":
                mtp_models.append((scope, family, metadata, model_aliases))
        except (OSError, ValueError, struct.error):
            continue
    for model in mtp_models:
        try:
            choices = matching_mtp(model, mtp_drafts, mtp_families)
            if choices:
                for alias in model[3]:
                    shards = choices[0]
                    alias["mtp"] = shards[0]
                    if len(shards) > 1:
                        alias["mtp_shards"] = shards
                    if len(choices) > 1:
                        # Kept so a load can fall through to the next companion
                        # before giving up on speculation entirely.
                        alias["mtp_alternatives"] = choices[1:]
        except OSError:
            # A cache file may disappear between discovery and pairing.
            continue
    for model in mtp_models:
        if any(alias.get("mtp") or alias.get("mtp_embedded") for alias in model[3]):
            continue
        try:
            choice = matching_dflash(model, dflash_drafts)
        except OSError:
            continue
        if choice:
            shards, spec_type, experts = choice
            for alias in model[3]:
                alias["mtp"] = shards[0]
                if len(shards) > 1:
                    alias["mtp_shards"] = shards
                alias["mtpSpecType"] = spec_type
                alias["mtpDraftExperts"] = experts
    return found


def discover(root):
    """Compatibility view for callers needing only Coding text models."""
    return [(model["id"], model["path"]) for model in discover_models(root) if model["role"] == "general"]


def is_network_model_path(path):
    value = str(path).replace("\\", "/")
    return value.lower().startswith("//?/unc/") or (value.startswith("//") and not value.startswith("//?/"))


def model_load_deadline(model):
    # NAS transfers can legitimately exceed a local allocation trial by many
    # minutes. Native failures and the owning supervisor's explicit stop remain
    # authoritative; storage speed is not a model error.
    return float("inf") if is_network_model_path(model["path"]) else time.monotonic() + 280


# A local load fails only when the native process tree stops making progress for this long. Reading
# hundreds of GB from a slow HDD keeps the load alive however long it takes.
MODEL_LOAD_STALL_SECONDS = 600
# Progress means weights are still being read: page faults of the memory-mapped GGUF or explicit reads.
MODEL_LOAD_PROGRESS_PAGE_FAULTS = 4096
MODEL_LOAD_PROGRESS_READ_BYTES = 16 * 1024 * 1024


class ModelLoadWatch:
    """Decides when a native model load has to be given up.

    Network models keep their unlimited wait. Local models no longer have a fixed wall-clock deadline when the
    supervisor can observe its native process tree (Windows job accounting): the load continues while weights are
    being read, and only fails after MODEL_LOAD_STALL_SECONDS without progress. Without accounting the former
    local allocation ceiling applies.
    """

    def __init__(self, model, progress=None, stall_seconds=None, clock=None):
        self._clock = clock or (lambda: time.monotonic())
        self._deadline = model_load_deadline(model)
        self._progress = progress if self._deadline != float("inf") else None
        self._stall = MODEL_LOAD_STALL_SECONDS if stall_seconds is None else stall_seconds
        self._last = self._sample()
        self._mark = self._clock()

    def _sample(self):
        if self._progress is None:
            return None
        try:
            return self._progress()
        except OSError:
            return None

    def exceeded(self):
        now = self._clock()
        if self._progress is None or self._last is None:
            self._last = self._last or self._sample()
            if self._last is None:
                return now >= self._deadline
            self._mark = now
            return False
        current = self._sample()
        if current is not None and (current[0] - self._last[0] >= MODEL_LOAD_PROGRESS_PAGE_FAULTS
                                    or current[1] - self._last[1] >= MODEL_LOAD_PROGRESS_READ_BYTES):
            self._last, self._mark = current, now
        return now - self._mark >= self._stall


def job_load_progress(job):
    """(page faults, read bytes) of every process in the native job, or None without job accounting."""
    if not job or os.name != "nt":
        return None
    from ctypes import wintypes
    kernel, handle = job

    class BasicAccounting(ctypes.Structure):
        _fields_ = [("user", ctypes.c_longlong), ("kernel", ctypes.c_longlong),
                    ("period_user", ctypes.c_longlong), ("period_kernel", ctypes.c_longlong),
                    ("page_faults", wintypes.DWORD), ("processes", wintypes.DWORD),
                    ("active", wintypes.DWORD), ("terminated", wintypes.DWORD)]

    class IoCounters(ctypes.Structure):
        _fields_ = [(name, ctypes.c_ulonglong) for name in ("read_ops", "write_ops", "other_ops", "read_bytes", "write_bytes", "other_bytes")]

    class BasicAndIo(ctypes.Structure):
        _fields_ = [("basic", BasicAccounting), ("io", IoCounters)]

    info = BasicAndIo()
    query = kernel.QueryInformationJobObject
    query.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p]
    query.restype = wintypes.BOOL
    # 8 = JobObjectBasicAndIoAccountingInformation
    if not query(handle, 8, ctypes.byref(info), ctypes.sizeof(info), None):
        raise OSError(ctypes.get_last_error(), "Job accounting is unavailable")
    return int(info.basic.page_faults), int(info.io.read_bytes)


DEEPSEEK_HISTORY_BY_FLAG = "{%- if keep_reasoning and thinking -%}"
DEEPSEEK_HISTORY_BY_CONTENT = ("{%- if keep_reasoning and message['reasoning_content'] is defined "
                               "and message['reasoning_content'] -%}")


def native_history_template(template):
    """Preserve generated DeepSeek history across turns and thinking switches.

    Other models use their original GGUF template and reasoning defaults.
    """
    deepseek_history = "{%- set keep_reasoning = tp.has or (loop.index0 > last_user_idx.value) -%}"
    if "dsml_token" in template and deepseek_history in template:
        # The stock DeepSeek-V4 template drops old reasoning without tools.
        # JSON history can therefore be identical while its rendered prompt
        # changes. In-memory rollback checkpoints mask this until /slots/restore
        # (which restores final KV+tokens, not those checkpoints). Keep the
        # provider's saved reasoning so the next user turn appends to the exact
        # generated prefix, including in General chat after a process restart.
        adapted = template.replace(deepseek_history, "{%- set keep_reasoning = true -%}")
        # Historical assistant turns must replay exactly what was generated. The
        # stock template renders them by the CURRENT thinking flag, so switching
        # reasoning between runs of one session ("none" -> "on") rewrites every
        # earlier turn and discards the whole native KV prefix (observed: 0 of
        # 158k cached tokens after Stop + new prompt). Render by the stored
        # reasoning of each turn instead; only the generation prompt follows the
        # current flag.
        return adapted.replace(DEEPSEEK_HISTORY_BY_FLAG, DEEPSEEK_HISTORY_BY_CONTENT)
    return None


def multi_gpu_split_mode():
    """llama split mode for models that need both GPUs; MISSUM_NATIVE_MULTI_GPU_SPLIT overrides."""
    value = os.environ.get("MISSUM_NATIVE_MULTI_GPU_SPLIT", "layer").strip().lower()
    return value if value in ("layer", "row", "tensor") else "layer"


def vision_batch_policy(model, policy):
    """Keep every non-causal image decode inside the physical microbatch.

    llama/mtmd passes up to n_batch image tokens to llama_decode, which aborts
    for non-causal attention when n_ubatch is smaller. A projector can use this
    path even on a coding/general alias. Lower the logical batch instead of
    increasing the measured GPU allocation; text-only and embedding models
    retain their existing policies. Defaults are those of the native runtime.
    """
    if not model.get("projector") or model["role"] == "embedding":
        return policy
    safe = dict(policy)
    size = min(policy.get("batchSize", 2048), policy.get("ubatchSize", 512))
    safe.update(batchSize=size, ubatchSize=size)
    return safe


def limit_context_policy(model, policy):
    # Each model advertises its own GGUF maximum. Keep a resolved smaller
    # policy (including a resident legacy load) unchanged; new loads may use
    # the full model window and llama's actual fitted n_ctx is authoritative.
    ceiling = model["context"]
    maximum = min(ceiling, policy.get("contextMaximum") or ceiling)
    context = min(policy.get("context") or maximum, maximum)
    return dict(policy, context=context, contextMaximum=maximum)


def model_runtime_policy(model, placement=None, *, split_mode="layer", fit_target="2048", gpu_layers="auto"):
    """Resolve once before a load; active KV must not follow later environment changes."""
    embedding = model["role"] == "embedding"
    policy = dict(split="none" if placement else "layer" if embedding else split_mode,
                  fit="off" if placement else "on", fitTargetMiB=int(fit_target),
                  gpuLayers="999" if placement else str(gpu_layers),
                  context=model["context"] if placement or embedding else None,
                  contextMaximum=model["context"], contextPolicy="model-maximum" if embedding or placement else "max-fit",
                  cacheK="f16" if embedding else "q8_0", cacheV="f16" if embedding else "q8_0",
                  flashAttention="off" if embedding else "on")
    if policy["split"] == "tensor":
        # llama's automatic fitting is unsupported with tensor parallelism.
        # Never substitute an invented smaller context to make it start.
        value = os.environ.get("MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT", "").strip()
        if not re.fullmatch(r"[0-9]{1,10}", value) or not 4096 <= int(value) <= 2_147_483_647:
            raise ValueError("MISSUM_NATIVE_MULTI_GPU_SPLIT=tensor requires an explicit "
                             "MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT between 4096 and 2147483647 tokens. "
                             "Choose a measured VRAM-safe limit, or use split mode layer for automatic fitting.")
        policy.update(fit="off", gpuLayers="999", context=min(model["context"], int(value)),
                      contextPolicy="explicit-limit")
    return vision_batch_policy(model, limit_context_policy(model, policy))


def mtp_draft_tokens():
    """Speculated tokens per turn; the environment may raise the safe default."""
    value = os.environ.get(MTP_TOKENS_ENVIRONMENT, "").strip()
    if re.fullmatch(r"[1-9][0-9]?", value) and 1 <= int(value) <= 64:
        return int(value)
    return MTP_DRAFT_TOKENS


def mtp_switch_disabled():
    return os.environ.get(MTP_SWITCH_ENVIRONMENT, "").strip().lower() in ("1", "true", "yes", "on")


def native_server_help(binary):
    result = subprocess.run([str(binary), "--help"], capture_output=True, text=True, timeout=30,
                            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    return (result.stdout or "") + (result.stderr or "")


def native_mtp_support(binary):
    """Ask the installed router once per process whether it can speculate.

    A build number is not a usable gate here: the deployed bundle reports a mix
    version that matches no documented release, while its help text states
    exactly which switches exist. The result is cached for the whole supervisor
    lifetime. An unreadable probe never removes a working feature; the load path
    still falls back when a draft cannot be loaded.
    """
    if not binary:
        return True, "no native binary configured"
    path = Path(binary)
    cached = _MTP_CAPABILITY.get(str(path))
    if cached is not None:
        return cached
    try:
        help_text = native_server_help(path)
    except (OSError, subprocess.SubprocessError) as error:
        outcome = (True, f"probe unavailable ({type(error).__name__}); speculation left enabled")
        _MTP_CAPABILITY[str(path)] = outcome
        return outcome
    missing = [flag for flag in MTP_REQUIRED_FLAGS if flag not in help_text]
    outcome = (not missing, "missing " + ", ".join(missing) if missing else "speculation switches present")
    _MTP_CAPABILITY[str(path)] = outcome
    return outcome


def mtp_linked_paths(model):
    """Companion files the catalog linked to this entry, draft rules applied."""
    if model.get("role") == "embedding" or mtp_switch_disabled() or not model.get("mtp"):
        return []
    return [Path(item) for item in model.get("mtp_shards") or (model["mtp"],)]


def mtp_load_options(model, shards=None, binary=None):
    # Speculation is always on wherever the catalog found a head or draft (embedded MTP head, external MTP head,
    # DSpark/DFlash draft); only the operator switch MISSUM_MTP_DISABLED turns it off.
    if model.get("role") == "embedding" or mtp_switch_disabled():
        return {}
    if model.get("mtp_embedded"):
        return {"mtpMode": "embedded"}
    parts = [Path(item) for item in (shards or mtp_linked_paths(model))]
    # Discovery only links readable companions, but a long living supervisor can
    # see one disappear or stay incomplete while a download resumes. Such a draft
    # must never become a preset path the router cannot open; dropping it keeps
    # the plain load and leaves the cache fingerprint untouched.
    if not parts or any(not item.is_file() for item in parts):
        return {}
    supported, _ = native_mtp_support(binary)
    if not supported:
        return {}
    options = {"mtpMode": "external", "mtpPath": parts[0].as_posix(), "mtpShards": [item.as_posix() for item in parts]}
    if spec_type := model.get("mtpSpecType"):
        # Only builds that name this speculation type can load a DFlash/DSpark draft.
        try:
            help_text = native_server_help(binary) if binary else None
        except (OSError, subprocess.SubprocessError):
            help_text = None
        if help_text is not None and spec_type not in help_text:
            return {}
        options["specType"] = spec_type
        if model.get("mtpDraftExperts") and (help_text is None or "--spec-draft-cpu-moe" in help_text):
            # A mixture-of-experts draft (DSpark: 8 GB) keeps its experts in system RAM when the target itself is
            # fitted over GPUs and RAM, so the fitter's VRAM plan for the target stays intact.
            options["draftCpuMoe"] = True
    return options


def render_presets(root, target, placements=None, managed_gpu=False, fit_target="2048", gpu_layers="auto",
                   resolved_policies=None, agent_instances=False, binary=None):
    """(models, preset text) of the current catalog; the preset file itself is not touched."""
    models = discover_models(root)
    if agent_instances:
        models += [dict(model, id=model["id"] + "@subagent", baseModel=model["id"], instance="subagent")
                   for model in list(models) if model["role"] != "embedding"]
    session_directory = Path(target).resolve().parent / "session-cache"
    projector_directory = Path(target).resolve().parent / "projectors"
    session_directory.mkdir(parents=True, exist_ok=True)
    # Session persistence addresses slot 0. Omitting this internal limit lets
    # llama default to four slots and send chat turns to an unsaved LRU slot.
    # This is a single execution slot, not a user-facing parallel-agent option.
    lines = ["version = 1", "", "[*]", "load-on-startup = false", "stop-timeout = 10", "sleep-idle-seconds = -1", "parallel = 1",
             f"slot-save-path = {session_directory.as_posix()}/",
             "fit = on", f"fit-target = {fit_target}", "fit-ctx = 4096", f"n-gpu-layers = {gpu_layers}", ""]
    for model in models:
        model_id, path = model["id"], model["path"]
        if any(char in str(path) for char in "\r\n"):
            continue
        tags = f"missum-context-train:{model['context']},missum-context-policy:{model['contextPolicy']}"
        if is_network_model_path(path):
            tags += ",missum-model-storage:network"
        if model.get("projector"):
            tags += ",missum-vision:projector"
        if managed_gpu:
            tags += ",missum-gpu-policy:single-preferred-v1"
        if model.get("instance"):
            tags += f",missum-agent-instance:{model['instance']},missum-base-model:{model['baseModel']}"
        if model["role"] != "embedding":
            profile = model["reasoning"]
            tags += f",missum-reasoning-mode:{profile['mode']},missum-reasoning-levels:{'|'.join(profile['levels'])}"
            default = profile["effort"] or ("on" if "on" in profile["levels"] else "none" if profile["levels"] == ["none"] else "auto")
            tags += f",missum-reasoning-default:{default}"
            if profile.get("disabled"):
                tags += f",missum-reasoning-off:{profile['disabled']}"
        lines += [f"[{model_id}]", f"model = {path.as_posix()}", f"tags = {tags}"]
        if model["role"] != "embedding":
            metadata = model_metadata(path, allow_metadata_only=True) or {}
            history_template = native_history_template(metadata.get("tokenizer.chat_template", ""))
            if history_template:
                template_dir = Path(target).parent / "templates"
                template_dir.mkdir(parents=True, exist_ok=True)
                template_path = template_dir / (hashlib.sha256(history_template.encode()).hexdigest()[:24] + ".jinja")
                if not template_path.exists():
                    template_path.write_text(history_template, encoding="utf-8")
                lines += [f"chat-template-file = {template_path.as_posix()}"]
        placement = (placements or {}).get(model_id)
        policy = (resolved_policies or {}).get(model_id)
        if policy is None:
            # Managed catalogs use a neutral unloaded preset. The environment
            # override is validated/applied only at the next actual load.
            policy = model_runtime_policy(model, placement, split_mode="layer" if managed_gpu else multi_gpu_split_mode(),
                                          fit_target=fit_target, gpu_layers=gpu_layers)
            if not managed_gpu:
                policy.update(mtp_load_options(model, binary=binary))
        policy = vision_batch_policy(model, limit_context_policy(model, policy))
        if placement:
            lines += [f"device = {placement}", "main-gpu = 0"]
            if model.get("projector"):
                lines += [f"mmproj-device = {placement}"]
        elif policy.get("profileId"):
            # Match the measured two-device allocation exactly; do not let
            # free-memory-dependent defaults change the validated split ratio.
            lines += [f"device = {policy['devices']}", f"tensor-split = {policy['tensorSplit']}"]
        lines += [f"split-mode = {policy['split']}", f"fit = {policy['fit']}", f"n-gpu-layers = {policy['gpuLayers']}"]
        if policy.get("moeCacheMiB"):
            lines += [f"moe-cache-mib = {policy['moeCacheMiB']}"]
        if policy["context"] is not None:
            lines += [f"ctx-size = {policy['context']}"]
        if policy.get("fitContext"):
            lines += [f"fit-ctx = {policy['fitContext']}"]
        if policy.get("mmprojDevice") and model.get("projector") and not placement:
            lines += [f"mmproj-device = {policy['mmprojDevice']}"]
        for setting, argument in (("batchSize", "batch-size"), ("ubatchSize", "ubatch-size")):
            if setting in policy:
                lines += [f"{argument} = {policy[setting]}"]
        if model["role"] == "embedding":
            lines += ["embedding = true", f"pooling = {model['pooling']}", f"batch-size = {model['context']}",
                      f"ubatch-size = {model['context']}", "cache-type-k = f16", "cache-type-v = f16", "flash-attn = off"]
        else:
            lines += ["cache-type-k = q8_0", "cache-type-v = q8_0", "flash-attn = on", "predict = -1",
                      "reasoning-budget = -1", "reasoning = on" if model["reasoning"]["enabled"] else "reasoning = auto"]
            if model["reasoning"]["effort"]:
                lines += [f"reasoning-effort = {model['reasoning']['effort']}"]
            if model.get("projector"):
                lines += [f"mmproj = {usable_projector(model['projector'], projector_directory).as_posix()}"]
            if model.get("engram"):
                # Skip the extra decode at startup for disk-backed Engram tables.
                lines += [f"shard = {model['engram'].as_posix()}", "warmup = false"]
            if policy.get("mtpMode"):
                speculator = policy.get("specType", "draft-mtp")
                speculators = speculator + ",ngram-simple" if policy.get("promptLookup") else speculator
                lines += [f"spec-type = {speculators}", f"spec-draft-n-max = {mtp_draft_tokens()}"]
                if policy.get("promptLookup"):
                    # ngram-simple requires the draft to cover at least the
                    # lookup length, otherwise it rejects every proposal.
                    lines += [f"spec-ngram-simple-size-n = {MOE_PROMPT_LOOKUP_TOKENS}",
                              f"spec-ngram-simple-size-m = {MOE_PROMPT_LOOKUP_TOKENS}"]
                if policy["mtpMode"] == "external":
                    lines += [f"spec-draft-model = {policy['mtpPath']}"]
                    if placement:
                        lines += [f"spec-draft-device = {placement}", "spec-draft-ngl = 999"]
                    elif policy.get("draftCpuMoe") and policy.get("fit") == "on":
                        lines += ["spec-draft-cpu-moe = true"]
        lines.append("")
    return models, "\n".join(lines)


def presets_current(target, text):
    target = Path(target)
    return target.exists() and target.read_text(encoding="utf-8") == text


def write_presets(root, target, *args, **options):
    models, text = render_presets(root, target, *args, **options)
    target = Path(target)
    if not presets_current(target, text):
        temporary = target.with_suffix(".new")
        temporary.write_text(text, encoding="utf-8")
        temporary.replace(target)
        print(f"Native catalog: {len(models)} local text, vision and embedding preset(s) in {root}", flush=True)
    return models


def preset_signature(preset):
    try:
        status = Path(preset).stat()
        return status.st_mtime_ns, status.st_size
    except OSError:
        return None


def refresh_catalog(manager, preset):
    """Rewrite the presets and reload the router only when they changed.

    The router re-reads every preset's GGUF on a reload (about 3 s for 45 models on
    a USB hard disk), so clients no longer force one on every model-list request;
    a new download or a removed model reaches the router here within one cycle.
    """
    before = preset_signature(preset)
    manager.refresh()
    if preset_signature(preset) == before:
        return False
    try:
        # A reload starts an instance over that is still loading.
        with manager.locks.exclusive():
            manager.router("v1/models?reload=1", timeout=60)
    except (OSError, ValueError) as error:
        print(f"Native catalog reload failed: {error}", file=sys.stderr, flush=True)
    return True


def create_windows_job(process):
    """Ensure only this supervisor's native server tree ends with the supervisor."""
    if os.name != "nt":
        return None
    from ctypes import wintypes

    class BasicLimits(ctypes.Structure):
        _fields_ = [("process_time", ctypes.c_longlong), ("job_time", ctypes.c_longlong),
                    ("flags", wintypes.DWORD), ("min_working_set", ctypes.c_size_t),
                    ("max_working_set", ctypes.c_size_t), ("active_limit", wintypes.DWORD),
                    ("affinity", ctypes.c_size_t), ("priority", wintypes.DWORD), ("scheduling", wintypes.DWORD)]

    class IoCounters(ctypes.Structure):
        _fields_ = [(name, ctypes.c_ulonglong) for name in ("read_ops", "write_ops", "other_ops", "read_bytes", "write_bytes", "other_bytes")]

    class ExtendedLimits(ctypes.Structure):
        _fields_ = [("basic", BasicLimits), ("io", IoCounters), ("process_memory", ctypes.c_size_t),
                    ("job_memory", ctypes.c_size_t), ("peak_process_memory", ctypes.c_size_t), ("peak_job_memory", ctypes.c_size_t)]

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateJobObjectW.argtypes = [ctypes.c_void_p, wintypes.LPCWSTR]
    kernel.CreateJobObjectW.restype = wintypes.HANDLE
    kernel.SetInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    kernel.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    job = kernel.CreateJobObjectW(None, None)
    limits = ExtendedLimits()
    limits.basic.flags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    if not job or not kernel.SetInformationJobObject(job, 9, ctypes.byref(limits), ctypes.sizeof(limits)) or not kernel.AssignProcessToJobObject(job, process._handle):
        error = ctypes.get_last_error()
        if job:
            kernel.CloseHandle(job)
        process.kill()
        raise OSError(error, "Could not isolate the managed native llama process tree")
    return kernel, job


def gpu_inventory():
    """Match CUDA's PCI_BUS_ID ordering to physical nvidia-smi indices.

    GPUs of a linked WDDM adapter (NVLink/SLI bridge) all report the same free memory through
    NVML, that of one of them. Their free memory then comes from Windows' per-node counters
    instead (see apply_linked_adapter_memory).
    """
    try:
        result = subprocess.run(["nvidia-smi", "--query-gpu=index,pci.bus_id,memory.free,memory.total",
                                 "--format=csv,noheader,nounits"],
                                capture_output=True, text=True, timeout=10,
                                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0, check=True)
        rows = sorted(csv.reader(result.stdout.splitlines()), key=lambda row: row[1].strip())
        devices = [{"index": int(row[0]), "device": f"CUDA{position}", "free": int(row[2]) * 1024 * 1024,
                    **({"total": int(row[3]) * 1024 * 1024} if len(row) > 3 and row[3].strip() else {})}
                   for position, row in enumerate(rows)]
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return []
    usage = linked_adapter_usage()
    identify_linked_nodes({f"CUDA{position}": row[1].strip() for position, row in enumerate(rows)}, usage, devices)
    return apply_linked_adapter_memory(devices, usage)


def linked_adapter_usage():
    """Dedicated bytes per physical node of linked WDDM adapters: {counter instance: bytes}.

    Only adapters with more than one physical node are returned. Empty outside Windows or
    when the performance counters are unavailable.
    """
    if os.name != "nt":
        return {}
    try:
        from ctypes import wintypes
        pdh = ctypes.WinDLL("pdh.dll")
        for name in ("PdhOpenQueryW", "PdhAddEnglishCounterW", "PdhCollectQueryData",
                     "PdhGetFormattedCounterArrayW", "PdhCloseQuery"):
            getattr(pdh, name).restype = wintypes.DWORD
        pdh.PdhOpenQueryW.argtypes = [wintypes.LPCWSTR, ctypes.c_size_t, ctypes.POINTER(ctypes.c_void_p)]
        pdh.PdhAddEnglishCounterW.argtypes = [ctypes.c_void_p, wintypes.LPCWSTR, ctypes.c_size_t, ctypes.POINTER(ctypes.c_void_p)]
        pdh.PdhCollectQueryData.argtypes = [ctypes.c_void_p]
        pdh.PdhGetFormattedCounterArrayW.argtypes = [ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD),
                                                      ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
        pdh.PdhCloseQuery.argtypes = [ctypes.c_void_p]

        class Value(ctypes.Structure):
            _fields_ = [("status", wintypes.DWORD), ("value", ctypes.c_longlong)]

        class Item(ctypes.Structure):
            _fields_ = [("name", ctypes.c_wchar_p), ("value", Value)]

        query, counter = ctypes.c_void_p(), ctypes.c_void_p()
        if pdh.PdhOpenQueryW(None, 0, ctypes.byref(query)):
            return {}
        try:
            if (pdh.PdhAddEnglishCounterW(query, "\\GPU Adapter Memory(*)\\Dedicated Usage", 0, ctypes.byref(counter))
                    or pdh.PdhCollectQueryData(query)):
                return {}
            size, count, large = wintypes.DWORD(0), wintypes.DWORD(0), 0x00000400  # PDH_FMT_LARGE
            if pdh.PdhGetFormattedCounterArrayW(counter, large, ctypes.byref(size), ctypes.byref(count), None) != 0x800007D2:
                return {}  # PDH_MORE_DATA announces the required buffer size
            buffer = ctypes.create_string_buffer(size.value)
            if pdh.PdhGetFormattedCounterArrayW(counter, large, ctypes.byref(size), ctypes.byref(count), buffer):
                return {}
            items = ctypes.cast(buffer, ctypes.POINTER(Item))
            usage = {items[index].name: int(items[index].value.value) for index in range(count.value)
                     if items[index].value.status in (0, 1) and items[index].name}
        finally:
            pdh.PdhCloseQuery(query)
    except (OSError, AttributeError, ValueError):
        return {}
    groups = {}
    for name in usage:
        if match := LINKED_NODE.match(name):
            groups.setdefault(match[1].lower(), []).append(name)
    return {name: usage[name] for group in groups.values() if len(group) > 1 for name in group}


def linked_node_buses(nodes):
    """PCI (bus, device) of each physical node of a linked WDDM adapter, as Windows knows it: {instance: (bus, device)}."""
    if os.name != "nt" or not nodes:
        return {}
    try:
        import winreg
        from ctypes import wintypes
        gdi = ctypes.WinDLL("gdi32.dll")

        class OpenAdapter(ctypes.Structure):
            _fields_ = [("low", wintypes.DWORD), ("high", wintypes.LONG), ("handle", wintypes.UINT)]

        class Query(ctypes.Structure):
            _fields_ = [("handle", wintypes.UINT), ("type", ctypes.c_int), ("data", ctypes.c_void_p), ("size", wintypes.UINT)]

        class PnpKey(ctypes.Structure):
            _fields_ = [("index", wintypes.UINT), ("kind", ctypes.c_int), ("text", ctypes.c_void_p), ("length", ctypes.c_void_p)]

        for name in ("D3DKMTOpenAdapterFromLuid", "D3DKMTQueryAdapterInfo", "D3DKMTCloseAdapter"):
            getattr(gdi, name).argtypes, getattr(gdi, name).restype = [ctypes.c_void_p], ctypes.c_long
        buses = {}
        for name in nodes:
            high, low = LINKED_NODE.match(name)[1].split("_")[1:]
            adapter = OpenAdapter(int(low, 16), ctypes.c_long(int(high, 16)).value)
            if gdi.D3DKMTOpenAdapterFromLuid(ctypes.byref(adapter)):
                return {}
            try:
                text, length = ctypes.create_unicode_buffer(1024), wintypes.UINT(1024)
                # KMTQAITYPE_PHYSICALADAPTERPNPKEY, D3DKMT_PNP_KEY_HARDWARE: "...\\Enum\\PCI\\<id>\\<instance>\\Device Parameters"
                key = PnpKey(int(LINKED_NODE.match(name)[2]), 1, ctypes.addressof(text), ctypes.addressof(length))
                query = Query(adapter.handle, 41, ctypes.addressof(key), ctypes.sizeof(key))
                if gdi.D3DKMTQueryAdapterInfo(ctypes.byref(query)):
                    return {}
            finally:
                handle = wintypes.UINT(adapter.handle)
                gdi.D3DKMTCloseAdapter(ctypes.byref(handle))
            path = re.sub(r"(?i)^\\registry\\machine\\|\\device parameters$", "", text.value)
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, path) as device:
                location = re.search(r"\((\d+),(\d+),\d+\)\s*$", winreg.QueryValueEx(device, "LocationInformation")[0])
            if not location:
                return {}
            buses[name] = (int(location[1]), int(location[2]))
        return buses
    except (OSError, AttributeError, ValueError, TypeError):
        return {}


def identify_linked_nodes(buses, usage, devices):
    """Map every GPU ("CUDA0" -> "00000000:4D:00.0") to its node before anything was loaded.

    Without this the first main model after a start saw GPU0 charged with the desktop of the other GPU, was spread
    over both GPUs for a few missing MiB, and no single-GPU load ever came to teach the mapping.
    """
    nodes = _linked_group(usage, devices)
    if not nodes or all(_LINKED_NODES.get(gpu["device"]) in nodes for gpu in devices):
        return
    located = {bus: name for name, bus in linked_node_buses(nodes).items()}
    try:
        mapped = {device: located.get(tuple(int(part, 16) for part in bus.split(".")[0].split(":")[-2:]))
                  for device, bus in buses.items()}
    except ValueError:
        return
    if len(set(mapped.values())) == len(nodes) and all(mapped.values()):
        _LINKED_NODES.update(mapped)


def _linked_group(usage, devices):
    """The nodes of the one linked adapter that holds exactly these GPUs, or None."""
    groups = {}
    for name in usage:
        if match := LINKED_NODE.match(name):
            groups.setdefault(match[1].lower(), []).append(name)
    matching = [sorted(group) for group in groups.values() if len(group) == len(devices) > 1]
    return matching[0] if len(matching) == 1 else None


def apply_linked_adapter_memory(devices, usage):
    """Replace NVML's free memory by the usage of each GPU's own node.

    NVML reports one node for all GPUs of the adapter. With the subagent's copy on GPU1 it called an empty GPU0 full, and
    a main model that returned after an image was spread over both GPUs. A GPU whose node is not known yet is charged
    with the fullest one, so admission stays conservative until then.
    """
    nodes = _linked_group(usage, devices)
    if not nodes:
        return devices
    fullest = max(usage[name] for name in nodes)
    for gpu in devices:
        if "total" in gpu:
            node = _LINKED_NODES.get(gpu["device"])
            gpu["free"] = (max(0, gpu["total"] - usage[node]) if node in nodes
                           else min(gpu["free"], max(0, gpu["total"] - fullest)))
    return devices


def learn_linked_node(device, before, after, devices):
    """Remember the node a single-GPU load filled; with two GPUs the other node is the other GPU.

    A known node stays: an image drawn meanwhile can fill the other GPU more than the load its own.
    """
    nodes = _linked_group(after, devices)
    if not nodes or not device:
        return None
    growth = {name: after[name] - before.get(name, after[name]) for name in nodes}
    known = _LINKED_NODES.get(device)
    node = known if known in nodes else max(growth, key=growth.get)
    if growth[node] < LINKED_NODE_MINIMUM_GROWTH:
        return None
    for other in [name for name, mapped in _LINKED_NODES.items() if mapped == node]:
        del _LINKED_NODES[other]
    _LINKED_NODES[device] = node
    if len(nodes) == 2:
        partner = next((gpu["device"] for gpu in devices if gpu["device"] != device), None)
        if partner:
            _LINKED_NODES[partner] = next(name for name in nodes if name != node)
    return node


def available_host_memory():
    """Available physical RAM, without optional packages or a paging-file budget."""
    try:
        if os.name == "nt":
            class MemoryStatus(ctypes.Structure):
                _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong),
                            *[(name, ctypes.c_ulonglong) for name in (
                                "totalPhysical", "availablePhysical", "totalPageFile", "availablePageFile",
                                "totalVirtual", "availableVirtual", "availableExtendedVirtual")]]
            status = MemoryStatus()
            status.length = ctypes.sizeof(status)
            if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
                return None
            return status.availablePhysical
        # MemAvailable includes reclaimable filesystem pages, unlike MemFree.
        for line in Path("/proc/meminfo").read_text().splitlines():
            if line.startswith("MemAvailable:"):
                return int(line.split()[1]) * 1024
    except (AttributeError, OSError, ValueError, IndexError):
        pass
    return None


def model_shards(path):
    match = SHARD.match(path.name)
    return [path] if not match else [path.with_name(f"{match[1]}-{part:05d}-of-{int(match[3]):05d}.gguf")
                                    for part in range(1, int(match[3]) + 1)]


def model_file_bytes(model):
    paths = model_shards(model["path"])
    if model.get("projector"):
        paths.append(model["projector"])
    # A companion draft is resident next to the target model, so admitting a
    # device without counting it would plan up to several gigabytes too small.
    # Only counted when speculation really applies to this load.
    paths += [item for item in mtp_linked_paths(model) if item.is_file()]
    return sum(item.stat().st_size for item in paths)


def model_lazy_bytes(model):
    """File-backed tables llama.cpp keeps in host memory (Qwen's lazy PLE), never on a GPU."""
    return sum((model_metadata(path, allow_metadata_only=True, inspect_mtp=True) or {}).get("lazy_ple_bytes", 0)
               for path in model_shards(Path(model["path"])) if path.is_file())


def file_identity(paths):
    return [[str(item.resolve()), item.stat().st_size, item.stat().st_mtime_ns]
            for item in sorted(paths, key=lambda path: str(path.resolve()))]


def model_file_identity(model):
    paths = model_shards(model["path"])
    if model.get("projector"):
        paths.append(model["projector"])
    if model.get("engram"):
        paths.append(model["engram"])
    return file_identity(paths)


def runtime_file_identity(binary):
    return file_identity([Path(binary), *Path(binary).parent.glob("*.dll")]) if binary else []


def gpu_profile_inventory():
    """Hardware identity for measured profiles, separate from free-memory admission."""
    try:
        result = subprocess.run(["nvidia-smi", "--query-gpu=pci.bus_id,uuid,name,memory.total", "--format=csv,noheader,nounits"],
                                capture_output=True, text=True, timeout=10,
                                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0, check=True)
        rows = sorted(csv.reader(result.stdout.splitlines()), key=lambda row: row[0].strip().lower())
        return [dict(pciBusId=row[0].strip().lower(), uuid=row[1].strip(), name=row[2].strip(),
                     memoryTotalMiB=int(row[3])) for row in rows]
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return []


def read_model_load_profiles(state):
    path = Path(state) / "model-load-policy.json"
    try:
        if not path.exists():
            return [], None
        if path.stat().st_size > 256 * 1024:
            raise ValueError("profile file exceeds 256 KiB")
        data = json.loads(path.read_text(encoding="utf-8"))
        if not isinstance(data, dict) or type(data.get("version")) is not int or data["version"] != 1:
            raise ValueError("expected schema version 1")
        profiles = data.get("profiles")
        if not isinstance(profiles, list) or len(profiles) > 16:
            raise ValueError("expected at most 16 profiles")
        for profile in profiles:
            if (not isinstance(profile, dict) or not isinstance(profile.get("id"), str)
                    or not re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", profile["id"])):
                raise ValueError("each profile needs a short id")
            if (profile.get("architecture") != "deepseek4" or profile.get("split") not in ("layer", "tensor")
                    or profile.get("context") != "model-maximum" or profile.get("cacheK") != "q8_0"
                    or profile.get("cacheV") != "q8_0"):
                raise ValueError("only validated DeepSeek4 layer/tensor/full-context/q8_0 profiles are supported")
            if ((profile["split"] == "tensor" and profile.get("allReduce") != "none")
                    or (profile["split"] == "layer" and profile.get("allReduce") is not None)):
                raise ValueError("tensor profiles require allReduce=none; layer profiles leave AllReduce unset")
            for key in ("modelFiles", "runtimeFiles"):
                entries = profile.get(key)
                if not isinstance(entries, list) or not entries or len(entries) > 256:
                    raise ValueError(f"{key} must contain exact file identities")
                for entry in entries:
                    if (not isinstance(entry, list) or len(entry) != 3 or not isinstance(entry[0], str)
                            or not Path(entry[0]).is_absolute() or type(entry[1]) is not int or entry[1] < 0
                            or type(entry[2]) is not int or entry[2] <= 0):
                        raise ValueError(f"invalid {key} identity")
            gpus = profile.get("gpuIdentities")
            if not isinstance(gpus, list) or len(gpus) != 2:
                raise ValueError("exactly two GPU identities are required")
            for gpu in gpus:
                if (not isinstance(gpu, dict) or not isinstance(gpu.get("pciBusId"), str)
                        or not re.fullmatch(r"[0-9a-f]{4,8}:[0-9a-f]{2}:[0-9a-f]{2}\.[0-7]", gpu["pciBusId"])
                        or not isinstance(gpu.get("uuid"), str) or not gpu["uuid"].startswith("GPU-")
                        or not isinstance(gpu.get("name"), str) or not gpu["name"]
                        or type(gpu.get("memoryTotalMiB")) is not int or gpu["memoryTotalMiB"] <= 0):
                    raise ValueError("invalid GPU identity")
            if profile.get("gpuPciBusIds") != [gpu["pciBusId"] for gpu in gpus]:
                raise ValueError("GPU PCI list must match the ordered full identities")
            if profile.get("mmprojDevice", "CUDA0") not in ("CUDA0", "CUDA1"):
                raise ValueError("mmprojDevice must be CUDA0 or CUDA1")
            for key in ("batchSize", "ubatchSize"):
                if key in profile and (type(profile[key]) is not int or not 1 <= profile[key] <= 8192):
                    raise ValueError(f"{key} must be between 1 and 8192")
            if "ubatchSize" in profile and profile["ubatchSize"] > profile.get("batchSize", 2048):
                raise ValueError("ubatchSize exceeds batchSize")
        return profiles, None
    except (OSError, UnicodeError, ValueError) as error:
        return [], f"Local model-load-policy.json ignored: {error}"


def matching_model_load_profile(profiles, model, binary, gpus):
    metadata = model_metadata(model["path"], allow_metadata_only=True) or {}
    if metadata.get("general.architecture") != "deepseek4" or model["role"] == "embedding":
        return None
    try:
        model_identity, runtime_identity = model_file_identity(model), runtime_file_identity(binary)
        for profile in profiles:
            if (profile["modelFiles"] == model_identity and profile["runtimeFiles"] == runtime_identity
                    and profile["gpuIdentities"] == gpus):
                return profile
    except OSError:
        pass
    return None


def measured_model_policy(model, profile, fit_target):
    # Reuse measured GPU placement and its full model-specific context.
    policy = model_runtime_policy(model, fit_target=fit_target)
    policy.update(split=profile["split"], fit="off", gpuLayers="999", context=model["context"],
                  contextPolicy="model-maximum", profileId=profile["id"],
                  devices="CUDA0,CUDA1", tensorSplit="1,1")
    if profile["split"] == "tensor":
        policy["allReduce"] = "none"
    for key in ("mmprojDevice", "batchSize", "ubatchSize"):
        if key in profile:
            policy[key] = profile[key]
    return vision_batch_policy(model, limit_context_policy(model, policy))


def choose_single_gpu(model, devices, reserve_mib=2048):
    # This is only admission to a real full-context allocation trial, not a KV
    # memory estimate. Unknown architectures are validated by llama itself.
    # Tables that stay in host memory never need room on a GPU.
    minimum = model_file_bytes(model) - model_lazy_bytes(model) + int(reserve_mib) * 1024 ** 2
    candidates = [gpu for gpu in devices if gpu["index"] == 0 and gpu["free"] >= minimum]
    # The primary agent always owns physical GPU0 when a single device can
    # accommodate it. Secondary placement is explicit and never model-specific.
    candidates.sort(key=lambda gpu: (gpu["index"] == 0, gpu["free"]), reverse=True)
    return candidates[0]["device"] if candidates else None


def parse_fit_projection(output, device, model, policy):
    """Bytes one instance needs on `device`, from llama-fit-params' memory breakdown.

    The breakdown row reads "<device> (<name>) | total = free + (self = model + context +
    compute) + unaccounted" in MiB. Only "self" is used: free memory comes from Missum's own
    per-GPU reading, which also sees linked adapters correctly.
    """
    rows = []
    for name in device.split(","):
        match = re.search(r"-\s*" + re.escape(name) + r" \([^)]*\)\s*\|[^(|]*\((\d+) = (\d+) \+\s*(\d+) \+\s*(\d+)\)", output)
        if not match:
            return None
        rows.append([int(value) * 1024**2 for value in match.groups()])
    # Each device holds its own CUDA context; the projector stays on the first device. The MTP
    # draft context mirrors the main window (measured on Qwen4-35B-A3B: within 1.2 GiB of the real
    # allocation from 64k to 512k tokens) and sits with the output layer on the last device.
    extras = [NATIVE_PROCESS_OVERHEAD_BYTES] * len(rows)
    if model.get("projector") and model["role"] != "embedding":
        extras[0] += Path(model["projector"]).stat().st_size
    context = sum(row[2] for row in rows)
    if policy.get("mtpMode"):
        extras[-1] += context
    return dict(bytes=sum(row[0] for row in rows) + sum(extras), weights=sum(row[1] for row in rows),
                context=context, compute=sum(row[3] for row in rows), extra=sum(extras),
                rows=[row[0] + extra for row, extra in zip(rows, extras)])


def estimate_replica_bytes(model, context, weight_bytes=None, kv_bytes=None):
    """Admission estimate from GGUF dimensions; native allocation is final authority.

    Hybrid attention intervals and prediction-only layers are explicit GGUF
    metadata, so a full-context replica does not reserve dense KV for recurrent
    layers. This policy works for future models carrying the same dimensions.
    """
    metadata = dict(model_metadata(Path(model["path"]), allow_metadata_only=True) or {})
    architecture = metadata.get("general.architecture", "")
    layers = metadata.get(architecture + ".block_count")
    interval = metadata.get(architecture + ".full_attention_interval")
    recurrent_extra = 0
    if isinstance(layers, int) and isinstance(interval, int) and interval > 1:
        prediction = metadata.get(architecture + ".nextn_predict_layers", 0)
        prediction = prediction if type(prediction) is int and 0 <= prediction < layers else 0
        dense_layers = max(1, (layers - prediction + interval - 1) // interval)
        metadata[architecture + ".block_count"] = dense_layers
        # Only dense attention gets token-sized KV. Recurrent state buffers
        # still exist in the other layers; do not shrink them with the mask.
        recurrent_extra = recurrent_state_bytes(metadata, layers - dense_layers)
    # A KV measurement of the running build (kv_measurements.py) beats the header formulas.
    kv = kv_bytes if kv_bytes is not None else estimate_q8_session_bytes(metadata, context)
    # Admission must not treat an unknown KV layout as a zero-byte cache.
    # Additional runtime buffers and the separate per-device reserve cover
    # CUDA graphs and batching before a native allocation is attempted.
    weights = model_file_bytes(model) - model_lazy_bytes(model) if weight_bytes is None else weight_bytes
    return (int(weights * 1.05) + kv + int(recurrent_extra * 1.1) + 512 * 1024**2
            if kv is not None else None)


def moe_performance_options(model, policy, devices, binary, measured_kv=None):
    """Keep GPU-resident experts when they fit; cache host experts under VRAM pressure."""
    if not binary or not devices or policy.get("profileId") or policy["split"] not in ("none", "layer"):
        return {}
    if model["role"] == "embedding":
        return {}
    metadata = model_metadata(model["path"], allow_metadata_only=True) or {}
    architecture = metadata.get("general.architecture")
    if not metadata.get(f"{architecture}.expert_count", 0) > 1:
        return {}
    try:
        native_help = native_server_help(binary)
    except (OSError, subprocess.SubprocessError):
        return {}
    # Retain the mtmd requirement that a complete image batch fit in one ubatch.
    # Measured on Qwen3.8 IQ3_XXS (2 GPUs): ubatch 2048 prefills 9 % faster than 1024
    # at empty and 3 % at 32k context; 4096 is slower again.
    options = dict(batchSize=2048, ubatchSize=2048)
    if policy.get("mtpMode") and all(flag in native_help for flag in
            ("ngram-simple", "--spec-ngram-simple-size-n", "--spec-ngram-simple-size-m")):
        options["promptLookup"] = True
    if policy["fit"] != "on" or policy["gpuLayers"] != "auto" or "--moe-cache-mib" not in native_help:
        return options
    mib = 1024**2
    available = sum(max(0, gpu["free"] // mib - policy["fitTargetMiB"]) for gpu in devices)
    weights = model_file_bytes(model)
    if architecture == "qwen4exp":
        weights -= sum((model_metadata(path, allow_metadata_only=True, inspect_mtp=True) or {}).get("lazy_ple_bytes", 0)
                       for path in model_shards(model["path"]))
    context = policy["context"] or model["context"]
    required = estimate_replica_bytes(model, context, weight_bytes=weights,
                                      kv_bytes=measured_kv(model, context) if measured_kv else None)
    host_free = available_host_memory()
    if required is not None and required > available * mib and host_free is not None and host_free > weights + 4096 * mib:
        # llama.cpp's fitter accounts for this budget when placing host experts.
        # Leave the rest of VRAM for weights, KV, MTP and compute buffers.
        budget = min(16384, available // 4)
        if budget >= 512:
            options["moeCacheMiB"] = budget
    return options


def recurrent_state_bytes(metadata, layers):
    architecture = metadata.get("general.architecture", "")
    def number(suffix):
        value = metadata.get(architecture + "." + suffix)
        return value if type(value) is int and value > 0 else 0
    state, inner = number("ssm.state_size"), number("ssm.inner_size")
    if not state or not inner:
        return 0
    convolution = max(0, (number("ssm.conv_kernel") or 1) - 1) * (inner + 2 * (number("ssm.group_count") or 1) * state)
    return layers * (state * inner + convolution) * 4 * 2


# Measured KV bytes per token of DeepSeek-V4.1 on the Unsloth build (see estimate_q8_session_bytes).
DEEPSEEK41_SESSION_BYTES_PER_TOKEN = 2020


def estimate_q8_session_bytes(metadata, tokens):
    """Conservative q8_0 KV estimate for standard/GQA and DeepSeek-V4 caches.

    Count every layer as attention, including hybrid layers, so this remains an
    upper estimate without guessing an architecture's recurrent-layer mask.
    Unknown/variable dimensions use the cache manager's explicit fallback.
    """
    architecture = metadata.get("general.architecture", "")
    if not architecture:
        return None
    def number(suffix):
        value = metadata.get(architecture + "." + suffix)
        return value if isinstance(value, int) and value > 0 else None
    layers = number("block_count")
    if architecture == "deepseek4":
        key = number("attention.key_length")
        indexer_key = number("attention.indexer.key_length")
        if not all((layers, key, indexer_key)):
            return None
        # llama-kv-cache-dsv4.cpp stores K-only MLA rows, not a dense K+V
        # tensor for all query heads. Include raw K for every token/layer,
        # CSA and lightning-indexer at 1/4, and HCA at 1/128. Counting every
        # layer in both compressed groups deliberately overestimates their
        # disjoint layer masks. Round rows upward and reserve compressor state,
        # slot metadata and 25% margin; real per-session measurements supersede
        # this initial estimate after the first successful snapshot.
        key_row = ((key + 31) // 32) * 34
        indexer_row = ((indexer_key + 31) // 32) * 34
        quarter = (tokens + 3) // 4 + 1
        compressed = (tokens + 127) // 128 + 1
        rows = layers * (tokens * key_row + quarter * (key_row + indexer_row) + compressed * key_row)
        return int((rows + tokens * 64) * 1.25) + 128 * 1024**2
    if architecture == "deepseek41":
        # DeepSeek-V4.1 on the Unsloth build Missum runs keeps a compressed cache: a snapshot of 38,593 tokens of
        # DeepSeek-V4.1-Flash-1017 UD-IQ3_S (b13069-mix, 2026-12-08) held 77,959,476 bytes, 2,020 bytes per token.
        # llama-fit-params projects 2,368 bytes per token for this layout; the header's dense K+V formula
        # (head_count_kv 1, key/value 512) would reserve about 48 KB. A quarter of margin plus slot metadata; a
        # measurement of the running build (kv_measurements.py) supersedes it.
        if not layers:
            return None
        return int(tokens * DEEPSEEK41_SESSION_BYTES_PER_TOKEN * 1.25) + 128 * 1024**2
    heads = number("attention.head_count")
    embedding = number("embedding_length")
    kv_heads = number("attention.head_count_kv") or heads
    inferred = embedding // heads if embedding and heads and embedding % heads == 0 else None
    key = number("attention.key_length") or inferred
    value = number("attention.value_length") or key
    if not all((layers, kv_heads, key, value)):
        return None
    # GGML q8_0 stores 32 values and a 2-byte scale in each 34-byte block.
    per_token = layers * (((key * kv_heads + 31) // 32) * 34 + ((value * kv_heads + 31) // 32) * 34)
    recurrent = recurrent_state_bytes(metadata, layers)
    return int((tokens * (per_token + 24) + recurrent) * 1.1) + 16 * 1024**2


class CopyNotAdmittedError(ValueError):
    """GPU1 cannot take the copy at the moment; the reason may be gone the next time."""


class HeldLocks:
    """The locks of one piece of work, which may give one back early and take it again."""

    def __init__(self, locks):
        self._locks, self._thread, self.names = locks, threading.get_ident(), ()

    def take(self, names, check=None):
        """Adds the missing ones of `names`; `check` runs repeatedly while waiting and ends the wait by raising."""
        locks = self._locks
        if locks.COPY in self.names and locks.MAIN in names and locks.MAIN not in self.names:
            self.keep(())
        with locks._changed:
            owned = {name for name, holder in locks._holders.items() if holder[0] == self._thread}
            if locks.COPY in owned and locks.MAIN in names and locks.MAIN not in owned:
                raise RuntimeError("The main instance's lock must be taken before its copy's lock")
            missing = [name for name in names if name not in self.names]
            while any(name in locks._holders and name not in owned for name in missing):
                if check is not None:
                    check()
                locks._changed.wait(None if check is None else 0.25)
            for name in missing:
                locks._holders.setdefault(name, [self._thread, 0])[1] += 1
            self.names += tuple(missing)

    def keep(self, names):
        """Gives back every lock of this work except `names`."""
        locks = self._locks
        with locks._changed:
            for name in self.names:
                if name not in names:
                    locks._holders[name][1] -= 1
                    if not locks._holders[name][1]:
                        del locks._holders[name]
            self.names = tuple(name for name in self.names if name in names)
            locks._changed.notify_all()


class InstanceLocks:
    """One lock per native instance: the main instance on GPU0 and its copy on GPU1.

    Work on an instance's slot (prepare, save, prefill, ...) holds only the lock of that instance, so a long
    prefill on GPU1 never delays the main agent on GPU0 and the other way round. Whatever changes the instances
    themselves (load, unload, delete, reset, presets) holds both; while the weights of the copy are read, its own
    lock is enough, and so is the main lock for a main model that returns beside its working copy.

    No deadlock is possible: exclusive() takes both locks in one step and holds none while it waits, and a thread
    that already has the copy's lock may not ask for the main lock (the order is always main, then copy).
    Both kinds are reentrant.
    """
    MAIN, COPY = "main", "copy"

    def __init__(self):
        self._changed = threading.Condition()
        self._holders = {}  # lock name -> [thread, depth]

    @classmethod
    def name(cls, model_id):
        return cls.COPY if model_id.endswith(SUBAGENT_SUFFIX) else cls.MAIN

    def instance(self, model_id, check=None):
        return self._hold((self.name(model_id),), check)

    def exclusive(self, check=None):
        return self._hold((self.MAIN, self.COPY), check)

    @contextmanager
    def _hold(self, names, check):
        held = HeldLocks(self)
        held.take(names, check)
        try:
            yield held
        finally:
            held.keep(())


class GpuLoadManager:
    """Only changes presets while their model is unloaded; never on live refresh."""
    def __init__(self, root, preset, state, port, fit_target="2048", gpu_layers="auto", binary=None):
        self.model_root = Path(root).expanduser().resolve(strict=True)
        self.root, self.preset, self.state, self.port = resolve_model_catalog_root(root), preset, state, port
        self.fit_target, self.gpu_layers = fit_target, gpu_layers
        # (page faults, read bytes) of the native process tree; set once its job exists. Drives ModelLoadWatch.
        self.load_progress = None
        self.placements = {}
        self.policies = {}
        self.allocations = {}
        # GPUs a model without a fixed one really took: llama.cpp puts it on one GPU when it fits there after all.
        self.occupied = {}
        self.agent_failures = {}
        # One order draws at a time; its GPU takes no language model meanwhile.
        self.image_lock = threading.Lock()
        self.image_gpu = None
        # The latest background load of a GPU1 copy.
        self.preload = None
        self.image_runtime = RuntimeInstaller(lambda: find_server(self.binary))
        # Projections of llama-fit-params per load policy, and the free GPU memory measured
        # before the last main-model load (the placement plan's view while models are resident).
        self.projections = {}
        self.projection_lock = threading.Lock()
        self.baseline_devices = None
        self.router_allreduce = os.environ.get("GGML_CUDA_ALLREDUCE", "").strip().lower() or None
        self.router_cuda_graphs_disabled = "GGML_CUDA_DISABLE_GRAPHS" in os.environ
        self.locks = InstanceLocks()
        self.stopping = threading.Event()
        self.binary = Path(binary) if binary else None
        # KV bytes per token this build really stores, per architecture, from the session snapshots it writes.
        self.kv_measurements = KvMeasurements(state, self.binary, runtime_file_identity(self.binary))
        self.sessions = NativeSessionCache(Path(state) / "session-cache", self.router, self.session_fingerprint,
                                           estimate_bytes=self.session_size_estimate,
                                           prepare_completion=self.prepare_completion,
                                           measured=self._observe_kv,
                                           fingerprint_aliases=self.session_fingerprint_aliases,
                                           stopping=self.stopping.is_set)

    def session_model(self, model_id):
        # This lookup is read-only: fingerprint checks do not rewrite/reload
        # active presets on each inference round.
        base_id = model_id.removesuffix("@subagent")
        model = next((item for item in discover_models(self.root) if item["id"] == base_id), None)
        if model is None:
            raise ValueError("Model is not in the local catalog")
        return model

    def session_size_estimate(self, model_id, tokens):
        metadata = model_metadata(Path(self.session_model(model_id)["path"]), allow_metadata_only=True) or {}
        measured = self.kv_measurements.session_bytes(metadata.get("general.architecture"), tokens)
        return measured if measured is not None else estimate_q8_session_bytes(metadata, tokens)

    def _observe_kv(self, model_id, tokens, size):
        metadata = model_metadata(Path(self.session_model(model_id)["path"]), allow_metadata_only=True) or {}
        self.kv_measurements.observe(metadata.get("general.architecture"), tokens, size)

    def measured_kv_bytes(self, model, tokens):
        """KV bytes of `tokens` from this build's measurement for the model's architecture, or None."""
        metadata = model_metadata(Path(model["path"]), allow_metadata_only=True) or {}
        return self.kv_measurements.session_bytes(metadata.get("general.architecture"), tokens)

    def session_fingerprint_aliases(self, model_id):
        """Earlier fingerprints of the same loaded configuration whose snapshots stay restorable.

        A single-GPU model used to be keyed by its GPU index. A runtime update to another
        build of the same llama.cpp release (bNNNNN, only the Missum patch mix differs) keeps
        the slot file format: without these aliases every update silently dropped all
        session caches (observed: 249k and 98k tokens evaluated again after an update).
        A snapshot that does not fit anyway fails visibly in llama and falls back to a cold prompt.
        """
        aliases = []
        placement = self.placements.get(model_id)
        if placement is None or SINGLE_DEVICE_PLACEMENT.fullmatch(str(placement)):
            aliases += [self.session_fingerprint(model_id, placement=f"CUDA{index}") for index in range(8)]
        for binary in self.release_sibling_binaries():
            try:
                aliases.append(self.session_fingerprint(model_id, binary=binary))
            except OSError:
                continue  # A removed or partial runtime version has no snapshots to adopt.
        return aliases

    def release_sibling_binaries(self):
        """Other installed builds of the current llama.cpp release, newest first."""
        if not self.binary:
            return []
        current = self.binary.resolve()
        release = RUNTIME_RELEASE.match(current.parent.name)
        if not release:
            return []
        siblings = []
        try:
            for folder in current.parent.parent.iterdir():
                candidate = folder / current.name
                same_release = RUNTIME_RELEASE.match(folder.name)
                if (folder != current.parent and same_release and same_release.group(1) == release.group(1)
                        and candidate.is_file()):
                    siblings.append((candidate.stat().st_mtime_ns, candidate))
        except OSError:
            return []
        return [path for _, path in sorted(siblings, reverse=True)]

    def session_fingerprint(self, model_id, placement=None, binary=None):
        model = self.session_model(model_id)
        path = Path(model["path"])
        shard = SHARD.match(path.name)
        paths = sorted(path.parent.glob(shard.group(1) + "-*.gguf")) if shard else [path]
        if model.get("projector"):
            paths += [Path(model["projector"])]
        if model.get("engram"):
            paths += [Path(model["engram"])]
        binary = Path(binary) if binary else self.binary
        if binary:
            paths += [binary] + sorted(binary.parent.glob("*.dll"))
        identity = [(str(item.resolve()), item.stat().st_size, item.stat().st_mtime_ns) for item in paths]
        metadata = model_metadata(path, allow_metadata_only=True) or {}
        policy = self.policies.get(model_id) or model_runtime_policy(
            model, self.placements.get(model_id), fit_target=self.fit_target, gpu_layers=self.gpu_layers)
        policy = vision_batch_policy(model, limit_context_policy(model, policy))
        # Preserve the existing default layer/single-GPU snapshot identity:
        # the same loaded configuration must not force a large prefix re-eval.
        # The window size is no part of a slot snapshot: llama.cpp stores the
        # used cells per layer, and a restore into a window that is too small
        # fails visibly and falls back to a cold prompt. Keeping it out lets a
        # session survive loading the same model with another context limit.
        # A slot snapshot holds the KV values per layer, not per device: a single-GPU model
        # that loads on CUDA1 after a restart reuses the cache it saved on CUDA0.
        if placement is None:
            placement = self.placements.get(model_id)
            if placement is not None and SINGLE_DEVICE_PLACEMENT.fullmatch(str(placement)):
                placement = "single-gpu"
        fingerprint = dict(version=2, files=identity, cache="q8_0", slots=1,
                           template=native_history_template(metadata.get("tokenizer.chat_template", "")),
                           placement=placement, fit=self.fit_target, gpuLayers=self.gpu_layers,
                           split="layer" if policy["split"] == "none" else policy["split"])
        if model.get("projector") and model["role"] != "embedding":
            # Default/fitted vision loads also changed their physical batching.
            # A snapshot must describe the effective decoder, not the unsafe
            # logical batch recorded by an older measured profile.
            fingerprint["visionBatch"] = {key: policy[key] for key in ("batchSize", "ubatchSize")}
        if policy.get("mtpMode"):
            # llama.cpp persists draft state alongside the target slot.
            fingerprint["mtp"] = dict(mode=policy["mtpMode"], draftTokens=mtp_draft_tokens(),
                                      files=file_identity([Path(path) for path in policy.get("mtpShards", [])]))
            if policy.get("specType"):
                fingerprint["mtp"]["specType"] = policy["specType"]
            if policy.get("promptLookup"):
                fingerprint["mtp"]["promptLookup"] = MOE_PROMPT_LOOKUP_TOKENS
        if policy["split"] == "tensor" or policy.get("profileId") or policy.get("contextPolicy") == "profile-fallback-full-context":
            # Explicit tensor/profiled loads have distinct fitting, context,
            # projector and batch settings; include their effective config.
            fingerprint.update(context=policy["context"], fit="off", gpuLayers=policy["gpuLayers"],
                               runtimePolicy={key: value for key, value in policy.items()
                                              if key not in ("profileId", "fallbackReason")})
        return fingerprint

    def session_prepare(self, model, key, session_id=None, parent_session_id=None):
        with self.locks.instance(model):
            return self.sessions.prepare(model, key, session_id, parent_session_id)

    def session_delete(self, session_ids, session_keys):
        models = [instance for item in discover_models(self.root)
                  for instance in (item["id"], item["id"] + "@subagent")]
        with self.locks.exclusive():
            return self.sessions.delete(session_ids, session_keys, models)

    def session_save(self, model, key, prompt_tokens=None, force=True, new_tokens=None):
        with self.locks.instance(model):
            return self.sessions.save(model, key, prompt_tokens, force, new_tokens)

    def session_prefill(self, model, key, request_body, cancelled=None, report=None, prompt_tokens=None):
        with self.locks.instance(model):
            return self.sessions.prefill(model, key, request_body, cancelled, report, prompt_tokens)

    def session_external(self, model):
        # A local client that talks to the OpenAI endpoint directly replaces the
        # single slot. Save and release its owner first.
        with self.locks.instance(model):
            return self.sessions.release_external(model)

    def session_discard(self, model, key):
        # A finished delegated session. Its files on the other instance go too; nobody works there with this key.
        with self.locks.instance(model):
            return self.sessions.discard(model, key)

    def save_sessions(self, then):
        """Save every resident session for the end of the runtime, then run `then` before anything can change again.

        The main session comes first, so preparation still running on GPU1 cannot delay its snapshot.
        """
        self.stopping.set()
        with self.locks.instance(self.locks.MAIN):
            self.sessions.save_all([model for model in list(self.sessions.resident)
                                    if self.locks.name(model) == self.locks.MAIN])
            with self.locks.exclusive():
                self.sessions.save_all()
                then()

    def session_barrier(self, model):
        # A disconnected control client does not mean the native slot has
        # drained. Acquire the lock of the same instance before checking that state.
        with self.locks.instance(model):
            try:
                # A cancelled prefill ends only after llama's current batch, which can take minutes on a cold,
                # CPU-offloaded model; report "idle" only once the slot really drained.
                self.sessions._idle_slot(model, timeout=PREPARATION_DRAIN_SECONDS)
                return dict(status="idle")
            except Exception as error:
                return dict(status="unavailable", detail=str(error)[:500])

    def session_reset_epoch(self, epoch):
        with self.locks.exclusive():
            # Resident unowned/stateless native requests also make a reset busy.
            current = self.router("v1/models").get("data", [])
            loaded = []
            for item in current:
                state = item.get("status", {}).get("value")
                if state == "loading":
                    return dict(status="busy", epoch=epoch)
                if state in ("loaded", "sleeping"):
                    loaded.append(item["id"])
                    if any(slot.get("is_processing") for slot in self.sessions._slots(item["id"])):
                        return dict(status="busy", epoch=epoch)
            return self.sessions.reset_epoch(epoch, loaded_models=loaded)

    def prepare_projectors(self):
        """BF16 copies for vision files that overflow in F16; the next refresh puts them into the presets."""
        return prepare_copies([model["projector"] for model in discover_models(self.root) if model.get("projector")],
                              self.preset.resolve().parent / "projectors", self.binary)

    def refresh(self):
        options = dict(placements=self.placements, managed_gpu=True, fit_target=self.fit_target,
                       gpu_layers=self.gpu_layers, resolved_policies=self.policies, agent_instances=True, binary=self.binary)
        # Almost every refresh finds the presets unchanged and must not wait for work on GPU1. The main lock
        # only keeps this reader out of a running load, whose placement and policy change together.
        with self.locks.instance(self.locks.MAIN):
            models, text = render_presets(self.root, self.preset, **options)
            if presets_current(self.preset, text):
                return models
        with self.locks.exclusive():
            return write_presets(self.root, self.preset, **options)

    def _active(self):
        """The native instances that are loaded or loading, by name."""
        return {item["id"]: item for item in self.router("v1/models")["data"]
                if item.get("status", {}).get("value") in ("loaded", "loading", "sleeping")}

    def _unload_and_wait(self, model_ids, message):
        for item in model_ids:
            self.router("models/unload", {"model": item})
        deadline = time.monotonic() + 60
        while model_ids and any(item.get("status", {}).get("value") in ("loaded", "loading", "sleeping")
                                and item["id"] in model_ids for item in self.router("v1/models")["data"]):
            if time.monotonic() > deadline:
                raise TimeoutError(message)
            time.sleep(.1)

    def router(self, path, body=None, timeout=15):
        request = urllib.request.Request(f"http://127.0.0.1:{self.port}/{path}",
                  data=json.dumps(body).encode() if body is not None else None,
                  headers={"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=timeout) as response:
            return json.load(response)

    def prepare_completion(self, body, cancelled=None, report=None):
        """Keep long prefills alive only while their native token count advances.

        A watchdog also closes the actual inference socket on caller disconnect;
        abandoning the outer control request alone does not cancel llama's task.
        The session cache drains the slot before releasing the preparation lease.
        """
        progress = PreparationProgress(len(body["prompt"]), cancelled, report=report)
        # The watchdog enforces the progress budget (long first batch, then adaptive); the socket deadline only
        # catches a server that stops answering altogether and must not be shorter than that first budget.
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=PREPARATION_FIRST_PROGRESS_SECONDS + 60)
        finished, failures = threading.Event(), []
        response = None

        def disconnect():
            active_socket = connection.sock
            if active_socket is None and response is not None:
                active_socket = getattr(getattr(getattr(response, "fp", None), "raw", None), "_sock", None)
            if active_socket is not None:
                try:
                    active_socket.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass

        def watch():
            while not finished.wait(0.1):
                if not failures:
                    try:
                        progress.check()
                    except Exception as error:
                        failures.append(error)
                if failures:
                    disconnect()

        watchdog = threading.Thread(target=watch, daemon=True)
        watchdog.start()
        try:
            progress.check()
            connection.request("POST", "/completion", json.dumps(dict(body, stream=True, return_progress=True)),
                {"Content-Type": "application/json", "Accept": "text/event-stream"})
            progress.check()
            response = connection.getresponse()
            if response.status != 200:
                raise RuntimeError(f"Native preparation returned HTTP {response.status}: " +
                    response.read(4096).decode("utf-8", errors="replace"))
            while True:
                progress.check()
                line = response.readline(16 * 1024**2 + 1)
                if not line:
                    break
                if len(line) > 16 * 1024**2:
                    raise RuntimeError("Native preparation event exceeds its size limit")
                if not line.startswith(b"data:"):
                    continue
                data = line[5:].strip()
                if data == b"[DONE]":
                    break
                event = json.loads(data)
                if not isinstance(event, dict):
                    raise RuntimeError("Native preparation returned an invalid event")
                if "error" in event:
                    raise RuntimeError("Native preparation failed: " + str(event["error"])[:500])
                progress.observe(event)
                if event.get("stop") is True:
                    return event
            raise RuntimeError("Native preparation ended without final token accounting")
        except Exception as error:
            if failures:
                raise failures[0] from error
            if isinstance(error, PreparationTimeoutError):
                raise
            if isinstance(error, TimeoutError):
                raise PreparationTimeoutError("Native preparation made no progress before its socket deadline") from error
            raise
        finally:
            finished.set()
            disconnect()
            if response is not None:
                response.close()
            connection.close()
            watchdog.join(timeout=1)

    def record(self, model, device, outcome, detail=None):
        with (self.state / "gpu-placement.jsonl").open("a", encoding="utf-8") as stream:
            stream.write(json.dumps({"time": time.time(), "model": model, "device": device or "multi-gpu-auto",
                                     "outcome": outcome, "settings": self.policies.get(model), "detail": detail}) + "\n")

    def configure_router_environment(self, source):
        environment = runtime_environment(source, self.state)
        self.router_allreduce = environment.get("GGML_CUDA_ALLREDUCE", "").strip().lower() or None
        self.router_cuda_graphs_disabled = "GGML_CUDA_DISABLE_GRAPHS" in environment
        profiles, diagnostic = read_model_load_profiles(self.state)
        if diagnostic:
            self.record("catalog", None, "profile-ignored", diagnostic)
        if not profiles:
            return environment
        gpus = gpu_profile_inventory()
        matched = False
        for model in discover_models(self.root):
            profile = matching_model_load_profile(profiles, model, self.binary, gpus)
            if profile:
                matched = True
                if profile["split"] == "layer":
                    self.record(model["id"], None, "profile-environment", {
                        "profileId": profile["id"], "split": "layer", "environment": "unchanged"})
                    continue
                if self.router_cuda_graphs_disabled:
                    self.record(model["id"], None, "profile-ignored", "Human CUDA graphs-disable override retained; automatic tensor profile skipped.")
                    break
                if "GGML_CUDA_ALLREDUCE" not in source:
                    environment["GGML_CUDA_ALLREDUCE"] = profile["allReduce"]
                    self.router_allreduce = profile["allReduce"]
                self.record(model["id"], None, "profile-environment", {
                    "profileId": profile["id"], "allReduce": self.router_allreduce,
                    "source": "human-environment" if "GGML_CUDA_ALLREDUCE" in source else "local-profile"})
                break
        if not matched:
            self.record("catalog", None, "profile-ignored", "No exact model/runtime/GPU identity match at startup.")
        return environment

    def resolve_load_policy(self, model, device):
        if device or "MISSUM_NATIVE_MULTI_GPU_SPLIT" in os.environ:
            return model_runtime_policy(model, device, split_mode=multi_gpu_split_mode(),
                                        fit_target=self.fit_target, gpu_layers=self.gpu_layers)
        profiles, diagnostic = read_model_load_profiles(self.state)
        if diagnostic:
            self.record(model["id"], device, "profile-ignored", diagnostic)
        if profiles:
            profile = matching_model_load_profile(profiles, model, self.binary, gpu_profile_inventory())
            if profile and (profile["split"] == "layer" or
                            (not self.router_cuda_graphs_disabled and self.router_allreduce == profile["allReduce"])):
                policy = measured_model_policy(model, profile, self.fit_target)
                self.record(model["id"], device, "profile-selected", {"profileId": profile["id"]})
                return policy
            if profile and self.router_cuda_graphs_disabled:
                reason = "Human CUDA graphs-disable override retained; restart without it to apply the validated tensor profile."
            else:
                reason = ("Matching profile requires a native supervisor restart with its validated AllReduce setting."
                          if profile else "No exact model/runtime/GPU identity match; default placement retained.")
            self.record(model["id"], device, "profile-ignored", reason)
        return model_runtime_policy(model, device, fit_target=self.fit_target, gpu_layers=self.gpu_layers)

    @staticmethod
    def _argument(item, name):
        arguments = item.get("status", {}).get("args", [])
        try:
            return arguments[arguments.index(name) + 1]
        except (ValueError, IndexError):
            return None

    def agent_status(self, model_id, context_length=None):
        """Where a subagent of this model can work right now; asking loads nothing.

        "parallel" on the GPU1 copy, which `agent_prepare` loads when it is not `resident`, else "sequential" on the
        main instance while the main agent waits; `reason` then tells why the copy is not used
        ("subagent.gpu_busy_image": only for as long as an image is drawn there). Takes no lock: it only reads, and an
        operation that relies on the answer asks again under the lock of the instance it uses.
        """
        status = self._secondary_agent_status(model_id, context_length)
        if status["allowed"]:
            return dict(status, executionMode="parallel")
        status.pop("resident")
        if status["reason"] in ("subagent.primary_not_loaded", "subagent.model_not_language"):
            return dict(status, executionMode="unavailable", instanceId=None, gpuIndex=None)
        if "contextLength" not in status:
            props = self.router("props?model=" + urllib.parse.quote(status["modelId"], safe=""))
            context = props.get("default_generation_settings", {}).get("n_ctx")
            if type(context) is int:
                status["contextLength"] = context
        return dict(status, executionMode="sequential", instanceId=status["modelId"], gpuIndex=0)

    def _full_gpu_residency(self, item, model, instance):
        """Require a fixed full-offload load, not an auto-fit or CPU-backed instance."""
        policy = self.policies.get(instance, {})
        fit = self._argument(item, "--fit") or policy.get("fit")
        layers = self._argument(item, "--n-gpu-layers") or self._argument(item, "-ngl") or policy.get("gpuLayers")
        metadata = model_metadata(Path(model["path"]), allow_metadata_only=True) or {}
        blocks = metadata.get(metadata.get("general.architecture", "") + ".block_count")
        if fit != "off" or layers is None or not re.fullmatch(r"[0-9]+", str(layers)):
            return "subagent.primary_offload_unknown"
        layers = int(layers)
        if layers < 999 and (type(blocks) is not int or layers <= blocks):
            return "subagent.primary_cpu_offload"
        # Explicit tensor overrides may put individual tensors on CPU even
        # when n-gpu-layers requests all layers.
        arguments = item.get("status", {}).get("args", [])
        if (self._argument(item, "--override-tensor") or self._argument(item, "-ot")
                or "--no-kv-offload" in arguments or "-nkvo" in arguments
                or self._argument(item, "--mmproj-device") == "CPU"):
            return "subagent.primary_cpu_offload"
        return None

    def _secondary_agent_status(self, model_id, context_length=None):
        """Whether GPU1 can hold, or already holds, the exact copy of this main model.

        `resident` tells the two apart: a load is admitted without a copy, a subagent only works on one. A copy goes on
        working while its main model is away for an image or loads again.
        """
        model = self.session_model(model_id)
        base = model["id"]
        replica = base + "@subagent"
        result = dict(allowed=False, reason=None, modelId=base, instanceId=replica, gpuIndex=1, resident=False)
        if model["role"] == "embedding":
            return dict(result, reason="subagent.model_not_language")
        active = self._active()
        parent, existing = active.get(base), active.get(replica)
        others = any(name not in (base, replica) for name in active)
        if parent is None or parent["status"]["value"] == "loading":
            context = self.policies.get(replica, {}).get("context")
            gpu = next((item for item in gpu_inventory() if item["index"] == 1), None) if existing and not others else None
            if gpu and type(context) is int and (context_length or 0) <= context:
                status = self._existing_copy_status(result, model, existing, gpu, context)
                if status["allowed"]:
                    return status
            return dict(result, reason="subagent.primary_not_loaded")
        devices = gpu_inventory()
        primary_gpu = next((item for item in devices if item["index"] == 0), None)
        secondary_gpu = next((item for item in devices if item["index"] == 1), None)
        if not primary_gpu or not secondary_gpu:
            return dict(result, reason="subagent.second_gpu_unavailable")
        parent_device = self._argument(parent, "--device") or self.placements.get(base)
        parent_split = self._argument(parent, "--split-mode") or self.policies.get(base, {}).get("split")
        if parent_split != "none" or parent_device != primary_gpu["device"]:
            return dict(result, reason="subagent.primary_uses_multiple_gpus" if parent_split != "none"
                        or parent_device and "," in parent_device else "subagent.primary_not_gpu0")
        residency_error = self._full_gpu_residency(parent, model, base)
        if residency_error:
            return dict(result, reason=residency_error)
        if others:
            return dict(result, reason="subagent.other_model_resident")
        if base in self.agent_failures:
            return dict(result, reason=self.agent_failures[base])
        # Checked after everything that rules the copy out for good: this reason is worth waiting for.
        if self.image_gpu == 1:
            return dict(result, reason="subagent.gpu_busy_image")
        props = self.router("props?model=" + urllib.parse.quote(base, safe=""))
        context = props.get("default_generation_settings", {}).get("n_ctx")
        if type(context) is not int or context < 2048:
            return dict(result, reason="subagent.context_unavailable")
        if context_length is not None and context_length > context:
            return dict(result, reason="subagent.context_too_large")
        reserve = self._reserve_bytes()
        if primary_gpu["free"] < reserve:
            return dict(result, reason="subagent.primary_vram_insufficient", contextLength=context)
        host_free = available_host_memory()
        # Full GPU offload still needs host token/batch buffers. Preserve
        # physical headroom; swap capacity is not evidence of free RAM.
        host_required = reserve + 512 * 1024**2 + context * 64
        result.update(contextLength=context, requiredHostBytes=host_required, freeHostBytes=host_free)
        if host_free is None:
            return dict(result, reason="subagent.ram_unavailable")
        if host_free < host_required:
            return dict(result, reason="subagent.ram_insufficient")
        if existing:
            return self._existing_copy_status(result, model, existing, secondary_gpu, context)
        # The replica is an exact copy of the primary (same weights, context, cache types,
        # batches and draft), so what the finished primary load really took on GPU0 is what
        # the replica takes on GPU1. The header estimate only decides before that is measured:
        # it overstates long contexts by many GiB (Muse-Glimmer at 402k: 48.2 GiB estimated,
        # 33.4 GiB measured), which kept fitting replicas off a nearly empty GPU1.
        measured = self.allocations.get(base, 0)
        weights = model_file_bytes(model) - model_lazy_bytes(model)
        if measured >= weights:
            required, basis = measured + reserve, "measured"
        else:
            # No measurement, or one too small to hold the weights (memory freed elsewhere
            # during the load): fall back to the conservative estimate.
            estimate = estimate_replica_bytes(model, context, kv_bytes=self.measured_kv_bytes(model, context))
            if estimate is None:
                return dict(result, reason="subagent.resource_estimate_unavailable")
            required, basis = max(measured, estimate) + reserve, "estimated"
        result.update(contextLength=context, requiredBytes=required, freeBytes=secondary_gpu["free"],
                      requiredBasis=basis)
        if secondary_gpu["free"] < required:
            return dict(result, reason="subagent.vram_insufficient")
        return dict(result, allowed=True)

    def _reserve_bytes(self):
        return max(2048, int(self.fit_target)) * 1024**2

    def _existing_copy_status(self, result, model, existing, gpu, context):
        """The same for a copy that is loaded or loading on GPU1.

        Its model/KV/work buffers are already committed. Admission still requires *additional* free safety headroom,
        not enough free memory to allocate the same replica a second time.
        """
        replica, reserve = existing["id"], self._reserve_bytes()
        result = dict(result, contextLength=context, requiredBytes=reserve, freeBytes=gpu["free"])
        if existing["status"]["value"] == "loading":
            # agent_prepare waits for it.
            return dict(result, allowed=True)
        result["resident"] = True
        device = self._argument(existing, "--device") or self.placements.get(replica)
        split = self._argument(existing, "--split-mode") or self.policies.get(replica, {}).get("split")
        if device != gpu["device"] or split != "none":
            return dict(result, reason="subagent.secondary_not_gpu1")
        props = self.router("props?model=" + urllib.parse.quote(replica, safe=""))
        own_context = props.get("default_generation_settings", {}).get("n_ctx")
        if type(own_context) is not int or own_context < 2048:
            return dict(result, reason="subagent.context_unavailable")
        if own_context != context:
            return dict(result, reason="subagent.context_mismatch", replicaContextLength=own_context)
        if self._full_gpu_residency(existing, model, replica):
            return dict(result, reason="subagent.secondary_offload_unknown")
        if gpu["free"] < reserve:
            return dict(result, reason="subagent.vram_insufficient")
        return dict(result, allowed=True)

    def agent_prepare(self, model_id, key, session_id=None, parent_session_id=None, prefix_key=None,
                      prefix_request=None, cancelled=None, instance_id=None, context_length=None):
        """Prepare a subagent's own session on the instance agent_status names, once the GPU1 copy is loaded.

        The caller may own the turn of one instance only and names it with `instance_id`. If the subagent
        belongs elsewhere by now, the answer is just the current status and no slot is touched.
        """
        def gone():
            return self.stopping.is_set() or cancelled is not None and cancelled()

        def check():
            self.sessions._check_preparation_cancelled(gone)

        while True:
            check()
            availability = self.agent_status(model_id, context_length)
            instance = availability["instanceId"]
            if instance is None or instance_id not in (None, instance):
                return availability
            if availability.get("resident") is False and instance.endswith("@subagent"):
                self._load_copy(availability["modelId"])
                if not self.agent_status(model_id, context_length).get("resident", True):
                    raise RuntimeError("subagent.runtime_load_failed")
                continue
            with self.locks.instance(instance, check):
                # The copy may have been unloaded or become unusable while this waited for its lock.
                availability = self.agent_status(model_id, context_length)
                if availability["instanceId"] != instance:
                    continue
                cache = self.sessions.prepare_child(instance, key, session_id, parent_session_id,
                                                    prefix_key, prefix_request, gone)
            return dict(availability, cacheStatus=cache["status"],
                cachedTokens=cache.get("restoredTokens", cache.get("residentTokens", 0)),
                **{name: cache[name] for name in ("prefixStatus", "prefixTokens", "prefixEvaluatedTokens",
                                                  "prefixDetail", "detail") if name in cache})

    def _copy_state(self, model_id):
        """What a main load reports about the GPU1 copy."""
        try:
            availability = self._secondary_agent_status(model_id)
        except (OSError, RuntimeError, ValueError) as error:
            return dict(allowed=False, reason="subagent.status_unavailable", modelId=model_id,
                        instanceId=model_id + "@subagent", gpuIndex=1, loaded=False, detail=str(error)[-400:])
        return dict(availability, loaded=availability.pop("resident") and availability["allowed"])

    def _preload_copy(self, model_id):
        """Loads the GPU1 copy next to its main model, in the background.

        A subagent then finds it ready, and the first answer of the main agent does not wait for it.
        """
        state = self._copy_state(model_id)
        if state["allowed"] and not state["loaded"]:
            self.preload = threading.Thread(target=self._load_copy, args=(model_id,), daemon=True)
            self.preload.start()
        return state

    def _load_copy(self, model_id):
        """Loads the GPU1 copy or waits for the load that is running.

        The copy belongs to its main model: a subagent that goes away meanwhile does not stop it. A failed allocation
        stays until the main model is reloaded.
        """
        replica = model_id + "@subagent"
        try:
            self.load(replica, cancelled=self.stopping.is_set)
        except (PreparationCancelledError, CopyNotAdmittedError):
            pass
        except (OSError, RuntimeError, ValueError) as error:
            self.agent_failures.setdefault(model_id, "subagent.runtime_load_failed")
            self.record(replica, self.placements.get(replica), "load-failed", str(error)[-4000:])

    def image_models(self):
        models = discover_image_models(self.root)
        # A complete model can draw soon: get the program for it now instead of with the first order.
        if any(not model["missing"] for model in models):
            self.image_runtime.start()

        def listed(kind):
            return [{key: model[key] for key in ("id", "displayName", "family", "missing")}
                    for model in models if model["kind"] == kind]

        return dict(models=listed("image"), videos=listed("video"))

    def _image_model(self, model_id, kind="image"):
        """The selected model when it is complete, else the first complete one: the choice the app's menu shows."""
        models = [model for model in discover_image_models(self.root) if model["kind"] == kind]
        if not models:
            raise ValueError(kind + ".model_missing")
        selected = next((item for item in models if item["id"] == model_id), None)
        if selected and not selected["missing"]:
            return selected
        complete = next((item for item in models if not item["missing"]), None)
        if complete is None:
            raise ValueError(kind + ".model_incomplete: " + "; ".join((selected or models[0])["missing"]))
        return complete

    def image_plan(self, model_id, instance=None, kind="image"):
        """Where the next order draws (images or videos) and which language model instances make room first (`unload`).

        An agent gives up its own instance and its GPU: a subagent the `instance` it works on, the main agent (None) the
        main model. The other agent keeps working. A model on both GPUs, or none at all, leaves the choice of the GPU.
        """
        model = self._image_model(model_id, kind)
        devices = gpu_inventory()
        if not devices:
            raise ValueError(kind + ".gpu_unavailable")
        active = self._active()
        on_copy = (instance or "").endswith(SUBAGENT_SUFFIX)
        own = [name for name in active if name.endswith(SUBAGENT_SUFFIX) == on_copy]

        def occupied(names):
            # An instance without a known place may be on every GPU.
            return {device for name in names for device in self.occupied.get(name)
                    or (self.placements.get(name) or ",".join(gpu["device"] for gpu in devices)).split(",")}

        mine, others = occupied(own), occupied(name for name in active if name not in own)
        choices = ([gpu for gpu in devices if gpu["device"] in mine]
                   or [gpu for gpu in devices if gpu["device"] not in others] or devices)
        # What an own instance occupies is free by then; only without one does the free memory of the moment count.
        target = max(choices, key=lambda gpu: (gpu.get("total", gpu["free"]), 0 if own else gpu["free"], gpu["index"]))
        return dict(modelId=model["id"], displayName=model["displayName"], gpuIndex=target["index"], unload=own,
                    requiredBytes=required_bytes(model) + int(self.fit_target) * 1024**2)

    @staticmethod
    def _gpu_free(index):
        return next((gpu["free"] for gpu in gpu_inventory() if gpu["index"] == index), 0)

    @staticmethod
    def _image_order(order, index):
        prompt, width, height = order.get("prompt"), order.get("width", 1024), order.get("height", 1024)
        seed, count = order.get("seed"), order.get("count", 1)
        if not isinstance(prompt, str) or not prompt.strip() or len(prompt) > 131072:
            raise ValueError("image.invalid_prompt")
        if any(type(value) is not int or not 256 <= value <= 2048 or value % 64 for value in (width, height)):
            raise ValueError("image.invalid_size")
        if type(count) is not int or not 1 <= count <= 4 \
                or seed is not None and (type(seed) is not int or not 0 <= seed < 2**31):
            raise ValueError("image.invalid_request")
        references = []
        for item in order.get("references") or []:
            # A number means the image of an earlier order of the same request.
            if type(item) is int and 0 <= item < index:
                references.append(item)
                continue
            try:
                references.append(base64.b64decode(item, validate=True))
            except (TypeError, ValueError) as error:
                raise ValueError("image.invalid_reference") from error
        return dict(prompt=prompt, width=width, height=height, seed=seed, count=count, references=references)

    @staticmethod
    def _video_order(order, index):
        prompt, seed, sizes = order.get("prompt"), order.get("seed"), (order.get("width"), order.get("height"))
        frames, fps = order.get("frames"), order.get("fps", 24)
        if not isinstance(prompt, str) or not prompt.strip() or len(prompt) > 131072:
            raise ValueError("video.invalid_prompt")
        if any(type(value) is not int or not 256 <= value <= 2560 or value % 64 for value in sizes):
            raise ValueError("video.invalid_size")
        if type(frames) is not int or not 9 <= frames <= 481 or frames % 8 != 1 or type(fps) is not int or not 8 <= fps <= 60 \
                or seed is not None and (type(seed) is not int or not 0 <= seed < 2**31):
            raise ValueError("video.invalid_request")
        ends = []
        for item in (order.get("startImage"), order.get("endImage")):
            # A number means the last frame of an earlier video of the same request.
            if item is None or type(item) is int and 0 <= item < index:
                ends.append(item)
                continue
            try:
                ends.append(base64.b64decode(item, validate=True))
            except (TypeError, ValueError) as error:
                raise ValueError("video.invalid_reference") from error
        return dict(prompt=prompt, width=sizes[0], height=sizes[1], seed=seed, frames=frames, fps=fps, count=1, references=ends)

    def image_generate(self, body, progress, cancelled, done, failed, kind="image"):
        """Draws all `images` (or `videos`) of one request with one load of the model; each one is handed over as soon as
        it is ready."""
        model = self._image_model(body.get("model"), kind)
        gpu, orders = body.get("gpuIndex", 0), body.get(kind + "s")
        if type(gpu) is not int or gpu < 0 or not isinstance(orders, list) or not orders \
                or any(not isinstance(order, dict) for order in orders):
            raise ValueError(kind + ".invalid_request")
        check_order = self._image_order if kind == "image" else self._video_order
        orders = [check_order(order, index) for index, order in enumerate(orders)]

        def stopped():
            # The drawing is a process of its own and must not outlive the supervisor.
            return cancelled() or (Path(self.state) / "stop.requested").exists()

        def check():
            if stopped():
                raise ImageCancelled("image.cancelled")

        server = self.image_runtime.wait(progress, stopped)
        while not self.image_lock.acquire(timeout=0.5):
            check()
            progress(dict(phase="waiting"))
        free = 0
        try:
            self._take_gpu(gpu, check)
            free = self._gpu_free(gpu)
            self.record(model["id"], f"CUDA{gpu}", kind + "-drawing")
            draw(server, model, gpu, orders, progress, stopped, done, failed, memory=free,
                 log=lambda text: (self.state / "image.log").write_text(text, encoding="utf-8"))
            self.record(model["id"], f"CUDA{gpu}", kind + "-finished")
        finally:
            # Its memory returns a moment after the drawing process has ended. A main model that is placed before that
            # would be spread over both GPUs for its whole session.
            deadline = time.monotonic() + 15
            while self._gpu_free(gpu) < free - 512 * 1024**2 and time.monotonic() < deadline:
                time.sleep(0.25)
            self.image_gpu = None
            self.image_lock.release()
            self._restore_copy()

    def _take_gpu(self, gpu, check):
        """From here on no language model is loaded onto this GPU; a copy that came back since the plan goes again."""
        with self.locks.instance(SUBAGENT_SUFFIX if gpu == 1 else "", check):
            for name in self._active() if gpu == 1 else ():
                if name.endswith(SUBAGENT_SUFFIX):
                    self.sessions.save(name, None)
                    self._unload_and_wait([name], "The subagent copy is still unloading")
            self.image_gpu = gpu

    def _restore_copy(self):
        """An image on GPU1 has taken the place of the copy; it comes back for the next turn of a subagent."""
        try:
            for name in self._active():
                if not name.endswith(SUBAGENT_SUFFIX):
                    self._preload_copy(name)
        except (OSError, ValueError):
            pass  # The runtime is gone; the next main load brings the copy back.

    def project_device_bytes(self, model, device, policy):
        """Device memory one instance of this load needs, projected before any weights are read.

        llama-fit-params builds the model and its context without allocating them and reports
        weights, KV and compute buffers for exactly this context and batch. The projector and
        the process' CUDA context come on top, and an MTP draft keeps a second context of the
        same window. None without that tool or a readable projection.
        """
        if not self.binary:
            return None
        tool = self.binary.with_name("llama-fit-params" + (".exe" if os.name == "nt" else ""))
        if not tool.is_file():
            return None
        context = policy.get("context") or model["context"]
        arguments = [str(tool), "-m", Path(model["path"]).as_posix(), "--device", device, "-c", str(context),
                     "-ngl", "999", "-fa", policy.get("flashAttention", "on"), "-ctk", policy.get("cacheK", "q8_0"),
                     "-ctv", policy.get("cacheV", "q8_0"), "-np", "1", "--fit", "on",
                     "--fit-target", str(self.fit_target), "-lv", "4"]
        if "," in device:
            arguments += ["-sm", "layer"]
        for setting, flag in (("batchSize", "-b"), ("ubatchSize", "-ub")):
            if setting in policy:
                arguments += [flag, str(policy[setting])]
        try:
            result = subprocess.run(arguments, capture_output=True, text=True, timeout=180,
                                    env=runtime_environment(os.environ, Path(self.state)),
                                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
        except (OSError, subprocess.SubprocessError):
            return None
        return parse_fit_projection((result.stdout or "") + (result.stderr or ""), device, model, policy)

    def _projection(self, model, model_id, device, devices, context_length, maximum, mtp_options):
        """(policy, cached llama-fit-params projection or None) for one load policy.

        A device list ("CUDA0,CUDA1") projects the layer split across those GPUs.
        """
        policy, _ = self._load_policy(model, None if "," in device else device, context_length, maximum, False,
                                      model_id, mtp_options, True, None, devices)
        key = json.dumps([model_id, device, str(self.binary), {name: policy.get(name) for name in (
            "context", "batchSize", "ubatchSize", "mtpMode", "cacheK", "cacheV")}], sort_keys=True)
        with self.projection_lock:
            projection = self.projections.get(key)
        if projection is None:
            projection = self.project_device_bytes(model, device, policy)
            if projection is not None:
                with self.projection_lock:
                    self.projections[key] = projection
        return policy, projection

    def _single_gpu_decision(self, model, model_id, device, devices, context_length, maximum, mtp_options):
        """Projected need of one instance on `device` and whether GPU0 and GPU1 can hold it."""
        policy, projection = self._projection(model, model_id, device, devices, context_length, maximum, mtp_options)
        if projection is None:
            return None
        gpu = next((item for item in devices if item["device"] == device), None)
        partner = next((item for item in devices if item["index"] == 1), None)
        required = projection["bytes"] + int(self.fit_target) * 1024**2
        fits = gpu is not None and gpu["free"] >= required
        return dict(placement="single-gpu" if fits else "multi-gpu", context=policy["context"],
                    requiredBytes=required, freeBytes=gpu["free"] if gpu else None, projection=projection,
                    subagentExpected=bool(fits and partner and model["role"] != "embedding"
                                          and partner["free"] >= required))

    def _precheck_single_gpu(self, model, model_id, device, devices, context_length, maximum, mtp_options):
        """Keep the main agent on GPU0 only when its configured context fits there.

        Decided before reading weights, from the policy the load would use. Then an equal
        GPU1 holds the subagent replica. A context that does not fit loads across all GPUs
        at once instead of failing on GPU0 first. Without a projection the native
        allocation trial decides as before.
        """
        decision = self._single_gpu_decision(model, model_id, device, devices, context_length, maximum, mtp_options)
        if decision is None:
            return device
        fits = decision["placement"] == "single-gpu"
        self.record(model_id, device if fits else None, "placement-precheck", decision)
        return device if fits else None

    def placement_plan(self, model_id, context_length=None):
        """What loading this model with this context limit would do, without loading anything.

        Missum unloads its other models before a new main model loads, so their memory
        counts as free: while any model is resident, the free memory measured before the
        last main-model load stands in for the current one.
        """
        model = next((item for item in discover_models(self.root) if item["id"] == model_id), None)
        if model is None:
            raise ValueError("Model is not in the local catalog")
        maximum = model["context"]
        if context_length is not None and (type(context_length) is not int or not 2048 <= context_length <= maximum):
            raise ValueError("Context limit must be between 2048 and the model's supported maximum")
        plan = dict(modelId=model_id, contextLength=context_length or model["context"], placement="multi-gpu",
                    subagentExpected=False, source="weights", requiredBytes=None, gpus=[])
        if model["role"] == "embedding":
            return dict(plan, placement="not-applicable")
        current = gpu_inventory()
        resident = any(item.get("status", {}).get("value") in ("loaded", "loading", "sleeping")
                       for item in self.router("v1/models")["data"])
        if not resident:
            self.baseline_devices = [dict(gpu) for gpu in current]
        devices = [dict(gpu) for gpu in (self.baseline_devices if resident and self.baseline_devices else current)]
        plan["gpus"] = [dict(index=gpu["index"], device=gpu["device"], freeBytes=gpu["free"]) for gpu in devices]
        if not devices:
            return dict(plan, placement="unknown", source="no-gpu")
        plan["modelMaximumContext"] = maximum
        device = choose_single_gpu(model, devices, self.fit_target)
        mtp_options = mtp_load_options(model, binary=self.binary)
        if device is None:
            # The weights alone exceed GPU0: the model loads across both GPUs.
            return plan
        decision = self._single_gpu_decision(model, model_id, device, devices, context_length, maximum, mtp_options)
        if decision is None:
            return dict(plan, placement="unknown", source="no-projection")
        # No search for the largest window: the Model Hub estimates it from the GGUF header and its
        # calibration table, which local measurements tuned once; a projection per model replaced
        # that estimate with values that were off for some architectures (DeepSeek-V4.1).
        return dict(plan, contextLength=decision["context"], placement=decision["placement"],
                    subagentExpected=decision["subagentExpected"], requiredBytes=decision["requiredBytes"],
                    weightsBytes=decision["projection"]["weights"], source="llama-fit-params")

    def _load_policy(self, model, device, context_length, maximum, replica, base, mtp_options,
                     allow_performance, forced_policy, devices):
        policy = forced_policy or self.resolve_load_policy(model, device)
        if context_length is not None and not replica:
            policy = dict(policy, context=context_length, contextPolicy="user-limit")
            # Fit GPU layers into available VRAM while retaining the
            # explicitly requested KV window. CPU-backed weights stay mmap'ed.
            if not device:
                policy.update(fit="on", gpuLayers="auto", split="layer", fitContext=context_length)
        if replica:
            # Both instances use the same physical KV dimensions and
            # template. A child never spills onto its parent's device.
            props = self.router("props?model=" + urllib.parse.quote(base, safe=""))
            policy = dict(policy, context=props["default_generation_settings"]["n_ctx"])
            parent_policy = self.policies.get(base, {})
            for key in ("batchSize", "ubatchSize", "promptLookup"):
                if key in parent_policy:
                    policy[key] = parent_policy[key]
        policy = dict(policy, **mtp_options)
        performance = (moe_performance_options(model, policy, devices, self.binary, self.measured_kv_bytes)
                       if allow_performance else {})
        return vision_batch_policy(model, dict(policy, **performance)), performance

    def load(self, model_id, context_length=None, cancelled=None):
        """Load a model for the requesting client.

        cancelled tells whether that client went away (its run was cancelled or
        switched to another model). Nobody waits for the model then: the load
        stops and the half-loaded instance is unloaded instead of finishing it or
        retrying it with other settings, which only blocks the next model.
        """
        def check():
            self._check_model_load_stopped()
            self._check_requester_gone(cancelled)

        reused = self._reuse_loaded(model_id, context_length, check)
        if reused is not None:
            return reused
        with self._load_lock(model_id, context_length, check) as held:
            self._check_model_load_stopped()
            # A drawing borrows its GPU for a while. A main model placed meanwhile would be spread over the GPUs or
            # shortened for its whole session, so it waits, unless it returns to GPU0 beside a drawing on GPU1. A copy is
            # refused by its own admission.
            while (self.image_gpu is not None and not model_id.endswith(SUBAGENT_SUFFIX)
                   and (self.image_gpu == 0 or not self._returns_to_gpu0(model_id, context_length))):
                check()
                time.sleep(0.25)
            models = self.refresh()
            model = next((item for item in models if item["id"] == model_id), None)
            if model is None:
                raise ValueError("Model is not in the local catalog")
            maximum = model["context"]
            if context_length is not None and (type(context_length) is not int or not 2048 <= context_length <= maximum):
                raise ValueError("Context limit must be between 2048 and the model's supported maximum")
            current = self.router("v1/models")["data"]
            active = [item for item in current if item.get("status", {}).get("value") in ("loaded", "loading", "sleeping")]
            replica = model.get("instance") == "subagent"
            base = model.get("baseModel", model_id)
            if any(item["id"] not in (base, base + "@subagent") for item in active):
                raise (CopyNotAdmittedError if replica else ValueError)(
                    "Unload the previous model before selecting GPU placement")
            existing = next((item for item in active if item["id"] == model_id), None)
            if existing and context_length is not None and not replica and existing.get("status", {}).get("value") in ("loaded", "sleeping"):
                if not self._has_context(model_id, context_length):
                    if any(slot.get("is_processing") for slot in self.sessions._slots(model_id)):
                        raise ValueError("Cannot change context while the model is processing")
                    self.sessions.save(model_id, None)
                    self._unload_and_wait([item["id"] for item in active if item["id"] in (base, base + "@subagent")],
                                          "Previous model context is still unloading")
                    existing = None
            if existing:
                # Never rewrite the placement of an instance already loading.
                # The pair is ready only after the parent has its actual n_ctx.
                watch = ModelLoadWatch(model, self.load_progress)
                while existing.get("status", {}).get("value") == "loading":
                    self._check_model_load_stopped()
                    self._check_requester_gone(cancelled)
                    if watch.exceeded():
                        raise TimeoutError("Native model load made no progress within its time limit")
                    time.sleep(0.25)
                    existing = next((item for item in self.router("v1/models")["data"]
                                     if item["id"] == model_id), {})
                status = existing.get("status", {})
                if status.get("value") not in ("loaded", "sleeping") or status.get("failed"):
                    raise RuntimeError("Native model load failed; see gpu-placement.jsonl and llama.stderr.log")
                result = {"success": True, "reused": True}
                if not replica:
                    result["subagent"] = self._preload_copy(base)
                return result
            devices = gpu_inventory()
            returns = self._returns_to_gpu0(base, context_length)
            if replica:
                self._require_admission(base)
                device = next(item["device"] for item in devices if item["index"] == 1)
            else:
                if not active:
                    self.baseline_devices = [dict(gpu) for gpu in devices]
                device = choose_single_gpu(model, devices, self.fit_target)
                self.agent_failures.pop(base, None)
            forced_policy = None
            mtp_options = mtp_load_options(model, binary=self.binary)
            if not mtp_options and (model.get("mtp") or model.get("mtp_embedded")):
                # The catalog found a draft but speculation is off for a reason an
                # operator has to be able to see without reading the code.
                supported, reason = native_mtp_support(self.binary)
                if not supported:
                    self.record(model_id, device, "mtp-unsupported", {"reason": reason})
                elif mtp_switch_disabled():
                    self.record(model_id, device, "mtp-disabled", {"reason": f"{MTP_SWITCH_ENVIRONMENT} is set"})
            candidates = ([tuple(Path(item) for item in mtp_options["mtpShards"])]
                          if mtp_options.get("mtpMode") == "external" else [])
            if mtp_options:
                # A switched-off or unsupported draft has no fallback companions either.
                candidates += [tuple(Path(part) for part in group) for group in model.get("mtp_alternatives", ())]
            candidate_index = 0
            if mtp_options and not device and not replica and mtp_options.get("mtpMode") == "external":
                # The companion can be exactly what tips the weights past the
                # device. Loading the target alone is better than spilling it.
                lean = {key: value for key, value in model.items()
                        if key not in ("mtp", "mtp_shards", "mtp_alternatives")}
                fitting = choose_single_gpu(lean, devices, self.fit_target)
                if fitting:
                    self.record(model_id, device, "mtp-skipped-memory", {
                        "draft": Path(mtp_options["mtpPath"]).name,
                        "draftBytes": sum(Path(item).stat().st_size for item in mtp_options["mtpShards"])})
                    mtp_options, candidates = {}, []
                    model, device = lean, fitting
            if replica:
                # A session can move between both instances only with an identical effective draft configuration.
                parent = self.policies.get(base, {})
                mtp_options = {key: parent[key] for key in mtp_options if key in parent}
                candidates = candidates[:1] if mtp_options else []
            elif device:
                device = self._precheck_single_gpu(model, model_id, device, devices, context_length,
                                                   maximum, mtp_options)
            allow_performance = not replica
            for attempt in range(5 + max(0, len(candidates) - 1)):
                # A failed attempt is retried only while someone still wants the model.
                self._check_requester_gone(cancelled)
                if replica and attempt:
                    held.take((self.locks.MAIN, self.locks.COPY), check)
                    self._require_admission(base)
                if not replica and not (device and returns):
                    # With another context or on both GPUs nothing stays beside the main model.
                    held.take((self.locks.MAIN, self.locks.COPY), check)
                    if self._clear_second_gpu(base + SUBAGENT_SUFFIX, check):
                        devices = gpu_inventory()
                policy, performance = self._load_policy(model, device, context_length, maximum, replica, base,
                                                        mtp_options, allow_performance, forced_policy, devices)
                if attempt == 0:
                    self.sessions.invalidate(model_id)
                self.placements[model_id] = device
                self.policies[model_id] = policy
                self.refresh()
                self.router("v1/models?reload=1")
                logs = [self.state / "llama.stderr.log", self.state / "llama.stdout.log"]
                offsets = {log: log.stat().st_size if log.exists() else 0 for log in logs}
                self.record(model_id, device, "loading")
                self.occupied.pop(model_id, None)
                # The first load has told the nodes apart; an image drawn on the other GPU would mislead a second look.
                nodes_before = linked_adapter_usage() if device and not returns else {}
                self.router("models/load", {"model": model_id})
                if replica:
                    # Reading the weights changes nothing for the main model, which works on meanwhile.
                    held.keep((self.locks.COPY,))
                started = time.monotonic()
                # No fixed wall-clock limit for local weights: a slow drive keeps the load alive while it reads.
                watch = ModelLoadWatch(model, self.load_progress)
                while not watch.exceeded():
                    self._check_model_load_stopped()
                    if cancelled is not None and cancelled():
                        try:
                            self.router("models/unload", {"model": model_id})
                        except (OSError, ValueError):
                            pass
                        self.record(model_id, device, "cancelled", "The requesting run is gone; the load was stopped.")
                        raise PreparationCancelledError("Native model loading cancelled: the requesting run is gone")
                    item = next(item for item in self.router("v1/models")["data"] if item["id"] == model_id)
                    status = item.get("status", {})
                    if status.get("value") in ("loaded", "sleeping") and not status.get("failed"):
                        nodes_after = linked_adapter_usage() if nodes_before else {}
                        node = learn_linked_node(device, nodes_before, nodes_after, devices) if nodes_after else None
                        if node:
                            # A linked adapter shows this load only on its own node.
                            self.allocations[model_id] = nodes_after[node] - nodes_before[node]
                        else:
                            after = next((item for item in gpu_inventory() if item["device"] == device), None)
                            before = next((item for item in devices if item["device"] == device), None)
                            if after and before and before["free"] > after["free"]:
                                self.allocations[model_id] = before["free"] - after["free"]
                            if not device:
                                now = {item["device"]: item["free"] for item in gpu_inventory()}
                                self.occupied[model_id] = [item["device"] for item in devices if item["free"]
                                                           - now.get(item["device"], 0) >= LINKED_NODE_MINIMUM_GROWTH]
                        self.record(model_id, device, "loaded", {"occupied": self.occupied[model_id]}
                                    if model_id in self.occupied else None)
                        if performance:
                            self.record(model_id, device, "moe-performance-loaded", {
                                "expertCacheBudgetMiB": policy.get("moeCacheMiB", 0),
                                "batchSize": policy["batchSize"], "ubatchSize": policy["ubatchSize"],
                                "promptLookup": policy.get("promptLookup", False)})
                        if policy.get("mtpMode"):
                            self.record(model_id, device, "mtp-applied",
                                        {"mode": policy["mtpMode"],
                                         "draft": Path(policy["mtpPath"]).name if policy.get("mtpPath") else None,
                                         "draftTokens": mtp_draft_tokens()})
                        result = {"success": True, "device": device, "fallback": attempt > 0}
                        if not replica:
                            result["subagent"] = self._preload_copy(base)
                        return result
                    if status.get("failed") or status.get("value") == "failed":
                        break
                    if replica and status.get("value") == "unloaded" and time.monotonic() - started > 2:
                        raise PreparationCancelledError("The subagent copy was unloaded for another model")
                    time.sleep(0.25)
                else:
                    try:
                        self.router("models/unload", {"model": model_id})
                    finally:
                        self.record(model_id, device, "timeout")
                    raise TimeoutError("Native model load made no progress within its time limit")
                failure = ""
                for log, offset in offsets.items():
                    if log.exists():
                        with log.open("rb") as stream:
                            stream.seek(offset)
                            failure += stream.read(2 * 1024 * 1024).decode("utf-8", errors="replace")
                memory_failure = re.search(r"out of memory|cudaMalloc.*failed|failed to allocate|unable to allocate|CUDA error.*memory", failure, re.I)
                self.record(model_id, device, "failed", failure[-4000:])
                if performance:
                    # Retry the same model, context and draft with ordinary
                    # placement settings before considering a draft fallback.
                    allow_performance = False
                    self.record(model_id, device, "moe-performance-fallback", {
                        "reason": "allocation" if memory_failure else "load-failed"})
                    continue
                if mtp_options:
                    # A second companion may load where this one could not, so
                    # walk the ordered list before giving up on speculation and
                    # before downgrading the placement or reading the model error.
                    following = (mtp_load_options(model, candidates[candidate_index + 1], binary=self.binary)
                                 if candidate_index + 1 < len(candidates) else {})
                    if following:
                        skipped = Path(mtp_options["mtpPath"]).name
                        candidate_index += 1
                        mtp_options = following
                        forced_policy = None
                        self.record(model_id, device, "mtp-avoided",
                                    {"rejected": skipped, "next": Path(following["mtpPath"]).name})
                        continue
                    forced_policy = {key: value for key, value in policy.items() if key not in mtp_options}
                    mtp_options = {}
                    self.record(model_id, device, "mtp-fallback", {"reason": "draft-load-failed"})
                    continue
                if replica:
                    self.agent_failures[base] = "subagent.vram_allocation_failed" if memory_failure else "subagent.runtime_load_failed"
                    raise RuntimeError(self.agent_failures[base])
                unsupported_tensor = re.search(r"(?:LLAMA_)?SPLIT_MODE_TENSOR[^\n]*(?:not implemented|not supported|requires)|"
                                               r"tensor (?:parallelism|split mode)[^\n]*(?:not implemented|not supported)", failure, re.I)
                if policy["split"] == "tensor" and (memory_failure or unsupported_tensor):
                    # The failed child has exited. Retry exactly once in layer
                    # mode, retaining the full explicit context and GPU layers.
                    forced_policy = dict(policy, split="layer", contextPolicy="profile-fallback-full-context",
                                         fallbackReason="allocation" if memory_failure else "unsupported-tensor")
                    forced_policy.pop("allReduce", None)
                    self.record(model_id, device, "profile-fallback", {"reason": forced_policy["fallbackReason"],
                                                                      "context": forced_policy["context"]})
                    device = None
                    continue
                if not device or not memory_failure:
                    raise RuntimeError("Native model load failed; see gpu-placement.jsonl and llama.stderr.log")
                # A failed router child has already exited, releasing its CUDA
                # allocations. Reloading the changed preset joins that child.
                device = None
                forced_policy = None
            raise RuntimeError("GPU load attempts exhausted")

    def _has_context(self, model_id, context_length):
        """Whether the loaded instance was started with this context limit."""
        props = self.router("props?model=" + urllib.parse.quote(model_id, safe=""))
        actual_context = props.get("default_generation_settings", {}).get("n_ctx", 0)
        # llama may pad n_ctx to an attention block (258000 -> 258048).
        # Repeated turns must retain the same allocation and KV prefix.
        return self.policies.get(model_id, {}).get("context") == context_length and actual_context >= context_length

    def _reuse_loaded(self, model_id, context_length, check):
        """The answer for an instance that is already loaded as requested, or None when something has to change.

        Every model turn asks for its load. This path changes nothing and therefore holds only the lock
        of its own instance: the main agent does not wait for a subagent's prefill on GPU1.
        """
        base = model_id.removesuffix(SUBAGENT_SUFFIX)
        replica = base != model_id
        with self.locks.instance(model_id, check):
            self._check_model_load_stopped()
            active = [item for item in self.router("v1/models")["data"]
                      if item.get("status", {}).get("value") in ("loaded", "loading", "sleeping")]
            status = next((item["status"] for item in active if item["id"] == model_id), {})
            if (status.get("value") not in ("loaded", "sleeping") or status.get("failed")
                    or any(item["id"] not in (base, base + SUBAGENT_SUFFIX) for item in active)):
                return None
            model = next((item for item in discover_models(self.root) if item["id"] == base), None)
            if model is None:
                return None
            if context_length is not None and (type(context_length) is not int
                    or not 2048 <= context_length <= model["context"]
                    or not replica and not self._has_context(model_id, context_length)):
                return None
            result = {"success": True, "reused": True}
            if not replica:
                result["subagent"] = self._copy_state(base)
            return result

    def _clear_second_gpu(self, copy, check):
        """Waits for a drawing there and unloads the copy, which comes back with its main model. False if it was clear."""
        busy = self.image_gpu is not None
        while self.image_gpu is not None:
            check()
            time.sleep(0.25)
        if copy not in self._active():
            return busy
        while any(slot.get("is_processing") for slot in self.sessions._slots(copy)):
            check()
            time.sleep(0.25)
        self.sessions.save(copy, None)
        self._unload_and_wait([copy], "The subagent copy is still unloading")
        return True

    def _require_admission(self, base):
        availability = self._secondary_agent_status(base)
        if not availability["allowed"]:
            raise CopyNotAdmittedError(availability["reason"])

    def _returns_to_gpu0(self, model_id, context_length):
        """Whether this main model last ran with this context on GPU0 alone, so that it goes back there."""
        policy = self.policies.get(model_id, {})
        return (context_length is not None and policy.get("context") == context_length and policy.get("split") == "none"
                and bool(self.placements.get(model_id)))

    @contextmanager
    def _load_lock(self, model_id, context_length, check):
        """Both locks: a load changes presets and placements. A main model that returns to GPU0 beside its loaded copy (an
        image had taken its place) leaves the copy's lock free, so the subagent works on meanwhile."""
        if not model_id.endswith(SUBAGENT_SUFFIX):
            with self.locks.instance(model_id, check) as held:
                active = self._active() if self._returns_to_gpu0(model_id, context_length) else {}
                if list(active) == [model_id + SUBAGENT_SUFFIX] \
                        and active[model_id + SUBAGENT_SUFFIX]["status"]["value"] != "loading":
                    yield held
                    return
        with self.locks.exclusive(check) as held:
            yield held

    @staticmethod
    def _check_requester_gone(cancelled):
        if cancelled is not None and cancelled():
            raise PreparationCancelledError("Native model loading cancelled: the requesting run is gone")

    def _check_model_load_stopped(self):
        # The explicit supervisor stop waits for this lock before checkpointing
        # its models. Release it promptly even if a NAS load is still in flight.
        if (Path(self.state) / "stop.requested").exists():
            raise PreparationCancelledError("Native model loading cancelled by the owning runtime stop")


def start_gpu_control(manager, host, port):
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path != "/runtime":
                self.send_json({"error": "Unknown native runtime resource"}, 404)
                return
            # Already resolved at startup. Status/setting refreshes must never
            # enumerate or reopen a NAS tree on their request thread.
            self.send_json({"modelRoot": str(manager.model_root), "discoveryRoot": str(manager.root)})

        def send_json(self, result, status=200):
            encoded = json.dumps(result).encode()
            try:
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(encoded)))
                self.end_headers()
                self.wfile.write(encoded)
            except (BrokenPipeError, ConnectionResetError):
                pass

        def client_disconnected(self):
            try:
                readable, _, _ = select.select([self.connection], [], [], 0)
                return bool(readable) and not self.connection.recv(1, socket.MSG_PEEK)
            except (OSError, ValueError):
                return True

        def stream_prefill(self, body):
            # HTTP/1.0 closes after the final line. Flush each measurement so it
            # reaches the gateway while the native completion is still active.
            self.send_response(200)
            self.send_header("Content-Type", "application/x-ndjson")
            self.end_headers()

            def write(result):
                try:
                    self.wfile.write(json.dumps(result).encode() + b"\n")
                    self.wfile.flush()
                except OSError as error:
                    raise PreparationCancelledError("Native prefill client disconnected") from error

            try:
                result = manager.session_prefill(body["model"], body.get("sessionKey"), body.get("requestBody"),
                    self.client_disconnected, lambda progress: write(dict(prompt_progress=progress)),
                    body.get("promptTokens"))
                write(result)
            except PreparationCancelledError:
                pass

        def stream_image(self, body, kind):
            # One line per step and one final line; the drawing stops as soon as the caller closes the request.
            self.send_response(200)
            self.send_header("Content-Type", "application/x-ndjson")
            self.end_headers()

            def write(result):
                try:
                    self.wfile.write(json.dumps(result).encode() + b"\n")
                    self.wfile.flush()
                except OSError as error:
                    raise ImageCancelled("image.cancelled") from error

            def hand_over(order, number, seed, data):
                if kind == "image":
                    write(dict(image=dict(order=order, number=number, seed=seed, data=base64.b64encode(data).decode("ascii"))))
                    return
                # A video has hundreds of megabytes: its length first, then its bytes line by line.
                write(dict(video=dict(order=order, seed=seed, length=len(data))))
                for start in range(0, len(data), 3 * 2**18):
                    write(dict(data=base64.b64encode(data[start:start + 3 * 2**18]).decode("ascii")))

            try:
                try:
                    manager.image_generate(
                        body, lambda value: write(dict(progress=value)), self.client_disconnected, hand_over,
                        lambda order, message: write(dict(failed=dict(order=order, message=message))), kind)
                    write(dict(finished=True))
                except ImageCancelled:
                    raise
                except Exception as error:
                    write(dict(error=str(error)))
            except ImageCancelled:
                pass

        def do_POST(self):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                if self.path not in ("/models/load", "/sessions/prepare", "/sessions/save", "/sessions/delete", "/sessions/prefill", "/sessions/barrier",
                                     "/sessions/reset-epoch", "/sessions/external", "/sessions/discard", "/placement/plan",
                                     "/agents/status", "/agents/prepare", "/images/models",
                                     "/images/plan", "/images/generate", "/videos/plan", "/videos/generate") or not 0 < length <= (
                                         32 * 1024**2 if self.path in ("/sessions/prefill", "/agents/prepare")
                                         # An image or video order carries its source pictures.
                                         else 256 * 1024**2 if self.path in ("/images/generate", "/videos/generate")
                                         else 1024**2 if self.path == "/sessions/delete" else 8192):
                    raise ValueError("Invalid GPU control request")
                body = json.loads(self.rfile.read(length))
                if self.path == "/sessions/prefill" and body.get("streamProgress") is True:
                    if not isinstance(body.get("model"), str):
                        raise ValueError("Invalid prefill model")
                    self.stream_prefill(body)
                    return
                if self.path in ("/images/generate", "/videos/generate"):
                    self.stream_image(body, "image" if self.path.startswith("/images/") else "video")
                    return
                if self.path.startswith("/sessions/"):
                    if self.path == "/sessions/prepare":
                        result = manager.session_prepare(body["model"], body.get("sessionKey"),
                            body.get("sessionId"), body.get("parentSessionId"))
                    elif self.path == "/sessions/save":
                        result = manager.session_save(body["model"], body.get("sessionKey"), body.get("promptTokens"),
                            body.get("force", True), body.get("newTokens"))
                    elif self.path == "/sessions/prefill":
                        result = manager.session_prefill(body["model"], body.get("sessionKey"), body.get("requestBody"), self.client_disconnected)
                    elif self.path == "/sessions/barrier":
                        result = manager.session_barrier(body["model"])
                    elif self.path == "/sessions/external":
                        result = manager.session_external(body["model"])
                    elif self.path == "/sessions/discard":
                        result = manager.session_discard(body["model"], body.get("sessionKey"))
                    elif self.path == "/sessions/reset-epoch":
                        result = manager.session_reset_epoch(body["epoch"])
                    else:
                        result = manager.session_delete(body.get("sessionIds", []), body.get("sessionKeys", []))
                elif self.path == "/agents/status":
                    result = manager.agent_status(body["model"], body.get("contextLength"))
                elif self.path == "/images/models":
                    result = manager.image_models()
                elif self.path in ("/images/plan", "/videos/plan"):
                    result = manager.image_plan(body.get("model"), body.get("instance"),
                                                "image" if self.path.startswith("/images/") else "video")
                elif self.path == "/placement/plan":
                    result = manager.placement_plan(body["model"], body.get("contextLength"))
                elif self.path == "/agents/prepare":
                    result = manager.agent_prepare(body["model"], body.get("childSessionCacheKey"),
                        body.get("childSessionId"), body.get("parentSessionId"),
                        body.get("prefixKey"), body.get("prefixRequest"), self.client_disconnected,
                        body.get("instanceId"), body.get("contextLength"))
                else:
                    result = manager.load(body["model"], body.get("contextLength"), self.client_disconnected)
                status = 200
            except Exception as error:
                result, status = {"error": str(error)}, 500
            self.send_json(result, status)
        def log_message(self, *_):
            pass
    server = ThreadingHTTPServer((host, port), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


def runtime_environment(source, state_directory):
    environment = dict(source, HF_HUB_OFFLINE="1", LLAMA_CACHE=str(state_directory / "cache"))
    # A parent shell's fixed context would bypass the model-maximum fitting policy.
    # No unrelated user environment or process is changed.
    for key in ("LLAMA_ARG_CTX_SIZE", "LLAMA_ARG_KV_UNIFIED_PER_SLOT", "LLAMA_ARG_FIT_CTX",
                "LLAMA_ARG_N_PREDICT", "LLAMA_ARG_THINK_BUDGET", "LLAMA_ARG_REASONING_EFFORT",
                "LLAMA_ARG_REASONING", "LLAMA_ARG_CHAT_TEMPLATE_KWARGS", "LLAMA_ARG_DEVICE", "LLAMA_ARG_SPLIT_MODE",
                "LLAMA_ARG_MAIN_GPU", "LLAMA_ARG_TENSOR_SPLIT", "LLAMA_ARG_N_GPU_LAYERS", "LLAMA_ARG_FIT",
                "LLAMA_ARG_FIT_TARGET", "LLAMA_ARG_MOE_CACHE_MIB", "CUDA_VISIBLE_DEVICES"):
        environment.pop(key, None)
    environment["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID"
    return environment


def runtime_command(binary, preset, host, port, fit_target, gpu_layers):
    # The installed native build crashed in llama.dll after an idle sleep/wake
    # while input_tokens was reusing pre-wake model pointers. Disable that path;
    # the manager still unloads the owned model on actual workload/model switches.
    return [str(binary), "--host", host, "--port", str(port),
            "--models-preset", str(preset), "--models-max", "2", "--no-models-autoload",
            "--jinja", "--no-webui", "--sleep-idle-seconds", "-1"]


def main():
    parser = argparse.ArgumentParser(description="Native Missum llama.cpp supervisor for all model roles")
    parser.add_argument("--model-root", required=True)
    parser.add_argument("--binary")
    parser.add_argument("--state-directory")
    parser.add_argument("--list-models", action="store_true", help="Print the read-only catalog and exit without starting a process")
    parser.add_argument("--port", type=int, default=8081)
    parser.add_argument("--host", default="0.0.0.0")
    parser.add_argument("--fit-target", default="2048")
    parser.add_argument("--gpu-layers", default="auto")
    args = parser.parse_args()
    try:
        root = Path(args.model_root).expanduser().resolve(strict=True)
        resolve_model_catalog_root(root)
    except OSError as error:
        parser.error(f"AI model directory is unavailable: {args.model_root}. Check the folder, NAS connection and access permissions. {error}")
    if args.list_models:
        print(json.dumps(discover_models(root), default=str))
        return 0
    if not args.binary or not args.state_directory:
        parser.error("--binary and --state-directory are required when starting the native runtime")
    binary = Path(args.binary).resolve(strict=True)
    state_directory = Path(args.state_directory).resolve()
    state_directory.mkdir(parents=True, exist_ok=True)
    preset = state_directory / "models.ini"
    stop_file = state_directory / "stop.requested"
    stop_file.unlink(missing_ok=True)
    gpu_manager = GpuLoadManager(root, preset, state_directory, args.port, args.fit_target, args.gpu_layers, binary=binary)
    gpu_manager.refresh()
    control = start_gpu_control(gpu_manager, args.host, args.port + 1)
    stopped = threading.Event()

    def refresh():
        while not stopped.wait(10):
            try:
                gpu_manager.prepare_projectors()
                refresh_catalog(gpu_manager, preset)
            except OSError as error:
                print(f"Native catalog refresh failed: {error}", file=sys.stderr, flush=True)

    threading.Thread(target=refresh, daemon=True).start()
    command = runtime_command(binary, preset, args.host, args.port, args.fit_target, args.gpu_layers)
    environment = gpu_manager.configure_router_environment(os.environ)
    # Windows venv launchers can lose inherited redirected handles. Give the
    # actual native process explicit persistent log handles instead.
    runtime_stdout = (state_directory / "llama.stdout.log").open("a", encoding="utf-8")
    runtime_stderr = (state_directory / "llama.stderr.log").open("a", encoding="utf-8")
    runtime_stderr.write("Native Missum model command: " + json.dumps(command) + "\n")
    runtime_stderr.flush()
    process = subprocess.Popen(command, cwd=binary.parent, env=environment,
                               creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
                               stdout=runtime_stdout, stderr=runtime_stderr)
    job = create_windows_job(process)
    if job:
        gpu_manager.load_progress = lambda: job_load_progress(job)
    (state_directory / "runtime.json").write_text(json.dumps({"supervisorPid": os.getpid(), "serverPid": process.pid,
        "binary": str(binary), "modelRoot": str(root), "port": args.port, "contextPolicy": "max-fit",
        "fitTargetMiB": args.fit_target, "gpuLayers": args.gpu_layers,
        "reasoningPolicy": "model-highest", "reasoningBudget": -1, "sleepIdleSeconds": -1}), encoding="utf-8")

    def stop(*_):
        stopped.set()
        if process.poll() is None:
            gpu_manager.save_sessions(process.terminate)

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    try:
        while process.poll() is None:
            if stop_file.exists():
                stop()
            stopped.wait(0.25)
        return process.wait()
    finally:
        stopped.set()
        control.shutdown()
        control.server_close()
        if job:
            job[0].CloseHandle(job[1])
        runtime_stdout.close()
        runtime_stderr.close()


if __name__ == "__main__":
    raise SystemExit(main())
