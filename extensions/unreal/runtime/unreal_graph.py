# SPDX-License-Identifier: MIT
"""Knoten, Pins, Variablentypen, Bauteile und Graph-DSL für Blueprints.

Seit UE 5.8 bringt das Kernmodul BlueprintEditorLibrary die Klasse BlueprintGraphEditor mit:
Knoten anlegen und entfernen, Pins verbinden, Pinwerte setzen, Mitglieds- und lokale
Variablen. Pin-Typen entstehen über get_basic_type_by_name und get_struct_type statt über
die für Python gesperrte Eigenschaft pin_category. Bauteile kommen über das
SubobjectDataSubsystem. Für all das ist kein Plugin nötig.

Die Kennungen aus list_available_nodes tragen lokalisierte Kategorien ("Entwicklung|PrintString"
im deutschen Editor). Deshalb legt dieses Modul Knoten bevorzugt über sprachunabhängige Wege an
(Funktionspfad, Ereignisname, Variable, Makro, Verzweigung) und löst freie Kennungen über den
unveränderlichen letzten Abschnitt auf. Epics Graph-DSL (EditorToolset) erwartet englische
Kategorien; sie läuft deshalb für die Dauer des Aufrufs mit englischer Editorsprache.
"""

import contextlib
import json
import os
import re

import unreal

import unreal_ops as ops


STANDARD_MACROS = "/Engine/EditorBlueprintResources/StandardMacros"
MACRO_OBJECT = "StandardMacros"
MAX_NODES_REPORTED = 160
MAX_TYPES_REPORTED = 60

# Typnamen für Variablen und Funktionsparameter. "float" ist in UE 5 die Kategorie "real".
BASIC_TYPES = {
    "bool": "bool", "boolean": "bool",
    "int": "int", "integer": "int",
    "int64": "int64",
    "float": "real", "double": "real", "real": "real",
    "byte": "byte",
    "string": "string",
    "name": "name",
    "text": "text",
}
STRUCT_TYPES = {
    "vector": "Vector", "rotator": "Rotator", "transform": "Transform",
    "vector2d": "Vector2D", "linearcolor": "LinearColor", "color": "LinearColor",
}
CONTAINERS = ("array", "set", "map")

# Übliche Ereignisnamen ohne das Receive-Präfix der zugrunde liegenden Funktion.
EVENT_ALIASES = {
    "beginplay": "ReceiveBeginPlay",
    "tick": "ReceiveTick",
    "endplay": "ReceiveEndPlay",
    "actorbeginoverlap": "ReceiveActorBeginOverlap",
    "actorendoverlap": "ReceiveActorEndOverlap",
    "hit": "ReceiveHit",
    "destroyed": "ReceiveDestroyed",
    "anydamage": "ReceiveAnyDamage",
    "pointdamage": "ReceivePointDamage",
    "radialdamage": "ReceiveRadialDamage",
    "actoronclicked": "ReceiveActorOnClicked",
    "possessed": "ReceivePossessed",
    "unpossessed": "ReceiveUnpossessed",
}

# Bibliotheken, in denen eine reine Funktionsangabe wie "PrintString" gesucht wird, nachdem
# die eigene Klasse und ihre Elternklasse geprüft sind.
# Feste Klassenpfade: Python nennt KismetSystemLibrary nur "SystemLibrary", der Funktionspfad
# braucht aber den echten Klassennamen.
FUNCTION_LIBRARIES = tuple("/Script/Engine." + name for name in (
    "KismetSystemLibrary", "KismetMathLibrary", "KismetStringLibrary", "KismetTextLibrary",
    "KismetArrayLibrary", "GameplayStatics", "KismetMaterialLibrary", "KismetInputLibrary",
    "KismetRenderingLibrary", "BlueprintMapLibrary", "BlueprintSetLibrary",
))

# Pin-Kurznamen, die Modelle verwenden. Ausgänge zuerst, dann Eingänge.
OUTPUT_PIN_ALIASES = {
    "exec": "then", "out": "then", "next": "then", "true": "then",
    "false": "else", "returnvalue": "ReturnValue", "return": "ReturnValue", "result": "ReturnValue",
    "value": "ReturnValue",
}
INPUT_PIN_ALIASES = {
    "exec": "execute", "in": "execute", "execute": "execute",
    "target": "self", "object": "self",
    "condition": "Condition", "string": "InString", "text": "InString",
}

KINDS = ("event", "customEvent", "call", "get", "set", "branch", "return", "macro", "type", "comment")


def available():
    """True, wenn diese Engine Knoten und Pins über Python freigibt (UE 5.8+)."""
    library = getattr(unreal, "BlueprintEditorLibrary", None)
    return (hasattr(unreal, "BlueprintGraphEditor") and library is not None
            and hasattr(library, "get_basic_type_by_name"))


def _norm(value):
    return "".join(ch for ch in str(value or "").lower() if ch.isalnum())


def _library():
    return unreal.BlueprintEditorLibrary


# ---------------------------------------------------------------------------
# Typen
# ---------------------------------------------------------------------------

def resolve_class(name):
    """Klasse aus "/Script/Engine.Actor", einem Blueprintpfad oder einem Pythonnamen wie "Actor"."""
    raw = str(name or "").strip()
    if not raw:
        raise ops.OpsError("unreal.class_missing", "Es fehlt ein Klassenname.")
    if raw.startswith("/Script/"):
        found = unreal.find_object(None, raw) or unreal.load_object(None, raw)
        if found is not None:
            return found
    elif raw.startswith("/Game/"):
        asset = unreal.EditorAssetLibrary.load_asset(raw.split(".")[0])
        generated = _library().generated_class(asset) if asset is not None else None
        if generated is not None:
            return generated
    else:
        candidates = [raw]
        if len(raw) > 2 and raw[0] in "UA" and raw[1].isupper():
            candidates.append(raw[1:])
        if raw.startswith("Kismet"):
            candidates.append(raw[len("Kismet"):])
        for candidate in candidates:
            value = getattr(unreal, candidate, None)
            if isinstance(value, type) and hasattr(value, "static_class"):
                return value.static_class()
    raise ops.OpsError("unreal.class_missing",
                       f"Die Klasse {raw} ist unbekannt. unreal.blueprint operation=classes (query) findet verfügbare Klassen.")


def _bare_class(raw):
    if not raw or not raw[0].isalpha() or not raw.replace("_", "").isalnum():
        return None
    try:
        return resolve_class(raw)
    except ops.OpsError:
        return None


def pin_type(kind, container="", key_kind="string"):
    """Pin-Typ für Variablen und Parameter ohne die für Python gesperrte Eigenschaft pin_category."""
    library = _library()
    raw = str(kind or "float").strip()
    low = raw.lower()
    if low in BASIC_TYPES:
        result = library.get_basic_type_by_name(BASIC_TYPES[low])
    elif low in STRUCT_TYPES:
        result = library.get_struct_type(getattr(unreal, STRUCT_TYPES[low]).static_struct())
    elif low.startswith(("object:", "class:")) or raw.startswith(("/Script/", "/Game/")):
        prefix, separator, target = raw.partition(":") if not raw.startswith("/") else ("object", ":", raw)
        resolved = resolve_class(target if separator else raw)
        result = (library.get_class_reference_type(resolved) if prefix.lower() == "class"
                  else library.get_object_reference_type(resolved))
    elif _bare_class(raw) is not None:
        # Ein bloßer Klassenname (Actor, PointLight, StaticMeshActor) meint eine Objektreferenz.
        result = library.get_object_reference_type(_bare_class(raw))
    else:
        raise ops.OpsError(
            "unreal.variable_type_unsupported",
            "Typen sind bool, int, int64, float, byte, string, name, text, vector, rotator, transform, "
            "vector2d, linearcolor sowie object:<Klasse> und class:<Klasse> (z. B. object:/Script/Engine.Actor).")
    container = str(container or "").lower()
    if container == "array":
        return library.get_array_type(result)
    if container == "set":
        return library.get_set_type(result)
    if container == "map":
        return library.get_map_type(pin_type(key_kind), result)
    if container:
        raise ops.OpsError("unreal.variable_container_unknown", "container ist array, set oder map.")
    return result


def type_label(kind, container=""):
    return f"{container}<{kind}>" if container else str(kind)


# ---------------------------------------------------------------------------
# Graphen, Knoten und Pins
# ---------------------------------------------------------------------------

def find_graph(blueprint, name):
    library = _library()
    wanted = str(name or "").strip()
    if not wanted or _norm(wanted) in ("eventgraph", "ereignisgraph", "event"):
        graph = library.find_event_graph(blueprint)
        if graph is not None:
            return graph
    graph = library.find_graph(blueprint, wanted) if wanted else None
    if graph is not None:
        return graph
    for candidate in library.list_graphs(blueprint) or []:
        if _norm(candidate.get_name()) == _norm(wanted):
            return candidate
    names = ", ".join(ops._names(library.list_graph_names, blueprint))
    raise ops.OpsError("unreal.graph_missing", f"Der Graph {wanted or 'EventGraph'} fehlt. Vorhandene Graphen: {names}.")


def graph_editor(graph):
    editor = unreal.BlueprintGraphEditor.get_graph_editor(graph)
    if editor is None:
        raise ops.OpsError("unreal.graph_editor_missing", f"Für den Graphen {graph.get_name()} gibt es keinen Grapheditor.")
    return editor


def nodes_of(editor):
    try:
        return list(editor.list_all_nodes() or [])
    except BaseException:
        return []


def node_title(node):
    for reader in (lambda: node.get_node_title(), lambda: _library().get_node_title(node)):
        try:
            title = str(reader())
            if title:
                return title.replace("\n", " ").strip()
        except BaseException:
            continue
    return node.get_name()


def pins_of(node):
    try:
        return list(node.list_all_pins() or [])
    except BaseException:
        try:
            return list(_library().list_all_pins(node) or [])
        except BaseException:
            return []


def is_input(pin):
    try:
        return pin.get_pin_direction() == unreal.EdGraphPinDirection.EGPD_INPUT
    except BaseException:
        return "INPUT" in str(pin.get_pin_direction()).upper()


def pin_name(pin):
    return str(pin.get_pin_name())


def pin_report(pin):
    entry = {"name": pin_name(pin), "direction": "in" if is_input(pin) else "out"}
    try:
        entry["type"] = str(pin.get_pin_type_display_string())
    except BaseException:
        pass
    if entry["direction"] == "in":
        try:
            value = str(pin.get_pin_value())
            if value:
                entry["value"] = value
        except BaseException:
            pass
    links = []
    try:
        for other in pin.list_connected_pins() or []:
            links.append(f"{other.get_owning_node().get_name()}.{pin_name(other)}")
    except BaseException:
        pass
    if links:
        entry["links"] = links
    return entry


def node_position(node):
    for reader in (lambda: node.get_node_pos(), lambda: _library().get_node_pos(node)):
        try:
            point = reader()
            return {"x": int(point.x), "y": int(point.y)}
        except BaseException:
            continue
    return None


def node_report(node, with_pins=True):
    entry = {"id": node.get_name(), "title": node_title(node), "class": node.get_class().get_name()}
    position = node_position(node)
    if position is not None:
        entry["position"] = position
    if with_pins:
        entry["pins"] = [pin_report(pin) for pin in pins_of(node)]
    return entry


def graph_report(graph, limit=MAX_NODES_REPORTED):
    editor = graph_editor(graph)
    nodes = nodes_of(editor)
    report = {"name": graph.get_name(), "nodeCount": len(nodes),
              "nodes": [node_report(node) for node in nodes[:limit]]}
    if len(nodes) > limit:
        report["truncated"] = True
    return report


def find_node(editor, ident):
    wanted = str(ident or "").strip()
    if not wanted:
        raise ops.OpsError("unreal.node_required", "Es fehlt die Knotenkennung (nodeId, fromNode oder toNode).")
    nodes = nodes_of(editor)
    for node in nodes:
        if node.get_name() == wanted:
            return node
    by_title = [node for node in nodes if _norm(node_title(node)) == _norm(wanted)]
    if len(by_title) == 1:
        return by_title[0]
    listing = ", ".join(f"{node.get_name()} ({node_title(node)})" for node in (by_title or nodes)[:40])
    if len(by_title) > 1:
        raise ops.OpsError("unreal.node_ambiguous", f"Mehrere Knoten heißen {wanted}: {listing}. Nimm die Kennung id.")
    raise ops.OpsError("unreal.node_missing", f"Der Knoten {wanted} fehlt im Graphen. Knoten: {listing}.")


def find_pin(node, name, direction):
    """Pin nach Name; direction ist "out", "in" oder "" (beliebig). Kurznamen wie exec sind erlaubt."""
    pins = pins_of(node)
    wanted = _norm(name)
    ordered = ([pin for pin in pins if not is_input(pin)] if direction == "out"
               else [pin for pin in pins if is_input(pin)] if direction == "in" else pins)
    for pin in ordered:
        if pin_name(pin) == str(name):
            return pin
    for pin in ordered:
        if _norm(pin_name(pin)) == wanted:
            return pin
    aliases = OUTPUT_PIN_ALIASES if direction == "out" else INPUT_PIN_ALIASES if direction == "in" else {}
    alias = aliases.get(wanted)
    if alias:
        for pin in ordered:
            if _norm(pin_name(pin)) == _norm(alias):
                return pin
    if direction == "in" and wanted in ("self", "target"):
        for pin in ordered:
            if pin_name(pin) == "self":
                return pin
    listing = ", ".join(f"{pin_name(pin)} ({'in' if is_input(pin) else 'out'})" for pin in pins)
    side = {"out": "Ausgangs-", "in": "Eingangs-"}.get(direction, "")
    raise ops.OpsError("unreal.pin_missing",
                       f"{node.get_name()} ({node_title(node)}) hat keinen {side}Pin {name}. Pins: {listing}.")


def _place(node, arguments, editor):
    x, y = ops.number(arguments, "x"), ops.number(arguments, "y")
    position = ops.mapping(arguments, "position")
    if x is None and "x" in position:
        x = ops.number(position, "x")
    if y is None and "y" in position:
        y = ops.number(position, "y")
    if x is None or y is None:
        others = [node_position(item) for item in nodes_of(editor) if item != node]
        others = [item for item in others if item]
        x = (max(item["x"] for item in others) + 360) if others and x is None else (x or 0)
        y = y if y is not None else (min(item["y"] for item in others) if others else 0)
    try:
        node.set_node_pos(unreal.IntPoint(int(x), int(y)))
    except BaseException:
        try:
            _library().set_node_pos(node, unreal.IntPoint(int(x), int(y)))
        except BaseException:
            pass


def _function_candidates(blueprint, function):
    """Funktionspfade in der Reihenfolge: ausdrücklich, eigene Klasse, Elternklasse, Bibliotheken."""
    raw = str(function or "").strip()
    if not raw:
        raise ops.OpsError("unreal.function_required", "Für kind=call fehlt function, z. B. PrintString.")
    if raw.startswith("/"):
        return [raw]
    owner, separator, member = raw.replace(":", ".").rpartition(".")
    names = [member] if separator else [raw]
    if not names[0].startswith("K2_"):
        names.append("K2_" + names[0])
    classes = []
    if separator:
        try:
            classes.append(resolve_class(owner).get_path_name())
        except ops.OpsError:
            pass
        classes.append(f"/Script/Engine.{owner}")
    else:
        library = _library()
        for reader in (lambda: library.generated_class(blueprint), lambda: library.get_blueprint_parent_class(blueprint)):
            try:
                found = reader()
                if found is not None:
                    classes.append(found.get_path_name())
            except BaseException:
                continue
        classes.extend(FUNCTION_LIBRARIES)
    return [f"{owner_path}:{name}" for owner_path in classes for name in names]


def _macro_path(name):
    library = _library()
    macros = unreal.load_asset(STANDARD_MACROS)
    known = ops._names(library.list_graph_names, macros) if macros is not None else []
    for candidate in known:
        if _norm(candidate) == _norm(name):
            return f"{STANDARD_MACROS}.{MACRO_OBJECT}:{candidate}"
    raise ops.OpsError("unreal.macro_missing", f"Das Makro {name} gibt es nicht. Makros: {', '.join(known)}.")


def available_types(editor, query=""):
    try:
        ids = [str(item) for item in editor.list_available_nodes([]) or []]
    except BaseException as error:
        raise ops.OpsError("unreal.node_types_unavailable", f"Die Knotenliste ist nicht lesbar: {error}")
    wanted = _norm(query)
    if not wanted:
        return ids
    matches = [item for item in ids if wanted in _norm(item)]

    def rank(item):
        tail = _norm(item.split("|")[-1])
        return (0 if tail == wanted else 1 if tail.startswith(wanted) else 2 if wanted in tail else 3, len(item))

    return sorted(matches, key=rank)


def resolve_type(editor, type_id):
    """Kennung aus list_available_nodes. Lokalisierte Kategorien sind egal: es zählt der letzte Abschnitt."""
    ids = available_types(editor)
    if type_id in ids:
        return type_id
    wanted = _norm(type_id)
    tail = _norm(str(type_id).split("|")[-1])
    exact = [item for item in ids if _norm(item) == wanted]
    if len(exact) == 1:
        return exact[0]
    by_tail = [item for item in ids if _norm(item.split("|")[-1]) == tail]
    if len(by_tail) == 1:
        return by_tail[0]
    candidates = by_tail or [item for item in ids if tail and tail in _norm(item)]
    if not candidates:
        raise ops.OpsError("unreal.node_type_missing",
                           f"Keine Knotenart passt zu {type_id}. edit=node.types mit query sucht Kennungen.")
    raise ops.OpsError("unreal.node_type_ambiguous",
                       f"{type_id} ist mehrdeutig. Wähle eine Kennung: " + "; ".join(candidates[:15]))


def add_node(blueprint, graph, arguments):
    editor = graph_editor(graph)
    kind = ops.text(arguments, "kind") or ("type" if ops.text(arguments, "nodeType") else "")
    name = ops.text(arguments, "name")
    node = None
    created = True
    if kind == "event":
        event = ops.text(arguments, "eventName") or name
        if not event:
            raise ops.OpsError("unreal.event_required", "Für kind=event fehlt eventName, z. B. BeginPlay oder Tick.")
        function = EVENT_ALIASES.get(_norm(event), event)
        for candidate in (function, event, "Receive" + event):
            try:
                node = editor.find_event_node(candidate)
            except BaseException:
                node = None
            if node is not None:
                created = False
                break
        if node is None:
            for candidate in dict.fromkeys((function, event, "Receive" + event)):
                for position in (unreal.Vector2D(0.0, 0.0), unreal.Vector(0.0, 0.0, 0.0)):
                    try:
                        node = _library().add_event_override(blueprint, candidate, position)
                    except BaseException:
                        node = None
                    if node is not None:
                        break
                if node is not None:
                    break
        if node is None:
            raise ops.OpsError("unreal.event_unknown",
                               f"Das Ereignis {event} gibt es für diese Klasse nicht. Eigene Ereignisse: kind=customEvent.")
    elif kind == "customEvent":
        if not name:
            raise ops.OpsError("unreal.event_required", "Für kind=customEvent fehlt name.")
        node = editor.add_custom_event_node(name)
    elif kind in ("call", "function"):
        tried = _function_candidates(blueprint, ops.text(arguments, "function") or name)
        for path in tried:
            try:
                node = editor.add_call_function_node(path)
            except BaseException:
                node = None
            if node is not None:
                break
        if node is None:
            raise ops.OpsError("unreal.function_missing",
                               "Die Funktion wurde nicht gefunden. Geprüft: " + ", ".join(tried[:12])
                               + ". Gib function als /Script/Modul.Klasse:Funktion an oder suche mit edit=node.types.")
    elif kind in ("get", "set"):
        variable = ops.text(arguments, "variable") or name
        if not variable:
            raise ops.OpsError("unreal.variable_name_required", f"Für kind={kind} fehlt variable.")
        member = editor.add_get_member_variable_node if kind == "get" else editor.add_set_member_variable_node
        local = editor.add_get_local_variable_node if kind == "get" else editor.add_set_local_variable_node
        try:
            node = member(variable)
        except BaseException:
            node = None
        if node is None:
            try:
                node = local(variable)
            except BaseException:
                node = None
        if node is None:
            names = ", ".join(ops._names(_library().list_member_variable_names, blueprint, False))
            raise ops.OpsError("unreal.variable_missing", f"Die Variable {variable} fehlt. Variablen: {names}.")
    elif kind == "branch":
        node = editor.add_branch_node()
    elif kind == "return":
        node = editor.add_return_node()
    elif kind == "macro":
        node = editor.add_macro_node(_macro_path(ops.text(arguments, "macro") or name))
    elif kind == "comment":
        text_value = ops.text(arguments, "value") or name or "Kommentar"
        x, y = ops.number(arguments, "x", 0.0), ops.number(arguments, "y", 0.0)
        node = editor.add_comment_node(text_value, unreal.Vector2D(x, y), unreal.Vector2D(
            ops.number(arguments, "width", 400.0), ops.number(arguments, "height", 200.0)))
        return {"id": node.get_name(), "title": text_value, "class": node.get_class().get_name()}
    elif kind == "type":
        type_id = resolve_type(editor, ops.text(arguments, "nodeType") or name)
        node = editor.create_node_from_name(type_id, unreal.Vector2D(0.0, 0.0), [], None)
    else:
        raise ops.OpsError("unreal.node_kind_unknown", "kind ist " + ", ".join(KINDS) + ".")
    if node is None:
        raise ops.OpsError("unreal.node_create_failed", f"Der Knoten ({kind}) wurde nicht angelegt.")
    if created:
        _place(node, arguments, editor)
    report = node_report(node)
    report["created"] = created
    return report


def remove_node(graph, arguments):
    editor = graph_editor(graph)
    node = find_node(editor, ops.text(arguments, "nodeId") or ops.text(arguments, "name"))
    identity = node.get_name()
    editor.remove_nodes([node])
    return identity


def connect(graph, arguments):
    editor = graph_editor(graph)
    source = find_node(editor, ops.text(arguments, "fromNode"))
    target = find_node(editor, ops.text(arguments, "toNode"))
    output = find_pin(source, ops.text(arguments, "fromPin", "exec"), "out")
    inbound = find_pin(target, ops.text(arguments, "toPin", "exec"), "in")
    if not output.try_create_connection(inbound):
        detail = ""
        try:
            detail = (f" ({output.get_pin_type_display_string()} → {inbound.get_pin_type_display_string()})")
        except BaseException:
            pass
        raise ops.OpsError("unreal.pin_connect_refused",
                           f"{source.get_name()}.{pin_name(output)} lässt sich nicht mit "
                           f"{target.get_name()}.{pin_name(inbound)} verbinden{detail}. Die Typen passen nicht.")
    return {"from": f"{source.get_name()}.{pin_name(output)}", "to": f"{target.get_name()}.{pin_name(inbound)}",
            "fromNode": node_report(source), "toNode": node_report(target)}


def disconnect(graph, arguments):
    editor = graph_editor(graph)
    source = find_node(editor, ops.text(arguments, "fromNode"))
    output = find_pin(source, ops.text(arguments, "fromPin", "exec"), "")
    if ops.text(arguments, "toNode"):
        target = find_node(editor, ops.text(arguments, "toNode"))
        inbound = find_pin(target, ops.text(arguments, "toPin", "exec"), "")
        broken = bool(output.break_single_pin_link(inbound))
    else:
        broken = bool(output.break_pin_links())
    if not broken:
        raise ops.OpsError("unreal.pin_disconnect_failed", f"{source.get_name()}.{pin_name(output)} hatte keine solche Verbindung.")
    return {"pin": f"{source.get_name()}.{pin_name(output)}", "node": node_report(source)}


def set_pin(graph, arguments):
    editor = graph_editor(graph)
    node = find_node(editor, ops.text(arguments, "nodeId") or ops.text(arguments, "toNode"))
    pin = find_pin(node, ops.text(arguments, "pin") or ops.text(arguments, "toPin") or ops.text(arguments, "property"), "in")
    value = pin_value_text(arguments.get("value"))
    if not pin.set_pin_value(value):
        raise ops.OpsError("unreal.pin_value_refused", f"{pin_name(pin)} nimmt den Wert {value!r} nicht an.")
    return {"pin": f"{node.get_name()}.{pin_name(pin)}", "value": str(pin.get_pin_value())}


def pin_value_text(raw):
    """Pin-Standardwerte als Text im Format des Blueprint-Editors."""
    if raw is None:
        return ""
    if isinstance(raw, bool):
        return "true" if raw else "false"
    if isinstance(raw, (int, float)):
        return repr(float(raw)) if isinstance(raw, float) else str(raw)
    if isinstance(raw, dict):
        if all(key in raw for key in ("x", "y", "z")):
            return ",".join(f"{float(raw[key]):.6f}" for key in ("x", "y", "z"))
        if any(key in raw for key in ("pitch", "yaw", "roll")):
            return ",".join(f"{float(raw.get(key, 0.0)):.6f}" for key in ("pitch", "yaw", "roll"))
        if any(key in raw for key in ("r", "g", "b")):
            channels = {key: float(raw.get(key, 0.0 if key != "a" else 1.0)) for key in "rgba"}
            return "(R={r:.6f},G={g:.6f},B={b:.6f},A={a:.6f})".format(**channels)
        return json.dumps(raw)
    if isinstance(raw, (list, tuple)):
        return ",".join(str(item) for item in raw)
    text_value = str(raw).strip()
    hex_part = text_value.lstrip("#")
    if text_value.startswith("#") and len(hex_part) in (6, 8) and all(c in "0123456789abcdefABCDEF" for c in hex_part):
        channels = [int(hex_part[i:i + 2], 16) / 255.0 for i in range(0, len(hex_part), 2)] + [1.0]
        return "(R={:.6f},G={:.6f},B={:.6f},A={:.6f})".format(*channels[:4])
    return text_value


# ---------------------------------------------------------------------------
# Variablen
# ---------------------------------------------------------------------------

def add_variable(blueprint, arguments):
    name = ops.text(arguments, "name")
    if not name:
        raise ops.OpsError("unreal.variable_name_required", "Ein Variablenname fehlt.")
    kind = ops.text(arguments, "type", "float")
    container = ops.text(arguments, "container")
    variable_type = pin_type(kind, container, ops.text(arguments, "keyType", "string"))
    graph_name = ops.text(arguments, "graph")
    if graph_name and _norm(graph_name) not in ("eventgraph", "ereignisgraph"):
        editor = graph_editor(find_graph(blueprint, graph_name))
        if not editor.add_local_variable(name, variable_type, ops.text(arguments, "defaultValue")):
            raise ops.OpsError("unreal.variable_add_failed", f"Die lokale Variable {name} wurde nicht angenommen.")
        return f"lokale Variable {name} ({type_label(kind, container)}) in {graph_name} angelegt"
    declared = ops._names(_library().list_member_variable_names, blueprint, False)
    if name in declared:
        raise ops.OpsError("unreal.variable_exists", f"Die Variable {name} existiert bereits.")
    if not _library().add_member_variable(blueprint, name, variable_type):
        raise ops.OpsError("unreal.variable_add_failed", f"Die Variable {name} wurde nicht angenommen.")
    # Pro Instanz einstellbar (Auge im Blueprint-Editor), damit gesetzte Actors sie mit der Welt verbinden
    # können: unreal.actor operation=set properties={Name: "AndererActor"}. instanceEditable=false schaltet ab.
    editable = ops.flag(arguments, "instanceEditable", True)
    setter = getattr(_library(), "set_blueprint_variable_instance_editable", None)
    if setter is not None:
        try:
            setter(blueprint, name, editable)
        except BaseException:
            editable = False
    return f"Variable {name} ({type_label(kind, container)}) angelegt" + (", pro Instanz einstellbar" if editable else "")


def remove_variable(blueprint, arguments):
    name = ops.text(arguments, "name")
    graph_name = ops.text(arguments, "graph")
    if graph_name and _norm(graph_name) not in ("eventgraph", "ereignisgraph"):
        editor = graph_editor(find_graph(blueprint, graph_name))
        if not editor.remove_local_variable(name):
            raise ops.OpsError("unreal.variable_missing", f"Die lokale Variable {name} fehlt in {graph_name}.")
        return f"lokale Variable {name} entfernt"
    editor = graph_editor(_library().find_event_graph(blueprint))
    if not editor.remove_member_variable(name):
        names = ", ".join(ops._names(_library().list_member_variable_names, blueprint, False))
        raise ops.OpsError("unreal.variable_missing", f"Die Variable {name} fehlt. Variablen: {names}.")
    return f"Variable {name} entfernt"


# ---------------------------------------------------------------------------
# Bauteile über das SubobjectDataSubsystem
# ---------------------------------------------------------------------------

def _subobjects(blueprint):
    subsystem = unreal.get_engine_subsystem(unreal.SubobjectDataSubsystem)
    if subsystem is None:
        raise ops.OpsError("unreal.subobject_unavailable", "Das SubobjectDataSubsystem ist nicht verfügbar.")
    return subsystem, list(subsystem.k2_gather_subobject_data_for_blueprint(blueprint) or [])


def _subobject_name(data):
    library = unreal.SubobjectDataBlueprintFunctionLibrary
    try:
        return str(library.get_variable_name(data))
    except BaseException:
        target = library.get_associated_object(data)
        return target.get_name() if target is not None else ""


def find_component(blueprint, name):
    library = unreal.SubobjectDataBlueprintFunctionLibrary
    subsystem, handles = _subobjects(blueprint)
    names = []
    for handle in handles:
        data = library.get_data(handle)
        if library.is_actor(data):
            continue
        current = _subobject_name(data)
        names.append(current)
        if _norm(current) == _norm(name):
            return subsystem, handle, library.get_associated_object(data)
    raise ops.OpsError("unreal.component_missing", f"Das Bauteil {name} fehlt. Bauteile: {', '.join(dict.fromkeys(names))}.")


def add_component(blueprint, arguments):
    library = unreal.SubobjectDataBlueprintFunctionLibrary
    component_class = resolve_class(ops.text(arguments, "classPath") or ops.text(arguments, "componentClass"))
    if not unreal.MathLibrary.class_is_child_of(component_class, unreal.ActorComponent.static_class()):
        raise ops.OpsError("unreal.component_class_invalid", f"{component_class.get_name()} ist kein ActorComponent.")
    name = ops.text(arguments, "name") or component_class.get_name().replace("Component", "")
    subsystem, handles = _subobjects(blueprint)
    actor_handle = root_handle = parent_handle = None
    parent_name = ops.text(arguments, "parent")
    for handle in handles:
        data = library.get_data(handle)
        if library.is_actor(data):
            actor_handle = handle
        elif library.is_root_component(data):
            root_handle = handle
        if parent_name and _norm(_subobject_name(data)) == _norm(parent_name):
            parent_handle = handle
    if actor_handle is None:
        raise ops.OpsError("unreal.component_owner_missing", "Der Blueprint hat keinen Actor; Bauteile gehen nur in Actor-Blueprints.")
    if unreal.MathLibrary.class_is_child_of(component_class, unreal.SceneComponent.static_class()):
        base = parent_handle or root_handle
        if base is None:
            base, failure = subsystem.add_new_subobject(unreal.AddNewSubobjectParams(
                parent_handle=actor_handle, new_class=unreal.SceneComponent.static_class(), blueprint_context=blueprint))
            if not failure.is_empty():
                raise ops.OpsError("unreal.component_add_failed", str(failure))
            subsystem.rename_subobject(handle=base, new_name=unreal.Text("DefaultSceneRoot"))
    else:
        base = actor_handle
    handle, failure = subsystem.add_new_subobject(unreal.AddNewSubobjectParams(base, component_class, blueprint))
    if not failure.is_empty():
        raise ops.OpsError("unreal.component_add_failed", str(failure))
    subsystem.rename_subobject(handle=handle, new_name=unreal.Text(name))
    component = library.get_associated_object(library.get_data(handle))
    applied = apply_properties(component, ops.mapping(arguments, "properties"))
    return {"name": name, "class": component_class.get_name(), "applied": applied}


def remove_component(blueprint, arguments):
    name = ops.text(arguments, "name")
    subsystem, handle, _ = find_component(blueprint, name)
    library = unreal.SubobjectDataBlueprintFunctionLibrary
    _, handles = _subobjects(blueprint)
    actor_handle = next((item for item in handles if library.is_actor(library.get_data(item))), None)
    if not subsystem.delete_subobject(actor_handle, handle, blueprint):
        raise ops.OpsError("unreal.component_remove_failed", f"Das Bauteil {name} wurde nicht entfernt.")
    return name


_NAMED_AXIS = re.compile(r"([A-Za-z]+)\s*=\s*(-?\d+(?:\.\d+)?(?:[eE]-?\d+)?)")
_NUMBER = re.compile(r"-?\d+(?:\.\d+)?(?:[eE]-?\d+)?")


def axis_values(value, keys):
    """Drei Achswerte aus "0,0,120", "(X=0,Y=0,Z=120)", "(Pitch=0,Yaw=90,Roll=0)", Liste oder Wörterbuch.

    Im E2E-Lauf schrieb das Modell relative_location als "0,0,120"; ohne diese Lesart lehnte der
    Editor den Wert ab. Schlüssel gelten unabhängig von der Schreibweise (X oder x).
    """
    if isinstance(value, dict):
        lowered = {str(key).lower(): item for key, item in value.items()}
        return [float(lowered.get(key, 0.0)) for key in keys]
    if isinstance(value, (list, tuple)):
        return [float(item) for item in value[:3]] if len(value) >= 3 else None
    if not isinstance(value, str):
        return None
    named = {match.group(1).lower(): float(match.group(2)) for match in _NAMED_AXIS.finditer(value)}
    if named and any(key in named for key in keys):
        return [named.get(key, 0.0) for key in keys]
    numbers = _NUMBER.findall(value)
    return [float(number) for number in numbers] if len(numbers) == 3 else None


def coerce(current, raw):
    """Wandelt einen Modellwert in den Typ der vorhandenen Eigenschaft."""
    value = raw
    if isinstance(raw, str):
        try:
            value = json.loads(raw)
        except ValueError:
            value = raw
    if isinstance(current, bool):
        return value if isinstance(value, bool) else str(value).strip().lower() in ("1", "true", "ja", "on")
    if isinstance(current, int) and not isinstance(current, bool):
        return int(float(value))
    if isinstance(current, float):
        return float(value)
    if isinstance(current, unreal.LinearColor) and isinstance(value, (dict, list, str)):
        import unreal_materials as materials
        channels = materials.color_value({"value": value}, "value")
        return materials.linear_color(channels)
    if isinstance(current, unreal.Color) and isinstance(value, (dict, list, str)):
        import unreal_materials as materials
        channels = materials.color_value({"value": value}, "value")
        return unreal.Color(**{key: int(round(channels[key] * 255)) for key in ("r", "g", "b", "a")})
    if isinstance(current, unreal.Rotator):
        axes = axis_values(value, ("pitch", "yaw", "roll"))
        if axes is not None:
            return unreal.Rotator(pitch=axes[0], yaw=axes[1], roll=axes[2])
    if isinstance(current, unreal.Vector):
        axes = axis_values(value, ("x", "y", "z"))
        if axes is not None:
            return unreal.Vector(axes[0], axes[1], axes[2])
    if isinstance(current, unreal.Object) or current is None:
        if isinstance(value, str) and value.startswith("/"):
            loaded = unreal.load_asset(value.split(".")[0]) if value.startswith("/Game/") or value.startswith("/Engine/") else None
            return loaded or unreal.load_object(None, value)
    return value


def apply_properties(target, properties):
    applied = {}
    for key, raw in (properties or {}).items():
        try:
            current = target.get_editor_property(key)
        except BaseException as error:
            raise ops.OpsError("unreal.property_missing", f"{target.get_class().get_name()} hat keine Eigenschaft {key}: {error}")
        value = coerce(current, raw)
        try:
            target.set_editor_property(key, value)
        except BaseException as error:
            raise ops.OpsError("unreal.property_refused", f"{key} nimmt {raw!r} nicht an: {error}")
        applied[key] = ops_value(target.get_editor_property(key))
    return applied


def ops_value(value):
    if isinstance(value, (bool, int, float, str)) or value is None:
        return value
    for keys in (("x", "y", "z"), ("pitch", "yaw", "roll"), ("r", "g", "b", "a")):
        if all(hasattr(value, key) for key in keys):
            return {key: float(getattr(value, key)) for key in keys}
    if isinstance(value, unreal.Object):
        return value.get_path_name()
    return str(value)[:400]


def set_component(blueprint, arguments):
    name = ops.text(arguments, "name")
    _, _, component = find_component(blueprint, name)
    properties = dict(ops.mapping(arguments, "properties"))
    if ops.text(arguments, "property"):
        properties[ops.text(arguments, "property")] = arguments.get("value")
    if not properties:
        raise ops.OpsError("unreal.property_required", "Für component.set fehlen property und value oder properties.")
    return {"name": name, "applied": apply_properties(component, properties)}


# ---------------------------------------------------------------------------
# Epics Graph-DSL (EditorToolset) mit englischen Knotennamen
# ---------------------------------------------------------------------------

DSL_TOOLSET = "BlueprintToolsets.BlueprintDslToolset"


def _dsl_registry():
    """UE 5.9: Die Graph-DSL ist ein natives Toolset (Read, Write, Edit, Docs, Schema). None davor."""
    try:
        import unreal_toolsets as toolsets
        return toolsets if toolsets.registry() is not None and toolsets.has_tool(DSL_TOOLSET, "Read") else None
    except BaseException:
        return None


def dsl_dialect():
    """"reference" (UE 5.9: `Owner.Member` in Backticks), "palette" (UE 5.8: Kategorie|Name) oder ""."""
    if _dsl_registry() is not None:
        return "reference"
    try:
        import editor_toolset.toolsets.blueprint  # noqa: F401
        return "palette"
    except BaseException:
        return ""


def dsl_available():
    return bool(dsl_dialect())


def _dsl_call(tool, arguments):
    toolsets = _dsl_registry()
    try:
        return toolsets.call_now(DSL_TOOLSET, tool, arguments)
    except ops.OpsError as error:
        if error.code != "unreal.toolset_call_failed":
            raise
        raise ops.OpsError("unreal.dsl_failed" if tool != "Write" else "unreal.dsl_not_applied",
                           f"{tool}: {error.message[:1800]}")


def _dsl_target(graph):
    blueprint = unreal.Blueprint.cast(graph.get_outer())
    path = blueprint.get_path_name()
    # Ein Level Blueprint wird mit vollem Objektpfad angesprochen, jedes andere über den Paketpfad.
    return (path if ":" in path else path.split(".")[0]), str(graph.get_name())


def _clear_epic_cache():
    try:
        from editor_toolset.toolsets import blueprint as module
        module._BlueprintCache._graph_node_types.clear()
        module._BlueprintCache._macros = None
    except BaseException:
        pass


@contextlib.contextmanager
def english_node_names():
    """Schaltet die Editorsprache für die Dauer eines DSL-Aufrufs auf Englisch, ohne sie zu speichern."""
    library = getattr(unreal, "InternationalizationLibrary", None)
    before = str(library.get_current_language()) if library is not None else "en"
    switched = False
    if library is not None and not before.lower().startswith("en"):
        switched = bool(library.set_current_language("en", False))
    _clear_epic_cache()
    try:
        yield before
    finally:
        if switched:
            library.set_current_language(before, False)
        _clear_epic_cache()


def _require_dsl():
    if dsl_dialect() != "palette":
        raise ops.OpsError("unreal.dsl_unavailable",
                           "Die Graph-DSL braucht Epics Toolsets (UE 5.8: Plugin EditorToolset, ab UE 5.9: "
                           "BlueprintToolsets). Missum aktiviert sie beim Editorstart, wenn die Engine sie mitbringt; "
                           "ohne sie gelten node.add und pin.connect.")
    from editor_toolset.toolsets.blueprint import BlueprintTools
    return BlueprintTools


def _status(blueprint):
    try:
        return ops.enum_name(blueprint.get_editor_property("status"))
    except BaseException:
        return ""


def read_dsl(graph):
    """Liest einen Graphen als DSL. Epics Decompiler legt dabei Probeknoten an und entfernt sie
    wieder; das markiert den Blueprint als geändert. Ein Lesen soll keinen Änderungszustand
    hinterlassen: war der Blueprint vorher übersetzt, wird er danach erneut kompiliert."""
    if dsl_dialect() == "reference":
        path, scope = _dsl_target(graph)
        value = _dsl_call("Read", {"assetPath": path, "scope": scope})
        return str(value.get("dsl") or "") if isinstance(value, dict) else str(value or "")
    tools = _require_dsl()
    blueprint = None
    try:
        blueprint = unreal.Blueprint.cast(graph.get_outer())
    except BaseException:
        blueprint = None
    before = _status(blueprint) if blueprint is not None else ""
    with english_node_names():
        code = tools.read_graph_dsl(graph)
    if blueprint is not None and "UP_TO_DATE" in before and _status(blueprint) != before:
        try:
            _library().compile_blueprint(blueprint)
        except BaseException:
            pass
    return code


def dsl_docs():
    if dsl_dialect() == "reference":
        return str(_dsl_call("Docs", {}) or "")
    tools = _require_dsl()
    with english_node_names():
        return tools.get_graph_dsl_docs()


def _log_path():
    try:
        folder = unreal.Paths.convert_relative_path_to_full(unreal.Paths.project_log_dir())
        name = os.path.splitext(os.path.basename(unreal.Paths.get_project_file_path()))[0]
        path = os.path.join(folder, name + ".log")
        return path if os.path.isfile(path) else ""
    except BaseException:
        return ""


def _log_size(path):
    try:
        unreal.SystemLibrary.execute_console_command(None, "FLUSHLOG")
        return os.path.getsize(path) if path else 0
    except BaseException:
        return 0


def _script_errors(path, offset):
    """Fehler, die Epics DSL beim Schreiben nur ins Output-Log meldet (LogScript: Warning …)."""
    if not path:
        return []
    try:
        unreal.SystemLibrary.execute_console_command(None, "FLUSHLOG")
        with open(path, "rb") as stream:
            stream.seek(offset)
            text = stream.read(400000).decode("utf-8", "replace")
    except BaseException:
        return []
    errors, current = [], None
    for line in text.splitlines():
        if "LogScript: Warning:" in line:
            current = line.split("LogScript: Warning:", 1)[1].strip()
            errors.append(current)
        elif current is not None and line.startswith("  in: ") and len(errors[-1]) < 600:
            errors[-1] += " | " + line.strip()
        elif not line.startswith(("\t", "  ")):
            current = None
    return errors


NODE_ID_TOKEN = re.compile(r'\((?=[^\s()"]*\|)([^\s()"]+)')


def canonical_node_ids(graph, code):
    """Ersetzt Knotenkennungen, die es so nicht gibt, durch die echte Kennung mit gleichem Endabschnitt.

    Manche Kategorien bleiben auch bei englischer Editorsprache übersetzt (CreateWidget heißt im deutschen
    Editor "Benutzeroberfläche|CreateWidget"). Bei mehreren Kandidaten gewinnt die Kategorie mit den meisten
    gleichen Abschnitten; ein Gleichstand bleibt unverändert und meldet sich als DSL-Fehler.
    """
    try:
        from editor_toolset.toolsets.blueprint import _BlueprintCache
        ids = [str(item) for item in _BlueprintCache.list_nodes(graph)]
    except BaseException:
        return code, {}
    known = set(ids)
    by_tail = {}
    for item in ids:
        by_tail.setdefault(_norm(item.split("|")[-1]), []).append(item)
    replaced = {}

    def fix(match):
        token = match.group(1)
        if token in known:
            return match.group(0)
        parts = [_norm(part) for part in token.split("|")]
        candidates = by_tail.get(parts[-1], [])
        if not candidates:
            return match.group(0)
        scored = sorted(((len(set(parts[:-1]) & {_norm(part) for part in item.split("|")[:-1]}), item)
                         for item in candidates), reverse=True)
        if len(scored) > 1 and scored[0][0] == scored[1][0]:
            return match.group(0)
        replaced[token] = scored[0][1]
        return "(" + scored[0][1]

    return NODE_ID_TOKEN.sub(fix, code), replaced


def write_dsl(blueprint, graph, code):
    if not str(code or "").strip():
        raise ops.OpsError("unreal.dsl_empty", "Für dsl.write fehlt code.")
    if dsl_dialect() == "reference":
        # UE 5.9 schreibt in einer Transaktion: Ein Fehler lässt den Graphen unverändert und kommt als
        # Fehlertext mit Kennung ([unknown-pin] …) zurück. Nicht genannte Einträge bleiben erhalten.
        path, scope = _dsl_target(graph)
        if "`" not in code and "|" in code:
            raise ops.OpsError("unreal.dsl_syntax_outdated",
                               "Dieser Editor (UE 5.9+) nimmt keine Palettenkennungen wie Development|PrintString mehr. "
                               "Namen stehen in Backticks und heißen Owner.Member, z. B. "
                               "(event `self.ReceiveBeginPlay` (`KismetSystemLibrary.PrintString` \"Hallo\")). "
                               "Erst edit=dsl.read und edit=dsl.docs lesen.")
        value = _dsl_call("Write", {"assetPath": path, "dsl": code, "scope": scope})
        if isinstance(value, dict) and not value.get("bDslOmitted") and value.get("dsl"):
            return str(value["dsl"])
        return read_dsl(graph)
    tools = _require_dsl()
    with english_node_names():
        code, _ = canonical_node_ids(graph, code)
        log = _log_path()
        offset = _log_size(log)
        try:
            tools.write_graph_dsl(graph, code)
        except BaseException as error:
            raise ops.OpsError("unreal.dsl_failed", f"{type(error).__name__}: {str(error)[:1500]}")
        # Ein falscher Pin- oder Knotenname lässt den Graphen ohne Ausnahme unverändert; der Fehler steht nur
        # im Output-Log. Ohne diese Prüfung hielte der Aufrufer leere Logik für geschrieben.
        errors = _script_errors(log, offset)
        if errors:
            raise ops.OpsError("unreal.dsl_not_applied",
                               "Die DSL wurde nicht übernommen: " + " || ".join(errors[:4])[:1800]
                               + ". Knotenkennungen mit operation=edit edit=node.types prüfen; Pins mit :Name ansprechen "
                                 "(bool-Pins oft mit b-Präfix, Ziel mit :self).")
        return tools.read_graph_dsl(graph)
