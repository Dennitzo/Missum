# SPDX-License-Identifier: MIT
"""Blueprint- und Klassenwerkzeuge des Missum-Unreal-Kanals.

Trägt sich in das Register von `unreal_ops` ein. Knoten, Pins, Variablentypen, Bauteile und die
Graph-DSL liegen in `unreal_graph`. Was eine ältere Engineversion über Epics Python nicht
erlaubt, antwortet mit einer klaren Fähigkeitsmeldung, statt eine nicht ausgeführte Änderung
vorzutäuschen.
"""

import os

import unreal

import unreal_graph as graphs
import unreal_ops as ops


BLUEPRINT_KINDS = {
    "blueprint": ("Blueprint", "Actor"),
    "actorBlueprint": ("Blueprint", "Actor"),
    "componentBlueprint": ("Blueprint", "ActorComponent"),
    "gameModeBlueprint": ("Blueprint", "GameModeBase"),
    "characterBlueprint": ("Blueprint", "Character"),
    "dataAssetBlueprint": ("Blueprint", "DataAsset"),
    "widgetBlueprint": ("WidgetBlueprint", "UserWidget"),
    "animBlueprint": ("AnimBlueprint", "AnimInstance"),
}

# Ältere Engines (vor 5.8) haben keinen BlueprintGraphEditor; dort bleibt die Grenze bestehen.
GRAPH_EDIT_LIMIT = (
    "Diese Engineversion stellt Knoten, Pins und Variablentypen über Epics Python nicht zur "
    "Verfügung (BlueprintGraphEditor und get_basic_type_by_name fehlen, beides ab UE 5.8). "
    "Erlaubt bleiben Graphen anlegen und entfernen, Ereignisüberschreibungen und Kompilieren."
)

GRAPH_OPERATIONS = ("node.add", "node.remove", "node.types", "pin.connect", "pin.disconnect", "pin.set",
                    "component.add", "component.remove", "component.set", "dsl.read", "dsl.write", "dsl.docs")
READ_ONLY_EDITS = ("node.types", "dsl.read", "dsl.docs")
EDIT_OPERATIONS = ("variable.add", "variable.remove", "variable.default", "graph.create", "graph.remove",
                   "event.override") + GRAPH_OPERATIONS


def make_pin_type(kind):
    """Pin-Typ über Epics Kern-API; float heißt in UE 5 intern real."""
    if not graphs.available():
        raise ops.OpsError("unreal.capability_unavailable", GRAPH_EDIT_LIMIT)
    return graphs.pin_type(kind)


def own_variable_names(blueprint):
    try:
        return [str(item) for item in
                unreal.BlueprintEditorLibrary.list_member_variable_names(blueprint, False) or []]
    except BaseException:
        return [item for item in ops._names(unreal.BlueprintEditorLibrary.list_member_variable_names, blueprint)
                if not item.startswith("/Script/")]


def attribute_status(blueprint):
    try:
        return ops.enum_name(blueprint.get_editor_property("status"))
    except BaseException:
        return "unbekannt"


def _parent_class(name):
    if not name:
        return unreal.Actor
    if name.startswith("/Script/"):
        found = unreal.find_object(None, name)
        if found is None:
            raise ops.OpsError("unreal.class_missing", f"Die Elternklasse {name} wurde nicht gefunden.")
        return found
    value = getattr(unreal, name, None)
    if value is None:
        raise ops.OpsError("unreal.class_missing",
                           f"Die Elternklasse {name} ist unbekannt. unreal.blueprint operation=classes (query) findet verfügbare Klassen.")
    return value


@ops.operation("class.search", "Findet verfügbare Elternklassen samt Pfad und einigen Eigenschaften.")
def op_class_search(arguments, context):
    query = ops.text(arguments, "query", "Actor").lower()
    limit = max(1, min(int(ops.number(arguments, "limit", 60)), 300))
    candidates = []
    for name in dir(unreal):
        if query not in name.lower() or not name[0].isupper():
            continue
        value = getattr(unreal, name, None)
        if value is None or not isinstance(value, type):
            continue
        info = class_info(value)
        if info is None:
            continue
        path, kind = info
        lowered = name.lower()
        # Genaue Treffer und Engine-Klassen zuerst: "PointLight" lieferte im E2E-Lauf zuerst
        # Interchange-Hilfsklassen ohne Pfad.
        rank = (0 if lowered == query else 1 if lowered.startswith(query) else 2,
                0 if path.startswith("/Script/Engine.") else 1, len(name), name)
        candidates.append((rank, {"name": name, "classPath": path, "kind": kind}))
    candidates.sort(key=lambda item: item[0])
    matches = [entry for _, entry in candidates[:limit]]
    return {"query": query, "classes": matches, "count": len(matches), "found": len(candidates),
            "operationId": ops.text(arguments, "operationId")}


def class_info(value):
    """Klassenpfad über static_class() und die Art (actor, component, object); None für Strukturen und Enums."""
    static = getattr(value, "static_class", None)
    if static is None:
        return None
    try:
        uclass = static()
        path = uclass.get_path_name() if uclass is not None else ""
    except BaseException:
        return None
    if not path:
        return None
    kind = "object"
    try:
        if issubclass(value, unreal.Actor):
            kind = "actor"
        elif issubclass(value, unreal.ActorComponent):
            kind = "component"
    except BaseException:
        pass
    return path, kind


def create_blueprint(name, folder, parent_class):
    """Erzeugt einen Blueprint ohne den zugehörigen Editor zu öffnen.

    Der Fabrikweg über AssetTools ist die zweite Wahl: bei manchen Elternklassen öffnet
    er den Blueprint-Editor modal. Das blockiert den Spielthread und damit den ganzen
    Kanal, weil dort auch die Antworten auf andere Anfragen laufen.
    """
    # In UE 5.8 lautet die Signatur create_blueprint_asset_with_parent(asset_path, parent_class).
    asset, form = ops.call_any(unreal.BlueprintEditorLibrary, "create_blueprint_asset_with_parent",
                               [(f"{folder}/{name}", parent_class), (name, folder, parent_class)])
    if asset is None:
        tools = unreal.AssetToolsHelpers.get_asset_tools()
        # Datenassets sind keine Blueprints. Die Python-Datenfabrik öffnet ohne gesetzte
        # Klasse einen modalen Auswahldialog und blockiert damit den Kanal; schlägt die
        # Klasse fehl, melden wir die Grenze, statt zu hängen.
        data_factory = getattr(unreal, "PythonDataAssetFactory", None)
        if data_factory is not None:
            factory = data_factory()
            try:
                factory.set_editor_property("data_asset_class", parent_class)
            except BaseException as error:
                raise ops.OpsError(
                    "unreal.dataasset_factory_unavailable",
                    "Datenassets lassen sich über Epics Python in dieser Engineversion nicht "
                    f"erzeugen: die Klasse ließ sich der Datenfabrik nicht mitgeben ({error}).")
            asset = tools.create_asset(name, folder, parent_class, factory)
            form = "AssetTools.create_asset mit Python-Datenfabrik"
        if asset is None:
            factory = unreal.BlueprintFactory()
            try:
                factory.set_editor_property("parent_class", parent_class)
            except BaseException as error:
                raise ops.OpsError("unreal.blueprint_factory_blocked",
                                   f"Die Elternklasse ließ sich der Blueprintfabrik nicht mitgeben: {error}")
            asset = tools.create_asset(name, folder, unreal.Blueprint, factory)
            form = "AssetTools.create_asset mit Blueprintfabrik"
    if asset is None:
        raise ops.OpsError("unreal.blueprint_create_failed",
                           f"Der Blueprint {folder}/{name} konnte nicht erzeugt werden.")
    return asset


@ops.operation("blueprint.create", "Erzeugt einen Blueprint mit wählbarer Elternklasse und Art.")
def op_blueprint_create(arguments, context):
    folder, name, target = ops.require_new_asset_path(arguments, "/Game/Blueprints")
    exists = ops.asset_exists(target)
    if exists and not ops.flag(arguments, "replace", False):
        raise ops.OpsError("unreal.asset_exists", f"Der Blueprint {target} existiert bereits.")
    asset_type = ops.text(arguments, "assetType", "blueprint")
    _, default_parent = BLUEPRINT_KINDS.get(asset_type, (unreal.Blueprint, "Actor"))
    parent_name = ops.text(arguments, "parentClass") or default_parent
    parent = _parent_class(parent_name)
    reused = None
    if exists:
        # Anlegen über einen belegten Pfad öffnet den modalen Dialog "Bestehendes Objekt
        # überschreiben"; er hält den Spielthread und damit den Kanal an. Löschen und Neuanlegen
        # hinterlässt ungültige Referenzen (Absturz beim Speichern). replace verwendet den
        # vorhandenen Blueprint deshalb weiter und setzt nur die Elternklasse.
        blueprint = ops.load_asset(target)
        if not isinstance(blueprint, unreal.Blueprint):
            raise ops.OpsError("unreal.asset_exists",
                               f"Unter {target} liegt ein Asset, das kein Blueprint ist. Wähle einen anderen Namen.")
        try:
            current = unreal.BlueprintEditorLibrary.get_blueprint_parent_class(blueprint)
            if current is None or current.get_path_name() != _class_object(parent).get_path_name():
                unreal.BlueprintEditorLibrary.reparent_blueprint(blueprint, _class_object(parent))
        except BaseException as error:
            raise ops.OpsError("unreal.blueprint_reparent_failed", f"Die Elternklasse ließ sich nicht setzen: {error}")
        reused = "Vorhandener Blueprint weiterverwendet; Variablen, Graphen und Bauteile bleiben erhalten."
    else:
        blueprint = create_blueprint(name, folder, parent)
    # Speichern vor dem Kompilieren und immer über das Objekt: die Pfadspeicherung nach
    # einer Kompilierung trifft in dieser Engineversion auf ein nicht registriertes Objekt.
    ops.save_asset(target, blueprint)
    result = ops.blueprint_summary(blueprint)
    result["assetPath"] = target
    result["requestedParent"] = parent_name
    result["assetType"] = asset_type
    result["saved"] = ops.asset_exists(target)
    if reused:
        result["reused"] = reused
    result["operationId"] = ops.text(arguments, "operationId")
    return result


def _class_object(value):
    """UClass aus einem Pythontyp (unreal.Actor) oder einem bereits geladenen Klassenobjekt."""
    return value.static_class() if isinstance(value, type) and hasattr(value, "static_class") else value


@ops.operation("blueprint.read", "Liest Blueprint: Variablen, Bauteile, Graphen und Kompilierstatus.")
def op_blueprint_read(arguments, context):
    asset_path = ops.require_asset_path(arguments, prefer=("Blueprint",))
    blueprint = ops.load_asset(asset_path)
    if blueprint is None:
        raise ops.OpsError("unreal.blueprint_missing", f"Der Blueprint {asset_path} wurde nicht gefunden.")
    result = ops.blueprint_summary(blueprint)
    result["assetPath"] = asset_path
    result["classPath"] = ops.class_path(blueprint)
    if graphs.available():
        wanted = ops.text(arguments, "graph")
        names = [wanted] if wanted else result.get("graphNames", [])
        reports = []
        for graph_name in names:
            try:
                graph = graphs.find_graph(blueprint, graph_name)
                entry = graphs.graph_report(graph)
                if ops.flag(arguments, "dsl", False):
                    try:
                        entry["dsl"] = graphs.read_dsl(graph)
                    except ops.OpsError as error:
                        entry["dslNote"] = error.message
                reports.append(entry)
            except ops.OpsError as error:
                reports.append({"name": graph_name, "note": error.message})
        result["graphs"] = reports
        result["graphEditing"] = ("node.add, pin.connect, pin.set und dsl.write über operation=edit; "
                                  "Knotenkennungen stehen in graphs[].nodes[].id.")
        result["operationId"] = ops.text(arguments, "operationId")
        return result
    graph_reports = []
    for graph_name in result.get("graphNames", []):
        entry = {"name": graph_name, "nodeCount": 0, "nodes": []}
        try:
            graph = unreal.BlueprintEditorLibrary.find_graph(blueprint, graph_name)
            if graph is not None:
                nodes = list(graph.get_editor_property("nodes") or [])
                entry["nodeCount"] = len(nodes)
                for node in nodes[:ops.MAX_ITEMS_REPORTED]:
                    title = ""
                    try:
                        title = str(unreal.BlueprintEditorLibrary.get_node_title(node))
                    except BaseException:
                        pass
                    pins = []
                    try:
                        for pin in unreal.BlueprintEditorLibrary.list_all_pins(node):
                            pins.append(str(pin))
                    except BaseException:
                        pass
                    entry["nodes"].append({"name": node.get_name(), "classPath": ops.class_path(node),
                                           "title": title, "pins": pins[:24]})
        except BaseException as error:
            entry["note"] = f"Graphinhalt nicht lesbar: {type(error).__name__}"
        graph_reports.append(entry)
    result["graphs"] = graph_reports
    result["graphEditLimit"] = GRAPH_EDIT_LIMIT
    result["operationId"] = ops.text(arguments, "operationId")
    return result


@ops.operation("blueprint.compile", "Kompiliert den Blueprint und meldet Status und Fehler.")
def op_blueprint_compile(arguments, context):
    asset_path = ops.require_asset_path(arguments, prefer=("Blueprint",))
    blueprint = ops.load_asset(asset_path)
    if blueprint is None:
        raise ops.OpsError("unreal.blueprint_missing", f"Der Blueprint {asset_path} wurde nicht gefunden.")
    try:
        compiled = bool(unreal.BlueprintEditorLibrary.compile_blueprint(blueprint))
    except BaseException as error:
        raise ops.OpsError("unreal.blueprint_compile_failed", f"{type(error).__name__}: {error}")
    status = ""
    try:
        status = ops.enum_name(blueprint.get_editor_property("status"))
    except BaseException:
        status = "nicht lesbar"
    generated = ""
    try:
        generated_class = unreal.BlueprintEditorLibrary.generated_class(blueprint)
        generated = generated_class.get_path_name() if generated_class is not None else ""
    except BaseException:
        pass
    return {
        "assetPath": asset_path,
        "compiled": compiled,
        # Dieselbe Kennung wie in den übrigen Blueprint-Antworten, damit die Prüfung einheitlich bleibt.
        "status": status,
        "compileStatus": status,
        "generatedClass": generated,
        "saved": ops.save_asset(asset_path, blueprint) if ops.flag(arguments, "save", True) else False,
        "operationId": ops.text(arguments, "operationId"),
    }


@ops.operation("blueprint.save", "Speichert den Blueprint im verbundenen Projekt.")
def op_blueprint_save(arguments, context):
    asset_path = ops.require_asset_path(arguments, project_only=True, prefer=("Blueprint",))
    if not ops.asset_exists(asset_path):
        raise ops.OpsError("unreal.blueprint_missing", f"Der Blueprint {asset_path} existiert nicht.")
    stored = ops.load_asset(asset_path)
    saved = ops.save_asset(asset_path, stored)
    return {"assetPath": asset_path, "saved": saved, "byObject": stored is not None,
            "existsOnDisk": ops.asset_exists(asset_path),
            "operationId": ops.text(arguments, "operationId")}


@ops.operation("blueprint.edit", "Bearbeitet Variablen, Graphen, Knoten, Pins, Bauteile und die Graph-DSL eines Blueprints.")
def op_blueprint_edit(arguments, context):
    asset_path = ops.require_asset_path(arguments, project_only=True, prefer=("Blueprint",))
    blueprint = ops.load_asset(asset_path)
    if blueprint is None:
        raise ops.OpsError("unreal.blueprint_missing", f"Der Blueprint {asset_path} wurde nicht gefunden.")
    operation = ops.text(arguments, "operation")
    if operation not in EDIT_OPERATIONS:
        raise ops.OpsError("unreal.blueprint_operation_unknown", "Erlaubt sind " + ", ".join(EDIT_OPERATIONS) + ".")
    if operation in GRAPH_OPERATIONS + ("variable.add", "variable.remove") and not graphs.available():
        raise ops.OpsError("unreal.capability_unavailable", GRAPH_EDIT_LIMIT)
    if operation in READ_ONLY_EDITS:
        return _read_only_edit(blueprint, asset_path, operation, arguments)
    description = f"Missum {operation} {asset_path}"[:120]
    with unreal.ScopedEditorTransaction(description):
        done, details = _apply_edit(blueprint, operation, arguments)
    notes = []
    compiled = None
    if operation == "dsl.write" or ops.flag(arguments, "compile", False):
        try:
            compiled = bool(unreal.BlueprintEditorLibrary.compile_blueprint(blueprint))
        except BaseException as error:
            notes.append(f"Kompilierung nicht möglich: {type(error).__name__}: {error}")
    else:
        notes.append("Kompilieren mit operation=compile oder compile=true")
    result = ops.blueprint_summary(blueprint)
    result["assetPath"] = asset_path
    result["changes"] = done
    result.update(details)
    if compiled is not None:
        result["compiled"] = compiled
        result["compileStatus"] = attribute_status(blueprint)
    result["notes"] = notes
    result["saved"] = ops.save_asset(asset_path, blueprint) if ops.flag(arguments, "save", True) else False
    result["operationId"] = ops.text(arguments, "operationId")
    return result


def _read_only_edit(blueprint, asset_path, operation, arguments):
    result = {"assetPath": asset_path, "operationId": ops.text(arguments, "operationId")}
    if operation == "dsl.docs":
        result["docs"] = graphs.dsl_docs()
        return result
    graph = graphs.find_graph(blueprint, ops.text(arguments, "graph"))
    result["graph"] = graph.get_name()
    if operation == "dsl.read":
        result["dsl"] = graphs.read_dsl(graph)
        return result
    query = ops.text(arguments, "query") or ops.text(arguments, "name")
    types = graphs.available_types(graphs.graph_editor(graph), query)
    result.update({"query": query, "count": len(types), "nodeTypes": types[:graphs.MAX_TYPES_REPORTED],
                   "hint": "Für kind=type eine dieser Kennungen als nodeType übergeben. Sprachunabhängig und "
                           "meist einfacher: kind=call (function), event, customEvent, get, set, branch, macro, return."})
    if len(types) > graphs.MAX_TYPES_REPORTED:
        result["truncated"] = True
    return result


def _apply_edit(blueprint, operation, arguments):
    library = unreal.BlueprintEditorLibrary
    name = ops.text(arguments, "name")
    details = {}
    if operation == "variable.add":
        done = [graphs.add_variable(blueprint, arguments)]
        if ops.text(arguments, "defaultValue"):
            library.compile_blueprint(blueprint)
            if set_variable_default(blueprint, name, ops.text(arguments, "defaultValue")):
                done.append(f"Standardwert {ops.text(arguments, 'defaultValue')} gesetzt")
        return done, details
    if operation == "variable.remove":
        return [graphs.remove_variable(blueprint, arguments)], details
    if operation == "variable.default":
        library.compile_blueprint(blueprint)
        value = ops.text(arguments, "value") or ops.text(arguments, "defaultValue")
        if not set_variable_default(blueprint, name, value):
            raise ops.OpsError("unreal.variable_default_failed", f"Der Standardwert für {name} wurde nicht angenommen.")
        return [f"Standardwert für {name} gesetzt"], details
    if operation == "graph.create":
        graph_name = ops.text(arguments, "graph") or name
        if not graph_name:
            raise ops.OpsError("unreal.graph_name_required", "Ein Graphname fehlt.")
        if graph_name in ops._names(library.list_graph_names, blueprint):
            raise ops.OpsError("unreal.graph_exists", f"Der Graph {graph_name} existiert bereits.")
        try:
            library.add_function_graph(blueprint, graph_name)
        except BaseException as error:
            raise ops.OpsError("unreal.graph_create_failed",
                               f"Der Funktionsgraph {graph_name} wurde nicht angelegt: {type(error).__name__}: {error}")
        return [f"Funktionsgraph {graph_name} angelegt"], details
    if operation == "graph.remove":
        graph_name = ops.text(arguments, "graph") or name
        try:
            library.remove_function_graph(blueprint, graph_name)
        except BaseException:
            try:
                library.remove_graph(blueprint, graphs.find_graph(blueprint, graph_name))
            except BaseException as error:
                raise ops.OpsError("unreal.graph_remove_failed", f"{type(error).__name__}: {error}")
        return [f"Graph {graph_name} entfernt"], details
    if operation == "event.override":
        merged = dict(arguments)
        merged["kind"] = "event"
        merged.setdefault("eventName", ops.text(arguments, "eventName") or name)
        node = graphs.add_node(blueprint, graphs.find_graph(blueprint, ""), merged)
        details["node"] = node
        return [f"Ereignis {node['title']} ({node['id']}) bereit"], details
    if operation.startswith("component."):
        if operation == "component.add":
            added = graphs.add_component(blueprint, arguments)
            details["component"] = added
            return [f"Bauteil {added['name']} ({added['class']}) angelegt"], details
        if operation == "component.remove":
            return [f"Bauteil {graphs.remove_component(blueprint, arguments)} entfernt"], details
        changed = graphs.set_component(blueprint, arguments)
        details["component"] = changed
        return [f"Bauteil {changed['name']} geändert"], details
    graph = graphs.find_graph(blueprint, ops.text(arguments, "graph"))
    details["graph"] = graph.get_name()
    if operation == "node.add":
        node = graphs.add_node(blueprint, graph, arguments)
        details["node"] = node
        verb = "angelegt" if node.get("created", True) else "vorhanden"
        return [f"Knoten {node['id']} ({node['title']}) {verb}"], details
    if operation == "node.remove":
        return [f"Knoten {graphs.remove_node(graph, arguments)} entfernt"], details
    if operation == "pin.connect":
        link = graphs.connect(graph, arguments)
        details["connection"] = link
        return [f"{link['from']} → {link['to']} verbunden"], details
    if operation == "pin.disconnect":
        unlinked = graphs.disconnect(graph, arguments)
        details["disconnected"] = unlinked
        return [f"Verbindung an {unlinked['pin']} gelöst"], details
    if operation == "pin.set":
        value = graphs.set_pin(graph, arguments)
        details["pinValue"] = value
        return [f"{value['pin']} = {value['value']}"], details
    if operation == "dsl.write":
        details["dsl"] = graphs.write_dsl(blueprint, graph, ops.text(arguments, "code"))
        return [f"Graph {graph.get_name()} aus DSL geschrieben und kompiliert"], details
    raise ops.OpsError("unreal.blueprint_operation_unknown", f"Unbekannte Operation {operation}.")


# Der Adapter sending pro Teilauftrag einen eigenen Kommandonamen, so wie es der frühere
# Vertrag vorsah. Diese Weiterleitungen halten diesen Vertrag, ohne ihn zu verbiegen.
SUB_OPERATIONS = {
    "blueprint.variable.add": "variable.add",
    "blueprint.variable.remove": "variable.remove",
    "blueprint.graph.create": "graph.create",
    "blueprint.graph.remove": "graph.remove",
    "blueprint.component.add": "component.add",
    "blueprint.component.remove": "component.remove",
    "blueprint.component.set": "component.set",
    "blueprint.node.add": "node.add",
    "blueprint.node.remove": "node.remove",
    "blueprint.pin.connect": "pin.connect",
    "blueprint.pin.disconnect": "pin.disconnect",
    "blueprint.pin.set": "pin.set",
    "blueprint.node.types": "node.types",
    "blueprint.variable.default": "variable.default",
    "blueprint.event.override": "event.override",
    "blueprint.dsl.read": "dsl.read",
    "blueprint.dsl.write": "dsl.write",
    "blueprint.dsl.docs": "dsl.docs",
}


def _sub_operation_handler(sub_operation):
    def handler(arguments, context):
        merged = dict(arguments or {})
        merged.setdefault("operation", sub_operation)
        return op_blueprint_edit(merged, context)

    return handler


for _command_name, _sub_operation in SUB_OPERATIONS.items():
    ops.operation(_command_name, f"Blueprint-Teilauftrag {_sub_operation}.")(
        _sub_operation_handler(_sub_operation))


TEMPLATES = {
    "gameMode": {
        "assetName": "BP_MissionGameMode",
        "parentClass": "GameModeBase",
        "variables": [("objectiveCount", "int", "0"), ("missionActive", "bool", "false"),
                      ("dayLength", "float", "1200")],
        "graphs": ["BeginMission"],
    },
    "playerCharacter": {
        "assetName": "BP_PlayerCharacter",
        "parentClass": "Character",
        "variables": [("health", "float", "100"), ("cash", "int", "0"),
                      ("currentVehicle", "string", "")],
        "graphs": ["EnterVehicle"],
    },
    "npc": {
        "assetName": "BP_NPC_Citizen",
        "parentClass": "Character",
        "variables": [("alertLevel", "float", "0"), ("dialogueId", "string", "")],
        "graphs": ["ReactToPlayer"],
    },
    "questObjective": {
        "assetName": "DT_QuestObjective",
        "parentClass": "DataAsset",
        "variables": [("title", "string", ""), ("targetCount", "int", "1"),
                      ("rewardCash", "int", "500")],
        "graphs": [],
    },
    "questComponent": {
        "assetName": "BPC_QuestTracker",
        "parentClass": "ActorComponent",
        "variables": [("activeQuest", "string", ""), ("progress", "float", "0")],
        "graphs": ["TickProgress"],
    },
}


@ops.operation("blueprint.template", "Legt vordefinierte Baupläne an: gameMode, playerCharacter, npc, questObjective, questComponent.")
def op_blueprint_template(arguments, context):
    which = ops.text(arguments, "template")
    if which not in TEMPLATES:
        raise ops.OpsError("unreal.template_unknown",
                           "Baupläne sind: " + ", ".join(sorted(TEMPLATES)))
    spec = TEMPLATES[which]
    folder = ops.map_folder_for(ops.text(arguments, "folder", "/Game/Blueprints/Mission"))
    name = ops.text(arguments, "assetName") or spec["assetName"]
    target = f"{folder}/{name}"
    existing = ops.load_asset(target) if ops.asset_exists(target) else None
    if existing is not None and not ops.flag(arguments, "replace", False):
        raise ops.OpsError("unreal.asset_exists",
                           f"{target} existiert bereits. Mit replace wird ergänzt, nicht gelöscht.")
    # Vorhandene Assets werden weiterverwendet. Löschen und Neuanlegen desselben Pfads
    # hinterlässt in dieser Engineversion ungültige Referenzen und bringt den Editor beim
    # Speichern mit der Assertion Object->IsValidLowLevel() zum Absturz.
    blueprint = existing if existing is not None else create_blueprint(
        name, folder, _parent_class(spec["parentClass"]))
    library = unreal.BlueprintEditorLibrary
    created_variables, refused_variables, defaults = [], [], []
    for variable_name, kind, default in spec["variables"]:
        if variable_name in own_variable_names(blueprint):
            created_variables.append(f"{variable_name} (bereits vorhanden)")
            continue
        try:
            if bool(library.add_member_variable(blueprint, variable_name, make_pin_type(kind))):
                created_variables.append(f"{variable_name} ({kind})")
                if default:
                    defaults.append((variable_name, default))
            else:
                refused_variables.append(f"{variable_name}: von der Engine abgelehnt")
        except ops.OpsError as error:
            refused_variables.append(f"{variable_name}: {error.message}")
        except BaseException as error:
            refused_variables.append(f"{variable_name}: {type(error).__name__}: {error}")
    template_notes = []
    created_graphs, refused_graphs = [], []
    for graph_name in spec["graphs"]:
        if graph_name in ops._names(library.list_graph_names, blueprint):
            created_graphs.append(f"{graph_name} (bereits vorhanden)")
            continue
        try:
            library.add_function_graph(blueprint, graph_name)
            created_graphs.append(graph_name)
        except BaseException as error:
            refused_graphs.append(f"{graph_name}: {type(error).__name__}")
    status = ""
    saved = ops.save_asset(target, blueprint)
    # Datenklassen und Bauteile lässt diese Engineversion über Python lange in der
    # Kompilierung laufen. Kompiliert wird deshalb nur bei den drei Klassen, deren
    # Kompilierung im laufenden Betrieb geprüft wurde, oder auf ausdrückliche Anforderung.
    auto_compile = which in ("gameMode", "playerCharacter", "npc")
    if ops.flag(arguments, "compile", auto_compile):
        try:
            compiled = bool(library.compile_blueprint(blueprint))
            status = "fehlerfrei" if compiled else attribute_status(blueprint)
        except BaseException as error:
            status = f"Kompilierung nicht möglich: {type(error).__name__}"
    else:
        status = "nicht kompiliert; mit compile=true ausdrücklich anfordern"
    if defaults and status == "fehlerfrei":
        applied = [name for name, value in defaults if set_variable_default(blueprint, name, value)]
        if applied:
            ops.save_asset(target, blueprint)
            template_notes.append("Standardwerte gesetzt: " + ", ".join(applied))
    game_mode_note = set_as_default_game_mode(target) if which == "gameMode" else None
    result = ops.blueprint_summary(blueprint)
    result.update({
        "assetPath": target,
        "template": which,
        "parentClass": spec["parentClass"],
        "variablesAdded": created_variables,
        "variablesRefused": refused_variables,
        "graphsAdded": created_graphs,
        "graphsRefused": refused_graphs,
        "compileStatus": status,
        "notes": template_notes,
        "saved": saved,
        "existsOnDisk": ops.asset_exists(target),
        "defaultGameMode": game_mode_note,
        "operationId": ops.text(arguments, "operationId"),
    })
    return result


def set_variable_default(blueprint, variable_name, value):
    """Setzt den Standardwert über die erzeugte Klasse, soweit die Engine ihn freigibt."""
    try:
        generated = unreal.BlueprintEditorLibrary.generated_class(blueprint)
        default = unreal.get_default_object(generated) if generated is not None else None
        if default is None:
            return False
        try:
            current = default.get_editor_property(variable_name)
        except BaseException:
            current = None
        default.set_editor_property(variable_name, graphs.coerce(current, value) if current is not None else value)
        return True
    except BaseException:
        return False


def set_as_default_game_mode(asset_path):
    """Setzt den Spielmodus in Config/DefaultEngine.ini und liest ihn zurück."""
    generated = f"{asset_path}.{os.path.basename(asset_path)}_C"
    try:
        config = os.path.join(os.path.abspath(str(unreal.Paths.project_config_dir())), "DefaultEngine.ini")
    except BaseException as error:
        return {"set": False, "reason": f"Konfigurationsordner nicht bestimmbar: {error}"}
    values = {"GameDefaultMap": None, "EditorStartupMap": None}
    section = "/Script/EngineSettings.GameMapsSettings"
    verified = False
    try:
        verified = ops.write_ini_values(config, section, {"GameMode": generated,
                                                          "DefaultGameMode": generated})
    except BaseException as error:
        return {"set": False, "reason": f"{type(error).__name__}: {error}", "value": generated}
    return {"set": bool(verified), "file": config, "value": generated, "readBackVerified": bool(verified)}
