# SPDX-License-Identifier: MIT
"""Die Editoroberfläche bedienen wie ein Mensch, aber ohne echte Maus und ohne Fensterfokus.

UE 5.8 bringt mit SlateInspectorToolset eine Playwright-artige Steuerung der Slate-Oberfläche mit:
Barrierefreiheitsbaum mit Kennungen (refs), Klick, Tippen, Tasten, Auswahl in Klapplisten, Ziehen
und Bildschirmfotos einzelner Fenster. Die Ereignisse gehen direkt an Slate. Der Editor darf dabei im
Hintergrund liegen, und die echte Maus des Nutzers bleibt frei.

Drei Kommandos für das Modell (editor.snapshot, editor.act, editor.look) und ein kleines
Ablaufwerk für Missums eigene Bedienfolgen (etwa "Neue Landschaft aus Höhenkarte"): eine
Generatorfunktion gibt Wartezeiten zurück und wird in jeder Pump-Runde weitergeschoben, weil
Slate seine Bäume erst zwischen zwei Bildern aktualisiert.
"""

import base64
import hashlib
import json
import os
import re
import time
import uuid

import unreal

import unreal_ops as ops
import unreal_toolsets as toolsets


SLATE = "SlateInspectorToolset.SlateInspectorToolset"
OBSERVE_DEPTH = 90
OBSERVER_IDLE_SECONDS = 240.0
JOB_TIMEOUT_SECONDS = 300.0
MAX_ELEMENTS = 160

# Rollen, mit denen man etwas tun kann. Bilder, Teiler und Rollbereiche sind nur Gerüst.
ACTIONABLE = {"button", "checkbox", "combobox", "textbox", "tab", "menu", "menuitem", "listitem", "treeitem",
              "link", "slider", "spinbox", "radio", "row", "cell"}
SKELETON = {"image", "splitter", "scrollable"}

_LINE = re.compile(r"^( *)([A-Za-z]+)(.*)$")
_LABEL = re.compile(r'\s*"((?:[^"\\]|\\.)*)"')
_BRACKETS = re.compile(r"\[([^\[\]]*)\]")
_POSITION = re.compile(r"pos=(-?\d+),(-?\d+)\s+size=(\d+),(\d+)")


def available():
    library = toolsets.registry()
    if library is None:
        return False
    try:
        toolsets.find_toolset(SLATE)
        return True
    except ops.OpsError:
        return False


def require():
    if not available():
        raise ops.OpsError("unreal.ui_unavailable",
                           "Die Editoroberfläche ist nicht steuerbar: SlateInspectorToolset fehlt (UE 5.8+). Missum "
                           "schaltet es beim Editorstart ein; einen älter gestarteten Editor über unreal.connect neu öffnen.")


def call(tool, payload=None):
    """Ruft ein Slate-Werkzeug sofort auf und gibt dessen Rückgabewert zurück; ein Fehler wird zur OpsError."""
    library = toolsets.registry()
    if library is None:
        raise ops.OpsError("unreal.ui_unavailable", "ToolsetRegistry ist nicht geladen.")
    # Die Werkzeuge erwarten camelCase (ref, maxDepth, textGone); unbekannte Schlüssel ignorieren sie still,
    # ein Screenshot mit "Ref" kam deshalb leer zurück.
    payload = {key[:1].lower() + key[1:]: value for key, value in (payload or {}).items()}
    # UE 5.9 bündelt die Zusätze von Click, Hover und Drag (Taste, Doppelklick, Zusatztasten) in "params"
    # und weist unbekannte Schlüssel ab; UE 5.8 nimmt sie auf oberster Ebene.
    known = toolsets.tool_parameters(SLATE, tool)
    if "params" in known:
        extras = {key: payload.pop(key) for key in list(payload) if key not in known}
        if "doubleClick" in extras:
            extras["bDoubleClick"] = extras.pop("doubleClick")
        if extras:
            payload["params"] = extras
    result = library.execute_tool(SLATE, tool, json.dumps(payload, ensure_ascii=False))
    if result is None:
        raise ops.OpsError("unreal.ui_failed", f"{tool} lieferte kein Ergebnis.")
    error = str(getattr(result, "error", "") or "")
    if error:
        raise ops.OpsError("unreal.ui_failed", f"{tool}: {error[:600]}")
    raw = str(getattr(result, "value", "") or "")
    try:
        parsed = json.loads(raw) if raw else None
    except ValueError:
        return raw
    if isinstance(parsed, dict) and "returnValue" in parsed:
        return parsed["returnValue"]
    return parsed


# ---------------------------------------------------------------------------
# Baum lesen
# ---------------------------------------------------------------------------

def clean_label(label):
    if label is None:
        return ""
    text = label.replace("\\r\\n", "\n").replace("\\n", "\n").replace('\\"', '"')
    return " | ".join(part.strip() for part in text.split("\n") if part.strip() and part.strip() != "…")


def parse(snapshot):
    """Wandelt Epics Textbaum in Knoten: role, label, name, ref, Lage, Flags, Fenster, Eltern."""
    nodes = []
    stack = []
    window = None
    for raw in (snapshot or "").splitlines():
        match = _LINE.match(raw)
        if not match:
            continue
        depth = len(match.group(1)) // 2
        role = match.group(2).lower()
        rest = match.group(3)
        label = None
        found = _LABEL.match(rest)
        if found:
            label = found.group(1)
            rest = rest[found.end():]
        node = {"role": role, "label": clean_label(label), "depth": depth, "ref": "", "flags": [],
                "x": 0, "y": 0, "w": 0, "h": 0, "parent": "", "texts": []}
        for part in _BRACKETS.findall(rest):
            part = part.strip()
            if part.startswith("ref="):
                node["ref"] = part[4:]
            elif part.startswith("pos="):
                position = _POSITION.match(part)
                if position:
                    node["x"], node["y"], node["w"], node["h"] = (int(value) for value in position.groups())
            elif part.startswith("src="):
                continue
            else:
                node["flags"].extend(flag.strip() for flag in part.split(",") if flag.strip())
        while stack and stack[-1]["depth"] >= depth:
            stack.pop()
        if role == "window" and depth == 0:
            window = {"title": node["label"], "ref": node["ref"], "index": sum(1 for item in nodes if item["role"] == "window" and item["depth"] == 0)}
        node["parent"] = stack[-1]["ref"] if stack else ""
        node["window"] = window["title"] if window else ""
        node["windowRef"] = window["ref"] if window else ""
        node["windowIndex"] = window["index"] if window else -1
        if role == "text" and node["label"]:
            for ancestor in stack[-3:]:
                ancestor["texts"].append(node["label"])
        stack.append(node)
        nodes.append(node)
    for node in nodes:
        node["name"] = node["label"] or " ".join(dict.fromkeys(node["texts"]))[:120]
        node["visible"] = node["w"] > 0 and node["h"] > 0
        node["disabled"] = "disabled" in node["flags"]
    return nodes


def ensure_observer(context):
    """Hält einen tiefen Beobachter auf allen Fenstern; True, wenn er gerade erst angelegt wurde."""
    state = context.setdefault("ui", {})
    state["usedAt"] = time.monotonic()
    if state.get("observer"):
        return False
    state["observer"] = str(call("Observe", {"Ref": "", "MaxDepth": OBSERVE_DEPTH}) or "")
    state["observedAt"] = time.monotonic()
    return True


def snapshot(context, ref="", depth=OBSERVE_DEPTH):
    ensure_observer(context)
    return parse(str(call("Snapshot", {"Ref": ref or "", "MaxDepth": int(depth)}) or ""))


def windows():
    raw = call("Windows", {"Action": "list"})
    try:
        items = json.loads(raw) if isinstance(raw, str) else raw
    except ValueError:
        items = []
    return [{"index": item.get("index"), "title": item.get("title") or ""} for item in (items or []) if isinstance(item, dict)]


def close_menus(context, baseline):
    """Generator: schließt Menüfenster, die seit baseline (Anzahl Fenster) offen geblieben sind.

    Ein offenes Slate-Menü drosselt die Engine (FSlateThrottleManager): die Editorwelt tickt dann nicht,
    PCG erzeugt nichts und Landschaften aktualisieren sich nicht. Fortschrittsfenster bleiben unberührt.
    """
    for _ in range(3):
        extra = [item for item in windows()[baseline:] if not item["title"]]
        if not extra:
            return
        labels = " ".join(node["label"] for node in snapshot(context) if node["role"] == "window")
        if "ausgeführt" in labels.lower() and len(extra) <= 1:
            return
        call("PressKey", {"Key": "Escape"})
        yield 0.3


DRAWER_TOGGLES = ("inhalts-schublade", "content drawer")
DRAWER_CONTENT = ("importieren", "import")


def close_content_drawer(context):
    """Schließt die Inhalts-Schublade, wenn sie offen über dem Viewport liegt.

    Unreal öffnet sie nach Importen (Sync auf die neuen Assets) und lässt sie offen; im Spielbild
    verdeckte sie dann das untere Drittel. Gibt True zurück, wenn geschlossen wurde.
    """
    nodes = snapshot(context)
    open_drawer = any(node["visible"] and node["role"] == "button" and _norm(node["name"]) in DRAWER_CONTENT
                      for node in nodes)
    toggle = next((node for node in nodes if node["visible"] and node["role"] == "button"
                   and _norm(node["name"]) in DRAWER_TOGGLES), None)
    if not open_drawer or toggle is None:
        return False
    try:
        click(toggle)
    except ops.OpsError:
        return False
    return True


def _norm(value):
    return re.sub(r"\s+", " ", str(value or "")).strip().lower()


def find(nodes, target, role=None, window=None, include_hidden=False, include_disabled=False):
    """Bestes Element zu einer Beschriftung. target darf eine Liste gleichwertiger Wörter sein (de/en)."""
    names = [target] if isinstance(target, str) else list(target or [])
    wanted = [_norm(name) for name in names if _norm(name)]
    roles = {role} if isinstance(role, str) else set(role or [])
    best, best_score = None, 0
    for order, node in enumerate(nodes):
        if roles and node["role"] not in roles:
            continue
        if window is not None and not _window_matches(node, window):
            continue
        if not include_hidden and not node["visible"]:
            continue
        if not include_disabled and node["disabled"]:
            continue
        label = _norm(node["label"])
        name = _norm(node["name"])
        score = 0
        for item in wanted:
            for candidate, weight in ((label, 1.0), (name, 0.9)):
                if not candidate:
                    continue
                if candidate == item:
                    score = max(score, 30 * weight)
                elif candidate.split(" | ")[0] == item:
                    score = max(score, 24 * weight)
                elif candidate.startswith(item):
                    score = max(score, 16 * weight)
                elif item in candidate:
                    score = max(score, 8 * weight)
        if score <= 0:
            continue
        if node["role"] in ACTIONABLE:
            score += 4
        if node["visible"]:
            score += 2
        if score > best_score:
            best, best_score = node, score
    return best


def _window_matches(node, window):
    if isinstance(window, int):
        return node.get("windowIndex") == window
    wanted = _norm(window)
    return not wanted or wanted in _norm(node.get("window"))


def by_ref(nodes, ref):
    for node in nodes:
        if node["ref"] == ref:
            return node
    return None


def following(nodes, anchor, role, limit=12):
    """Das nächste Element einer Rolle nach einem Anker in Lesereihenfolge (Eingabefeld hinter seiner Beschriftung)."""
    seen = False
    count = 0
    for node in nodes:
        if node is anchor:
            seen = True
            continue
        if not seen:
            continue
        count += 1
        if node["role"] == role and node["visible"]:
            return node
        if count > limit * 6:
            break
    return None


def describe(node):
    """Eine kurze Zeile je Element, so wie das Modell sie liest."""
    text = f'{node["ref"]} {node["role"]}'
    if node["name"]:
        text += f' "{node["name"][:80]}"'
    flags = [flag for flag in node["flags"] if flag in ("checked", "unchecked", "disabled", "selected", "expanded", "collapsed", "focused")]
    if flags:
        text += " [" + ", ".join(flags) + "]"
    if not node["visible"]:
        text += " (verdeckt)"
    return text


def element(node):
    return {"ref": node["ref"], "role": node["role"], "name": node["name"][:120],
            "flags": [flag for flag in node["flags"] if flag in ("checked", "unchecked", "disabled", "selected")],
            "visible": node["visible"], "center": [node["x"] + node["w"] // 2, node["y"] + node["h"] // 2],
            "window": node["window"]}


# ---------------------------------------------------------------------------
# Handeln
# ---------------------------------------------------------------------------

KEY_ALIASES = {"enter": "Enter", "return": "Enter", "esc": "Escape", "escape": "Escape", "tab": "Tab",
               "delete": "Delete", "entf": "Delete", "backspace": "BackSpace", "space": "SpaceBar", "leertaste": "SpaceBar",
               "up": "Up", "down": "Down", "left": "Left", "right": "Right", "pageup": "PageUp", "pagedown": "PageDown",
               "home": "Home", "end": "End", "strg": "Ctrl", "control": "Ctrl", "umschalt": "Shift"}


def key_name(value):
    parts = [part.strip() for part in str(value or "").replace(" ", "").split("+") if part.strip()]
    return "+".join(KEY_ALIASES.get(part.lower(), part if len(part) > 1 else part.upper()) for part in parts)


def modifiers(value):
    names = value if isinstance(value, (list, tuple)) else [part for part in str(value or "").replace(" ", "").split("+") if part]
    lowered = {str(name).lower() for name in names}
    return {"bShift": bool(lowered & {"shift", "umschalt"}), "bCtrl": bool(lowered & {"ctrl", "control", "strg"}),
            "bAlt": bool(lowered & {"alt"}), "bCmd": bool(lowered & {"cmd", "win", "meta"})}


# Vom Widget-Modul gesetzt: löst einen Spiel-Button anhand seiner Beschriftung aus.
GAME_PRESS = {}


def click(node, button="left", double=False, mods=None):
    if not node["visible"]:
        raise ops.OpsError("unreal.ui_hidden",
                           f'{node["ref"]} ("{node["name"][:60]}") ist nicht sichtbar: eingeklappt, verdeckt oder aus dem '
                           "Bild gescrollt. Übergeordnete Gruppe aufklappen oder die Ansicht verkleinern.")
    payload = {"Ref": node["ref"], "Button": button, "DoubleClick": bool(double)}
    if mods:
        payload["Modifiers"] = mods
    if not call("Click", payload):
        raise ops.OpsError("unreal.ui_failed", f'Klick auf {node["ref"]} wurde nicht angenommen.')


def type_into(node, text, submit=False):
    if not call("Type", {"Ref": node["ref"], "Text": str(text), "Submit": bool(submit)}):
        raise ops.OpsError("unreal.ui_failed", f'Eingabe in {node["ref"]} wurde nicht angenommen.')


# ---------------------------------------------------------------------------
# Ablaufwerk für mehrstufige Bedienfolgen
# ---------------------------------------------------------------------------

def start_job(context, operation_id, generator, meta=None):
    """Legt einen Bedienablauf an. Der Generator gibt Wartezeiten in Sekunden zurück und am Ende das Ergebnis."""
    record = dict(meta or {})
    record.update({"state": "pending", "operationId": operation_id, "_job": generator, "_wake": 0.0,
                   "_deadline": time.monotonic() + float(record.pop("timeout", JOB_TIMEOUT_SECONDS))})
    context.setdefault("operations", {})[operation_id] = record
    _advance(record)
    return {key: value for key, value in record.items() if not key.startswith("_")}


def _advance(record):
    now = time.monotonic()
    if record.get("state") != "pending" or "_job" not in record or now < record.get("_wake", 0.0):
        return
    if now > record["_deadline"]:
        record.pop("_job", None)
        record.update({"state": "failed", "errorCode": record.get("_timeoutCode", "unreal.ui_timeout"),
                       "errorMessage": record.get("stage", "") + ": " + record.get(
                           "_timeoutMessage", "Die Oberfläche reagierte nicht rechtzeitig.")})
        return
    try:
        wait = next(record["_job"])
        record["_wake"] = now + max(0.0, float(wait or 0.0))
    except StopIteration as done:
        record.pop("_job", None)
        record["state"] = "completed"
        if isinstance(done.value, dict):
            record.update(done.value)
        else:
            record["result"] = done.value
    except ops.OpsError as error:
        record.pop("_job", None)
        record.update({"state": "failed", "errorCode": error.code, "errorMessage": error.message})
    except BaseException as error:  # noqa: BLE001 - jeder Fehler beendet nur diesen Ablauf
        record.pop("_job", None)
        record.update({"state": "failed", "errorCode": "unreal.ui_failed",
                       "errorMessage": f"{record.get('stage', '')}: {type(error).__name__}: {error}"[:1500]})


def advance_jobs(context):
    for record in list((context.get("operations") or {}).values()):
        if "_job" in record:
            ops.stay_awake(context, 1.5)
            _advance(record)
    state = context.get("ui") or {}
    if state.get("observer") and time.monotonic() - state.get("usedAt", 0.0) > OBSERVER_IDLE_SECONDS:
        try:
            call("Unobserve", {"Identifier": state["observer"]})
        except BaseException:
            pass
        state.pop("observer", None)


ops.TICK_HANDLERS["ui"] = advance_jobs


def wait_for(context, record, stage, predicate, timeout=20.0, step=0.25):
    """Generatorhilfe: wartet, bis predicate(nodes) etwas Wahres liefert, und gibt es zurück."""
    record["stage"] = stage
    deadline = time.monotonic() + timeout
    while True:
        nodes = snapshot(context)
        found = predicate(nodes)
        if found:
            return found
        if time.monotonic() > deadline:
            raise ops.OpsError("unreal.ui_timeout", f"{stage}: nicht erschienen.")
        yield step


# ---------------------------------------------------------------------------
# Kommandos für das Modell
# ---------------------------------------------------------------------------

def _filtered(nodes, arguments):
    query = _norm(ops.text(arguments, "query"))
    within = ops.text(arguments, "within") or ops.text(arguments, "ref")
    window = arguments.get("window")
    include_text = ops.flag(arguments, "texts", False)
    include_hidden = ops.flag(arguments, "hidden", False)
    limit = int(ops.number(arguments, "limit", 80) or 80)
    limit = max(1, min(limit, MAX_ELEMENTS))
    inside = None
    if within:
        refs = {within}
        for node in nodes:
            if node["parent"] in refs:
                refs.add(node["ref"])
        inside = refs
    shown, skipped = [], 0
    for node in nodes:
        if inside is not None and node["ref"] not in inside:
            continue
        if window not in (None, "") and not _window_matches(node, window):
            continue
        if node["role"] in SKELETON:
            continue
        if node["role"] == "text" and not include_text:
            continue
        if node["role"] == "generic" and not node["label"]:
            continue
        if not node["visible"] and not include_hidden:
            continue
        if node["role"] not in ACTIONABLE and node["role"] not in ("text", "generic", "window"):
            continue
        if query and query not in _norm(node["name"]) and query not in _norm(node["label"]):
            continue
        if len(shown) >= limit:
            skipped += 1
            continue
        shown.append(node)
    return shown, skipped


@ops.operation("editor.snapshot", "Liest die Editoroberfläche als Liste bedienbarer Elemente mit Kennung (ref).")
def op_editor_snapshot(arguments, context):
    require()
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    fresh = ensure_observer(context)

    def job():
        if fresh:
            yield 0.35
        nodes = snapshot(context)
        shown, skipped = _filtered(nodes, arguments)
        result = {
            "windows": windows(),
            "elements": [describe(node) for node in shown],
            "count": len(shown),
            "more": skipped,
            "hint": ("Mit unreal.ui operation=act handeln: ref aus elements, action click|double|right|type|key|"
                     "select|hover|drag. Elemente mit (verdeckt) sind eingeklappt oder aus dem Bild gescrollt."),
        }
        if skipped:
            result["hint"] += f" {skipped} weitere Elemente: query, window oder within eingrenzen."
        return result

    return start_job(context, operation_id, job(), {"command": "editor.snapshot"})


ACTIONS = ("click", "double", "right", "type", "key", "select", "hover", "drag", "window", "wait")


@ops.operation("editor.act", "Bedient die Editoroberfläche: klicken, tippen, Tasten, Auswahl, Ziehen, Fenster.")
def op_editor_act(arguments, context):
    require()
    action = ops.text(arguments, "action", "click").lower().strip() or "click"
    if action not in ACTIONS:
        raise ops.OpsError("unreal.ui_action_unknown", f"action ist eine von: {', '.join(ACTIONS)}.")
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    settle = max(0.1, min(float(ops.number(arguments, "settle", 0.4) or 0.4), 5.0))
    record = {"command": "editor.act", "action": action}

    def target(nodes, key="ref", label_key="target"):
        ref = ops.text(arguments, key)
        if ref:
            node = by_ref(nodes, ref)
            if node is None:
                raise ops.OpsError("unreal.ui_ref_unknown",
                                   f"{ref} ist nicht (mehr) im Baum. Mit operation=snapshot neu lesen; refs bleiben nur, "
                                   "solange das Element existiert.")
            return node
        label = arguments.get(label_key)
        if not label:
            raise ops.OpsError("unreal.ui_target_missing", "ref oder target (sichtbare Beschriftung) angeben.")
        node = find(nodes, label, role=arguments.get("role") or None, window=arguments.get("window"))
        if node is None:
            raise ops.OpsError("unreal.ui_target_unknown",
                               f'Kein sichtbares Element "{label}". Mit operation=snapshot und query nachsehen.')
        return node

    def job():
        if ensure_observer(context):
            yield 0.35
        nodes = snapshot(context)
        before = {node["ref"] for node in nodes if node["role"] == "window" and node["depth"] == 0}
        acted = None
        if action == "window":
            verb = ops.text(arguments, "verb", "select").lower()
            index = int(ops.number(arguments, "index", -1) if ops.number(arguments, "index") is not None else -1)
            if index < 0:
                title = _norm(ops.text(arguments, "target"))
                for item in windows():
                    if title and title in _norm(item["title"]):
                        index = item["index"]
                        break
            if index < 0:
                raise ops.OpsError("unreal.ui_target_unknown", "Fenster per index oder target (Titel) angeben.")
            call("Windows", {"Action": "close" if verb == "close" else "select", "Index": index})
            acted = {"window": index, "verb": verb}
        elif action == "wait":
            present = ops.text(arguments, "text")
            gone = ops.text(arguments, "gone")
            deadline = time.monotonic() + max(0.5, min(float(ops.number(arguments, "timeout", 10) or 10), 60))
            while not call("WaitFor", {"Text": present, "TextGone": gone}):
                if time.monotonic() > deadline:
                    raise ops.OpsError("unreal.ui_timeout", "Der erwartete Zustand trat nicht ein.")
                yield 0.25
            acted = {"text": present, "gone": gone}
        elif action == "key":
            key = key_name(ops.text(arguments, "key") or ops.text(arguments, "text"))
            if not key:
                raise ops.OpsError("unreal.ui_key_missing", "key angeben, etwa Enter, Escape, Ctrl+S oder Shift+2.")
            if ops.text(arguments, "ref") or arguments.get("target"):
                node = target(nodes)
                click(node)
                yield 0.15
            if not call("PressKey", {"Key": key}):
                raise ops.OpsError("unreal.ui_failed", f"Taste {key} wurde nicht angenommen.")
            acted = {"key": key}
        else:
            node = target(nodes)
            acted = element(node)
            game = GAME_PRESS.get("press") if action == "click" else None
            pressed = None
            if game is not None and node["role"] in ("button", "checkbox") \
                    and node["ref"] not in (context.get("uiPreviewBefore") or {node["ref"]}):
                # Spiel-Widgets (UMG im PIE) reagieren nicht auf Epics synthetische Slate-Klicks; dort löst Missum
                # das Klick-Ereignis des Buttons mit dieser Beschriftung direkt aus.
                pressed = game(node["label"] or node["name"])
            if pressed:
                acted["via"] = "Spiel-Widget: " + pressed["pressed"] + ".OnClicked"
            elif action in ("click", "double", "right"):
                click(node, "right" if action == "right" else "left", action == "double",
                      modifiers(arguments.get("modifiers")) if arguments.get("modifiers") else None)
            elif action == "type":
                type_into(node, ops.text(arguments, "text"), ops.flag(arguments, "submit", False))
            elif action == "select":
                value = ops.text(arguments, "value") or ops.text(arguments, "text")
                if not call("SelectOption", {"Ref": node["ref"], "Value": value}):
                    raise ops.OpsError("unreal.ui_failed", f'Option "{value}" ließ sich nicht wählen.')
            elif action == "hover":
                call("Hover", {"Ref": node["ref"]})
            elif action == "drag":
                drop = target(nodes, "toRef", "to")
                payload = {"StartRef": node["ref"], "EndRef": drop["ref"]}
                if arguments.get("modifiers"):
                    payload["Modifiers"] = modifiers(arguments.get("modifiers"))
                if not call("Drag", payload):
                    raise ops.OpsError("unreal.ui_failed", "Ziehen wurde nicht angenommen.")
                acted["to"] = element(drop)
        yield settle
        nodes_after = snapshot(context)
        opened = [node for node in nodes_after if node["role"] == "window" and node["depth"] == 0
                  and node["ref"] not in before]
        result = {"done": True, "acted": acted, "windows": windows()}
        expect = ops.text(arguments, "expect")
        if expect:
            # WaitFor findet auch eingeklappte Texte; gezählt wird nur, was wirklich sichtbar ist.
            wanted = _norm(expect)
            result["expectSeen"] = any(node["visible"] and node["w"] > 0 and wanted in _norm(node["name"])
                                       for node in nodes_after)
        if opened:
            # Neue Menüs, Klapplisten und Dialoge gleich mitliefern: der nächste Schritt braucht ihre refs.
            refs = {node["ref"] for node in opened}
            popup = [node for node in nodes_after if node["windowRef"] in refs and node["visible"]
                     and (node["role"] in ACTIONABLE or (node["role"] == "generic" and node["label"]))]
            result["opened"] = [node["label"] or "Menü/Popup" for node in opened]
            result["popup"] = [describe(node) for node in popup[:40]]
        return result

    return start_job(context, operation_id, job(), record)


def screenshot_to(output_path, ref=""):
    """Slate-Bildschirmfoto (ganzes Hauptfenster oder ein Element) als PNG an output_path; liefert Bytes und Hash."""
    if not ref:
        # Screenshot braucht eine echte ref; ohne Angabe gilt das größte Fenster (das Hauptfenster).
        tops = [node for node in parse(str(call("Snapshot", {"ref": "", "maxDepth": 1}) or ""))
                if node["role"] == "window" and node["depth"] == 0]
        if tops:
            ref = max(tops, key=lambda node: node["w"] * node["h"])["ref"]
    image = call("Screenshot", {"ref": ref or ""})
    if not isinstance(image, dict) or not image.get("data"):
        raise ops.OpsError("unreal.capture_failed", "Das Bildschirmfoto der Oberfläche blieb leer.")
    raw = base64.b64decode(image["data"])
    if not raw.startswith(b"\x89PNG\r\n\x1a\n"):
        raise ops.OpsError("unreal.capture_failed", "Das Bildschirmfoto ist kein PNG.")
    os.makedirs(os.path.dirname(output_path), exist_ok=True)
    with open(output_path, "wb") as stream:
        stream.write(raw)
    return {"path": output_path, "bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()}


def check_output_path(arguments, context):
    output_path = ops.text(arguments, "outputPath")
    if not output_path or not os.path.isabs(output_path):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel fehlt oder ist kein absoluter Pfad.")
    root = os.path.realpath(ops.capture_root(context) or "").lower()
    if not root or not os.path.realpath(output_path).lower().startswith(root + os.sep):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel liegt nicht im Aufnahmeordner des Projekts.")
    return output_path


@ops.operation("editor.look", "Bildschirmfoto eines Editorfensters oder Elements für die Sichtprüfung der Oberfläche.")
def op_editor_look(arguments, context):
    require()
    output_path = check_output_path(arguments, context)
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    ref = ops.text(arguments, "ref")
    label = arguments.get("target")

    def job():
        if ensure_observer(context):
            yield 0.35
        chosen = ref
        if not chosen and label:
            node = find(snapshot(context), label, role=arguments.get("role") or None)
            if node is None:
                raise ops.OpsError("unreal.ui_target_unknown", f'Kein sichtbares Element "{label}".')
            chosen = node["ref"]
        shot = screenshot_to(output_path, chosen)
        world = ops.current_world()
        return {**shot, "ref": chosen or "", "world": world.get_path_name() if world is not None else "",
                "sightPrompt": ("Bildschirmfoto der Unreal-Editoroberfläche" + (f" (Element {chosen})" if chosen else "")
                                + ". Lies sichtbare Beschriftungen wörtlich ab.")}

    return start_job(context, operation_id, job(), {"command": "editor.look"})
