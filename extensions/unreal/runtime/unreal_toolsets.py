# SPDX-License-Identifier: MIT
"""Epics Editor-Toolsets (ToolsetRegistry, UE 5.8+) über den gesicherten Missum-Kanal.

UE 5.8 bringt mit den experimentellen Plugins ToolsetRegistry, EditorToolset und weiteren
Toolset-Plugins hunderte KI-aufrufbare Editorwerkzeuge mit (Blueprints, Materialien, Meshes,
Datentabellen, Szene, Logs, Tests, Viewport-Aufnahmen). Epic stellt sie für Claude Code über
einen eigenen MCP-Server auf localhost:8000 bereit, der keine Anmeldung kennt. Missum nutzt
diesen Server nicht: die Registry ist aus Python erreichbar (execute_tool,
get_all_toolset_json_schemas), also laufen die Aufrufe über denselben tokengesicherten Kanal,
dieselbe Vorgangskennung und dieselbe Editor-Transaktion wie alle anderen Missum-Werkzeuge.

Drei Kommandos nach dem Vorbild von Epics Meta-Werkzeugen: toolset.list, toolset.describe,
toolset.call. Werkzeuge, die die Sperren von unreal.python umgehen oder das Projekt nach außen
öffnen würden, sind gesperrt. Bilder in Ergebnissen (Base64-PNG) landen als Datei im
Missum-Aufnahmeordner statt im Modellkontext.
"""

import ast
import base64
import hashlib
import json
import os
import time
import uuid

import unreal

import unreal_graph as graphs
import unreal_ops as ops


SCHEMA_TTL_SECONDS = 60.0
ASYNC_TIMEOUT_SECONDS = 600.0
MAX_VALUE_CHARS = 200000
MAX_STRING_CHARS = 40000

# Ganze Toolsets, die Missum nicht anbietet, mit dem Grund für die Antwort.
DENIED_TOOLSETS = {
    "ProgrammaticToolset": "führt beliebiges Python ohne die Sperrliste aus; dafür gibt es unreal.python",
    "MCPClientToolset": "verbindet den Editor mit fremden MCP-Servern",
    "PluginToolset": "schaltet Engine-Plugins des Projekts um",
    # Neu in UE 5.9 und dort ohne eigene Grenzen:
    "ShellToolset": "startet beliebige Prozesse und Shell-Befehle außerhalb von Missums Freigaben",
    "FileSystemToolset": "liest, schreibt und löscht Dateien außerhalb des Arbeitsbereichs und lädt aus dem Netz; "
                         "dafür gibt es Missums Dateiwerkzeuge",
}
# Einzelne Werkzeuge mit derselben Begründung.
# Konsolenvariablen sind kein Fall dafür: unreal.python erreicht sie ohnehin, und Einstellungen wie
# r.ScreenPercentage gehören zur normalen Arbeit im Editor.
DENIED_TOOLS = {
    ("PythonScriptingTools", "execute_python"): "führt beliebiges Python ohne die Sperrliste aus; dafür gibt es unreal.python",
    ("EditorAppToolset", "ExitEditor"): "beendet den Editor an Missum vorbei; Missum schließt ihn selbst",
}
# Diese Werkzeuge arbeiten mit Knotenkennungen in englischen Kategorien ("Development|PrintString");
# sie laufen deshalb für die Dauer des Aufrufs mit englischer Editorsprache.
ENGLISH_NODE_TOOLS = {
    "create_node", "find_node_types", "find_node_categories", "get_node_type_pins", "read_graph_dsl",
    "write_graph_dsl", "get_graph_dsl_docs", "get_node_infos", "find_nodes", "get_connected_subgraph",
}
LISTED_KEYS = ("name", "version", "description", "tools")
EDITOR_APP_TOOLSET = "EditorToolset.EditorAppToolset"

_CACHE = {"schemas": None, "loadedAt": 0.0}


def registry():
    library = getattr(unreal, "ToolsetRegistry", None)
    if library is None:
        return None
    try:
        return library if library.is_available() else None
    except BaseException:
        return None


def availability():
    """Kurzer Befund für Status und Quittung."""
    library = registry()
    if library is None:
        return {"available": False,
                "reason": "ToolsetRegistry ist nicht geladen (UE 5.8+ mit -EnablePlugins=ToolsetRegistry,EditorToolset)."}
    try:
        names = [short_name(item["name"]) for item in schemas()]
    except BaseException as error:
        return {"available": False, "reason": f"Schemas nicht lesbar: {type(error).__name__}: {error}"}
    # Blocked toolsets are listed once, under denied, so the model is never offered them.
    usable = [name for name in names if name not in DENIED_TOOLSETS]
    return {"available": True, "toolsets": usable, "denied": sorted(DENIED_TOOLSETS)}


def _require():
    library = registry()
    if library is None:
        raise ops.OpsError("unreal.toolsets_unavailable",
                           "Epics Toolsets sind in diesem Editor nicht geladen. Sie gibt es ab UE 5.8; Missum "
                           "startet den Editor dann mit -EnablePlugins=ToolsetRegistry,EditorToolset.")
    return library


def schemas(refresh=False):
    now = time.monotonic()
    if refresh or _CACHE["schemas"] is None or now - _CACHE["loadedAt"] > SCHEMA_TTL_SECONDS:
        raw = _require().get_all_toolset_json_schemas()
        parsed = json.loads(raw)
        if not isinstance(parsed, list):
            raise ops.OpsError("unreal.toolsets_schema_invalid", "Die Registry lieferte keine Toolset-Liste.")
        _CACHE["schemas"] = parsed
        _CACHE["loadedAt"] = now
    return _CACHE["schemas"]


def short_name(name):
    return str(name).rsplit(".", 1)[-1]


def clean(value):
    """Die Registry liefert verschachtelte Schemateile teils als Python-Literal ("'object'")."""
    if isinstance(value, dict):
        return {key: clean(item) for key, item in value.items()}
    if isinstance(value, list):
        return [clean(item) for item in value]
    if isinstance(value, str):
        stripped = value.strip()
        if stripped in ("None", "True", "False") or (len(stripped) >= 2 and stripped[0] in "'\"[{("
                                                       and stripped[-1] in "'\"]})"):
            try:
                return clean(ast.literal_eval(stripped))
            except (ValueError, SyntaxError, MemoryError, RecursionError):
                return value
    return value


def first_sentence(text, limit=240):
    collapsed = " ".join(str(text or "").split())
    for marker in (". ", ".\n"):
        index = collapsed.find(marker)
        if 0 < index < limit:
            return collapsed[:index + 1]
    return collapsed[:limit]


def find_toolset(name):
    wanted = str(name or "").strip()
    if not wanted:
        raise ops.OpsError("unreal.toolset_required", "Es fehlt toolset. toolset.list nennt die Namen.")
    entries = schemas()
    for entry in entries:
        if entry["name"] == wanted:
            return entry
    matches = [entry for entry in entries if short_name(entry["name"]).lower() == wanted.lower()]
    if len(matches) == 1:
        return matches[0]
    names = ", ".join(short_name(entry["name"]) for entry in entries)
    raise ops.OpsError("unreal.toolset_missing", f"Das Toolset {wanted} ist nicht geladen. Toolsets: {names}.")


def denial(toolset_name, tool_name=""):
    short = short_name(toolset_name)
    if short in DENIED_TOOLSETS:
        return DENIED_TOOLSETS[short]
    return DENIED_TOOLS.get((short, tool_name))


def find_tool(entry, tool):
    wanted = str(tool or "").strip()
    if not wanted:
        raise ops.OpsError("unreal.toolset_tool_required", "Es fehlt tool. toolset.describe nennt die Werkzeuge.")
    for item in entry.get("tools", []):
        if item["name"] == wanted or short_name(item["name"]) == wanted:
            return item
    for item in entry.get("tools", []):
        if short_name(item["name"]).lower() == wanted.lower():
            return item
    names = ", ".join(short_name(item["name"]) for item in entry.get("tools", []))
    raise ops.OpsError("unreal.toolset_tool_missing",
                       f"{short_name(entry['name'])} hat kein Werkzeug {wanted}. Werkzeuge: {names}.")


def _type_label(schema):
    if not isinstance(schema, dict):
        return "?"
    title = schema.get("title")
    kind = schema.get("type", "")
    properties = schema.get("properties")
    if isinstance(properties, dict) and list(properties) == ["refPath"]:
        return f"Objektpfad({str(title or '').rsplit('.', 1)[-1] or 'Object'})"
    if kind == "array":
        return f"Liste[{_type_label(schema.get('items'))}]"
    if kind == "object" and isinstance(properties, dict):
        inner = ", ".join(properties)[:80]
        return f"{title or 'Objekt'}{{{inner}}}"
    if "enum" in schema:
        return "|".join(str(item) for item in schema["enum"])[:80]
    return str(kind or title or "?")


def signature(tool):
    schema = clean(tool.get("inputSchema") or {})
    required = set(schema.get("required") or [])
    parts = []
    for key, value in (schema.get("properties") or {}).items():
        optional = "" if key in required else "?"
        parts.append(f"{key}{optional}: {_type_label(value)}")
    return f"{short_name(tool['name'])}({', '.join(parts)})"


@ops.operation("toolset.list", "Listet Epics geladene Editor-Toolsets (UE 5.8+) mit Kurzbeschreibung.")
def op_toolset_list(arguments, context):
    entries = schemas(refresh=ops.flag(arguments, "refresh", False))
    listed = []
    for entry in entries:
        item = {"toolset": short_name(entry["name"]), "description": first_sentence(entry.get("description")),
                "toolCount": len(entry.get("tools", []))}
        reason = denial(entry["name"])
        if reason:
            item["blocked"] = reason
        listed.append(item)
    return {"toolsets": listed, "count": len(listed),
            "nextStep": "toolset.describe mit toolset nennt die Werkzeuge; mit tool zusätzlich das volle Schema.",
            "operationId": ops.text(arguments, "operationId")}


@ops.operation("toolset.describe", "Werkzeuge eines Toolsets als kompakte Signaturen, mit tool das volle Schema.")
def op_toolset_describe(arguments, context):
    entry = find_toolset(ops.text(arguments, "toolset"))
    result = {"toolset": short_name(entry["name"]), "description": " ".join(str(entry.get("description", "")).split())}
    reason = denial(entry["name"])
    if reason:
        result["blocked"] = reason
    tool_name = ops.text(arguments, "tool")
    if tool_name:
        tool = find_tool(entry, tool_name)
        result["tool"] = {
            "name": short_name(tool["name"]),
            "description": str(tool.get("description", "")).strip(),
            "inputSchema": clean(tool.get("inputSchema") or {}),
            "outputSchema": clean(tool.get("outputSchema") or {}),
        }
        tool_reason = denial(entry["name"], short_name(tool["name"]))
        if tool_reason:
            result["tool"]["blocked"] = tool_reason
    else:
        query = ops.text(arguments, "query").lower()
        tools = []
        for tool in entry.get("tools", []):
            line = {"signature": signature(tool), "description": first_sentence(tool.get("description"), 200)}
            if query and query not in (line["signature"] + line["description"]).lower():
                continue
            tools.append(line)
        result["tools"] = sorted(tools, key=lambda item: item["signature"])
        result["nextStep"] = ("toolset.call mit toolset, tool und arguments. Objekte als Pfad angeben, z. B. "
                              "\"/Game/Blueprints/BP_Tuer.BP_Tuer\" oder \"/Game/Blueprints/BP_Tuer.BP_Tuer:EventGraph\".")
    result["operationId"] = ops.text(arguments, "operationId")
    return result


def _fill_optional(tool, arguments):
    """Die Registry verlangt jeden Parameter ohne Standardwert. Fehlende optionale Teile werden null."""
    schema = clean(tool.get("inputSchema") or {})
    required = set(schema.get("required") or [])
    filled = dict(arguments)
    for key, value in (schema.get("properties") or {}).items():
        if key in filled or key in required:
            continue
        if isinstance(value, dict) and "default" in value:
            continue
        filled[key] = None
    missing = [key for key in required if key not in filled]
    if missing:
        lists = [key for key in missing if (schema.get("properties") or {}).get(key, {}).get("type") == "array"]
        hint = f" Listen dürfen leer sein: {', '.join(lists)}: []." if lists else ""
        raise ops.OpsError("unreal.toolset_arguments_missing",
                           f"{short_name(tool['name'])} braucht {', '.join(missing)}. Schema: {signature(tool)}.{hint}")
    return filled


def _is_complete(result):
    flag_value = getattr(result, "is_complete", False)
    try:
        return bool(flag_value() if callable(flag_value) else flag_value)
    except BaseException:
        return False


def _save_images(value, context, operation_id, saved):
    """Ersetzt Base64-Bilder durch Dateien im Missum-Aufnahmeordner."""
    if isinstance(value, dict):
        data = value.get("data")
        mime = str(value.get("mimeType") or "")
        if isinstance(data, str) and mime.startswith("image/") and len(data) > 64:
            root = ops.capture_root(context)
            if not root:
                return {"mimeType": mime, "omitted": "Bild nicht gespeichert: kein Aufnahmeordner"}
            raw = base64.b64decode(data)
            extension = ".png" if mime.endswith("png") else ".jpg" if "jpeg" in mime else ".bin"
            os.makedirs(root, exist_ok=True)
            path = os.path.join(root, f"toolset-{operation_id[:16]}-{len(saved) + 1}{extension}")
            with open(path, "wb") as stream:
                stream.write(raw)
            entry = {"imagePath": path, "mimeType": mime, "bytes": len(raw),
                     "sha256": hashlib.sha256(raw).hexdigest()}
            saved.append(entry)
            return entry
        return {key: _save_images(item, context, operation_id, saved) for key, item in value.items()}
    if isinstance(value, list):
        return [_save_images(item, context, operation_id, saved) for item in value]
    if isinstance(value, str) and len(value) > MAX_STRING_CHARS:
        return value[:MAX_STRING_CHARS] + f"… (gekürzt, {len(value)} Zeichen)"
    return value


def _finish(record, result, context):
    error = ""
    try:
        error = str(result.error or "")
    except BaseException:
        error = ""
    if error:
        record.update({"state": "failed", "errorCode": "unreal.toolset_call_failed", "errorMessage": error[:4000]})
        return record
    raw = ""
    try:
        raw = str(result.value or "")
    except BaseException:
        raw = ""
    try:
        parsed = json.loads(raw) if raw else None
    except ValueError:
        parsed = raw
    if isinstance(parsed, dict) and list(parsed) == ["returnValue"]:
        parsed = parsed["returnValue"]
    images = []
    value = _save_images(parsed, context, record["operationId"], images)
    text_form = json.dumps(value, ensure_ascii=False, default=str)
    if len(text_form) > MAX_VALUE_CHARS:
        value = text_form[:MAX_VALUE_CHARS] + "… (gekürzt)"
    record.update({"state": "completed", "value": value})
    if images:
        record["images"] = images
        record["vision"] = ("Bilder mit image.input (imagePath) laden und mit media.analyze prüfen. "
                            "Für eine quittierte Sichtprüfung nach Änderungen gilt unreal.view.capture.")
    return record


@ops.operation("toolset.call", "Ruft ein Werkzeug aus Epics Editor-Toolsets auf; Ergebnis, Fehler und Bilder kommen zurück.")
def op_toolset_call(arguments, context):
    library = _require()
    entry = find_toolset(ops.text(arguments, "toolset"))
    tool = find_tool(entry, ops.text(arguments, "tool"))
    tool_short = short_name(tool["name"])
    reason = denial(entry["name"], tool_short)
    if reason:
        raise ops.OpsError("unreal.toolset_blocked", f"{short_name(entry['name'])}.{tool_short} ist in Missum gesperrt: {reason}.")
    call_arguments = arguments.get("arguments")
    if isinstance(call_arguments, str):
        try:
            call_arguments = json.loads(call_arguments) if call_arguments.strip() else {}
        except ValueError as error:
            raise ops.OpsError("unreal.toolset_arguments_invalid", f"arguments ist kein JSON-Objekt: {error}")
    if call_arguments is None:
        call_arguments = {}
    if not isinstance(call_arguments, dict):
        raise ops.OpsError("unreal.toolset_arguments_invalid", "arguments muss ein Objekt sein.")
    payload = json.dumps(_fill_optional(tool, call_arguments), ensure_ascii=False)
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    record = {"state": "pending", "operationId": operation_id, "toolset": short_name(entry["name"]),
              "tool": tool_short, "startedAt": time.monotonic()}
    english = short_name(entry["name"]) == "BlueprintTools" and tool_short in ENGLISH_NODE_TOOLS
    description = f"Missum {short_name(entry['name'])}.{tool_short}"[:120]
    with unreal.ScopedEditorTransaction(description):
        if english:
            with graphs.english_node_names():
                result = library.execute_tool(entry["name"], tool_short, payload)
        else:
            result = library.execute_tool(entry["name"], tool_short, payload)
    if english:
        record["nodeLanguage"] = "en (für diesen Aufruf)"
    if result is None:
        raise ops.OpsError("unreal.toolset_call_failed", "Die Registry lieferte kein Ergebnis.")
    if _is_complete(result):
        return _public(_finish(record, result, context))
    record["_result"] = result
    context.setdefault("operations", {})[operation_id] = record
    return _public(record)


def _public(record):
    return {key: value for key, value in record.items() if not key.startswith("_") and key != "startedAt"}


def advance_toolset_calls(context):
    """Rückt asynchrone Toolset-Ergebnisse weiter; läuft in jeder Pump-Runde."""
    for record in list((context.get("operations") or {}).values()):
        if record.get("state") != "pending" or "_result" not in record:
            continue
        result = record["_result"]
        if _is_complete(result):
            _finish(record, result, context)
            record.pop("_result", None)
        elif time.monotonic() - record.get("startedAt", 0.0) > ASYNC_TIMEOUT_SECONDS:
            record.pop("_result", None)
            record.update({"state": "failed", "errorCode": "unreal.toolset_timeout",
                           "errorMessage": f"Das Werkzeug lieferte nach {int(ASYNC_TIMEOUT_SECONDS)} s kein Ergebnis."})


ops.TICK_HANDLERS["toolsets"] = advance_toolset_calls


def editor_tool(tool, payload=None):
    """Ruft ein sofort antwortendes Werkzeug aus EditorAppToolset: (True, Rückgabewert) oder (False, None),
    wenn Toolset oder Werkzeug in diesem Editor fehlen. Ein Fehler des Werkzeugs wird zur Ausnahme."""
    library = registry()
    if library is None:
        return False, None
    try:
        find_tool(find_toolset(EDITOR_APP_TOOLSET), tool)
    except ops.OpsError:
        return False, None
    result = library.execute_tool(EDITOR_APP_TOOLSET, tool, json.dumps(payload or {}))
    if result is None or not _is_complete(result):
        return False, None
    if str(result.error or ""):
        raise RuntimeError(str(result.error))
    try:
        return True, json.loads(str(result.value or "{}")).get("returnValue")
    except ValueError:
        return True, None


def capture_editor_image():
    """Epics CaptureEditorImage: alle sichtbaren Editorfenster als ein PNG oder None ohne Toolset."""
    available, image = editor_tool("CaptureEditorImage")
    if not available or not isinstance(image, dict):
        return None
    raw = base64.b64decode(image.get("data") or "")
    if not raw.startswith(b"\x89PNG\r\n\x1a\n"):
        raise RuntimeError("CaptureEditorImage lieferte kein PNG.")
    return raw


SCENE_CAPTURE_TOOLSET = "SceneCaptureToolset.SceneCaptureToolset"


def has_tool(toolset, tool):
    try:
        find_tool(find_toolset(toolset), tool)
        return True
    except BaseException:
        return False


def tool_parameters(toolset, tool):
    """Parameternamen eines Werkzeugs laut Schema; leer, wenn es fehlt."""
    try:
        item = find_tool(find_toolset(toolset), tool)
    except BaseException:
        return set()
    return set(((item.get("inputSchema") or {}).get("properties") or {}).keys())


def viewport_capture_route():
    """Wo die Viewport-Aufnahme liegt: UE 5.8 EditorAppToolset.CaptureViewport, ab UE 5.9
    SceneCaptureToolset.CaptureEditorViewport. (Toolset, Werkzeug) oder None."""
    if registry() is None:
        return None
    if has_tool(EDITOR_APP_TOOLSET, "CaptureViewport"):
        return EDITOR_APP_TOOLSET, "CaptureViewport"
    if has_tool(SCENE_CAPTURE_TOOLSET, "CaptureEditorViewport"):
        return SCENE_CAPTURE_TOOLSET, "CaptureEditorViewport"
    return None


def camera_transform_payload(position, rotation):
    """Argumente für SetCameraTransform: UE 5.8 nimmt transform, UE 5.9 translation und rotation."""
    place = {"x": position[0], "y": position[1], "z": position[2]}
    facing = {"pitch": rotation[0], "yaw": rotation[1], "roll": rotation[2] if len(rotation) > 2 else 0.0}
    if "translation" in tool_parameters(EDITOR_APP_TOOLSET, "SetCameraTransform"):
        return {"translation": place, "rotation": facing}
    return {"transform": {"location": place, "rotation": facing, "scale": {"x": 1.0, "y": 1.0, "z": 1.0}}}


def _png_result(result, tool):
    if result is None or not _is_complete(result):
        return None
    if str(result.error or ""):
        raise RuntimeError(str(result.error))
    data = json.loads(str(result.value or "{}")).get("returnValue") or {}
    image = data.get("image") or {}
    raw = base64.b64decode(image.get("data") or "")
    if not raw.startswith(b"\x89PNG\r\n\x1a\n"):
        warnings = "; ".join(str(item) for item in (data.get("warnings") or [])[:3])
        raise RuntimeError(f"{tool} lieferte kein PNG." + (f" {warnings}" if warnings else ""))
    meta = {key: value for key, value in data.items() if key != "image"}
    # UE 5.9 legt die Kamera unter metadata.camera ab; die Aufnahme liest sie wie in UE 5.8.
    camera = (data.get("metadata") or {}).get("camera") or {}
    if camera:
        meta.setdefault("cameraLocation", camera.get("location"))
        meta.setdefault("cameraRotation", camera.get("rotation"))
        meta.setdefault("cameraFOV", camera.get("fOV"))
    return raw, meta


def capture_viewport(capture_transform=None, annotate=False):
    """Epics Viewport-Aufnahme: PNG-Bytes und Kamerametadaten oder None, wenn das Toolset fehlt.
    capture_transform: {location, rotation, scale} (wird für UE 5.9 umbenannt)."""
    library = registry()
    route = viewport_capture_route()
    if library is None or route is None:
        return None
    toolset, tool = route
    annotations = None
    if annotate:
        annotations = {"gridSpacing": 500.0, "gridExtent": 5000.0, "gridHeight": 0.0,
                       "maxLabelDistance": 20000.0, "classFilter": None, "maxLabels": 24}
    if capture_transform is not None and tool == "CaptureEditorViewport":
        capture_transform = {"translation": capture_transform.get("location"), "rotation": capture_transform.get("rotation"),
                             "scale3D": capture_transform.get("scale") or {"x": 1.0, "y": 1.0, "z": 1.0}}
    payload = {"captureTransform": capture_transform, "annotations": annotations, "bShowUI": False}
    return _png_result(library.execute_tool(toolset, tool, json.dumps(payload)), tool)


def capture_game_viewport(max_resolution=1920):
    """UE 5.9: Spielbild samt UMG/Slate aus dem laufenden PIE; None ohne SceneCaptureToolset."""
    library = registry()
    if library is None or not has_tool(SCENE_CAPTURE_TOOLSET, "CaptureGameViewport"):
        return None
    world = ops.playing_world()
    if world is None:
        return None
    payload = {"world": {"refPath": world.get_path_name()}, "maxResolution": int(max_resolution)}
    result = library.execute_tool(SCENE_CAPTURE_TOOLSET, "CaptureGameViewport", json.dumps(payload))
    return _png_result(result, "CaptureGameViewport")


# ---------------------------------------------------------------------------
# Interner Aufruf für Missums eigene Werkzeuge (Projekt, Fab, PCG, Oberfläche)
# ---------------------------------------------------------------------------

def parse_value(result):
    """Rückgabewert eines fertigen Registry-Ergebnisses als Python-Wert; JSON in Texten wird mitgelesen."""
    error = ""
    try:
        error = str(result.error or "")
    except BaseException:
        error = ""
    if error:
        raise ops.OpsError("unreal.toolset_call_failed", error[:4000])
    raw = ""
    try:
        raw = str(result.value or "")
    except BaseException:
        raw = ""
    try:
        value = json.loads(raw) if raw else None
    except ValueError:
        return raw
    if isinstance(value, dict) and list(value) == ["returnValue"]:
        value = value["returnValue"]
    if isinstance(value, str) and value[:1] in ("{", "["):
        try:
            value = json.loads(value)
        except ValueError:
            pass
    return value


def start(toolset, tool, arguments=None):
    """Startet ein Werkzeug ohne die Sperrliste (nur für Missums eigene, geprüfte Abläufe).
    Liefert das Registry-Ergebnis; fertig ist es, wenn is_complete(result) wahr ist."""
    library = _require()
    entry = find_toolset(toolset)
    item = find_tool(entry, tool)
    payload = json.dumps(_fill_optional(item, dict(arguments or {})), ensure_ascii=False)
    result = library.execute_tool(entry["name"], short_name(item["name"]), payload)
    if result is None:
        raise ops.OpsError("unreal.toolset_call_failed", f"{tool}: die Registry lieferte kein Ergebnis.")
    return result


def is_complete(result):
    return _is_complete(result)


def call_now(toolset, tool, arguments=None):
    """Ein sofort antwortendes Werkzeug; ein asynchrones meldet unreal.toolset_pending."""
    result = start(toolset, tool, arguments)
    if not _is_complete(result):
        raise ops.OpsError("unreal.toolset_pending", f"{tool} antwortet asynchron; über einen Ablauf aufrufen.")
    return parse_value(result)


def has_toolset(name):
    try:
        find_toolset(name)
        return True
    except ops.OpsError:
        return False
    except BaseException:
        return False
