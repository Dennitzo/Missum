# SPDX-License-Identifier: MIT
"""PCG (Procedural Content Generation): Graphen lesen, aus einem Rezept bauen und in der Karte erzeugen.

pcg.scatter baut den häufigsten Graphen selbst: Landschaft abtasten, nach Hang (und Höhe) filtern,
ausdünnen, drehen und skalieren, Meshes gewichtet setzen. Ein PCG-Volumen trägt den Graphen über
die Landschaft (oder einen Ausschnitt) und erzeugt die Instanzen. Für alles Weitere stehen Epics
PCGToolset (über unreal.toolset) und seine Skill-Anleitung bereit; pcg.read nennt beides.
"""

import math
import time
import uuid

import unreal

import unreal_ops as ops
import unreal_scene as scene
import unreal_toolsets as toolsets
import unreal_ui as ui


DEFAULT_FOLDER = "/Game/MissumGenerated/PCG"
PCG_SKILL = "/PCGToolset/Skills/Skill_PCGGraphGeneration.Skill_PCGGraphGeneration_C"


def _require():
    if not hasattr(unreal, "PCGGraph"):
        raise ops.OpsError("unreal.pcg_unavailable", "Das PCG-Plugin ist nicht aktiv. unreal.project operation=plugin "
                                                    "plugin=PCG, dann Neustart.")


def _registry():
    return unreal.AssetRegistryHelpers.get_asset_registry()


def _graphs(limit=60):
    found = []
    try:
        class_path = unreal.TopLevelAssetPath("/Script/PCG", "PCGGraph")
        for data in _registry().get_assets_by_class(class_path, True) or []:
            found.append(str(data.package_name))
    except BaseException:
        pass
    return sorted(found)[:limit]


def _components(world):
    items = []
    for actor in unreal.GameplayStatics.get_all_actors_of_class(world, unreal.Actor):
        try:
            components = actor.get_components_by_class(unreal.PCGComponent)
        except BaseException:
            continue
        for component in components or []:
            graph = None
            try:
                graph = component.get_graph()
            except BaseException:
                pass
            items.append((actor, component, graph))
    return items


def _instances(actor):
    total, meshes = 0, {}
    for component in actor.get_components_by_class(unreal.InstancedStaticMeshComponent) or []:
        count = component.get_instance_count()
        total += count
        mesh = component.get_editor_property("static_mesh")
        key = mesh.get_path_name().split(".")[0] if mesh else "?"
        meshes[key] = meshes.get(key, 0) + count
    return total, meshes


def _graph_structure(graph):
    nodes = []
    for node in graph.get_editor_property("nodes") or []:
        settings = node.get_settings()
        nodes.append({"name": node.get_name(),
                      "type": settings.get_class().get_name().replace("PCG", "").replace("Settings", "") if settings else "?",
                      "in": [str(pin.properties.label) for pin in node.get_editor_property("input_pins")][:8],
                      "out": [str(pin.properties.label) for pin in node.get_editor_property("output_pins")][:8]})
    edges = []
    try:
        for edge in graph.get_all_edges() or []:
            edges.append(f"{edge.input_pin.node.get_name()}.{edge.input_pin.properties.label} → "
                         f"{edge.output_pin.node.get_name()}.{edge.output_pin.properties.label}")
    except BaseException:
        edges = []
    return {"nodes": nodes, "edges": edges[:80]}


@ops.operation("pcg.read", "PCG-Graphen im Projekt, PCG-Komponenten der Karte, Aufbau eines Graphen.")
def op_pcg_read(arguments, context):
    _require()
    world = ops.current_world()
    report = {"graphs": _graphs(), "inMap": []}
    for actor, component, graph in _components(world):
        total, meshes = _instances(actor)
        report["inMap"].append({"actor": actor.get_actor_label(), "graph": graph.get_path_name().split(".")[0] if graph else None,
                                "instances": total, "meshes": meshes})
    path = ops.text(arguments, "graph")
    if path:
        graph = ops.load_asset(ops.resolve_asset_path(path, what="PCG-Graph"))
        if graph is None or not isinstance(graph, unreal.PCGGraph):
            raise ops.OpsError("unreal.pcg_graph_unknown", f"{path} ist kein PCG-Graph.")
        report["structure"] = _graph_structure(graph)
    report["epic"] = {"toolset": toolsets.has_toolset("PCGToolset"),
                      "skill": PCG_SKILL,
                      "hint": "Freie Graphen: unreal.toolset toolset=PCGToolset (CreateGraph, AddNode, ConnectNodePins, "
                              "GetNativeNodeSchema …). Werkzeuge erst mit unreal.toolset operation=describe toolset=PCGToolset ansehen."}
    report["nextStep"] = "Pflanzen, Steine, Bäume streuen: unreal.landscape operation=scatter mit meshes."
    return report


def _add(graph, settings_class, x, y):
    node, settings = graph.add_node_of_type(settings_class)
    try:
        node.set_editor_property("position_x", int(x))
        node.set_editor_property("position_y", int(y))
    except BaseException:
        pass
    return node, settings


def _link(graph, source, source_pin, target, target_pin):
    edge = graph.add_edge(source, source_pin, target, target_pin)
    if edge is None:
        raise ops.OpsError("unreal.pcg_edge_failed", f"{source.get_name()}.{source_pin} → {target.get_name()}.{target_pin}")


def _mesh_entries(meshes):
    entries = []
    for item in meshes[:16]:
        path = item.get("mesh") if isinstance(item, dict) else item
        weight = int(item.get("weight", 1)) if isinstance(item, dict) else 1
        mesh = ops.load_asset(ops.resolve_asset_path(str(path), what="Static Mesh"))
        if mesh is None or not isinstance(mesh, unreal.StaticMesh):
            raise ops.OpsError("unreal.asset_unknown", f"{path} ist kein Static Mesh.")
        entry = unreal.PCGMeshSelectorWeightedEntry()
        descriptor = entry.get_editor_property("descriptor")
        descriptor.set_editor_property("static_mesh", mesh)
        entry.set_editor_property("descriptor", descriptor)
        entry.set_editor_property("weight", max(1, weight))
        entries.append((entry, mesh.get_path_name().split(".")[0], weight))
    if not entries:
        raise ops.OpsError("unreal.pcg_meshes_missing", "meshes fehlt: Liste von Static-Mesh-Pfaden oder {mesh, weight}.")
    return entries


def build_scatter_graph(graph, arguments):
    """Baut den Streugraphen in einen leeren Graphen; gibt eine Beschreibung der Stufen zurück."""
    stages = []
    inp, out = graph.get_input_node(), graph.get_output_node()
    land, land_settings = _add(graph, unreal.PCGGetLandscapeSettings, -900, 0)
    sampler, sampler_settings = _add(graph, unreal.PCGSurfaceSamplerSettings, -600, 0)
    density = float(ops.number(arguments, "density", 0.02) or 0.02)  # je Quadratmeter
    sampler_settings.set_editor_property("points_per_squared_meter", max(0.0001, min(10.0, density)))
    spacing = float(ops.number(arguments, "spacing", 0) or 0)
    extent = max(10.0, spacing * 50.0) if spacing > 0 else 50.0
    sampler_settings.set_editor_property("point_extents", unreal.Vector(extent, extent, extent))
    sampler_settings.set_editor_property("looseness", float(ops.number(arguments, "looseness", 1.0) or 1.0))
    if arguments.get("seed") is not None:
        sampler_settings.set_editor_property("seed", int(ops.number(arguments, "seed", 1)))
    _link(graph, land, "Out", sampler, "Surface")
    _link(graph, inp, "In", sampler, "Bounding Shape")
    stages.append(f"Landschaft abtasten: {density} Punkte/m² im Volumen")
    last = sampler
    slope = ops.number(arguments, "maxSlope", None)
    if slope is not None:
        normal, normal_settings = _add(graph, unreal.PCGNormalToDensitySettings, -350, 0)
        normal_settings.set_editor_property("normal", unreal.Vector(0, 0, 1))
        normal_settings.set_editor_property("strength", 1.0)
        filt, filt_settings = _add(graph, unreal.PCGDensityFilterSettings, -150, 0)
        filt_settings.set_editor_property("lower_bound", math.cos(math.radians(max(0.0, min(89.0, float(slope))))))
        filt_settings.set_editor_property("upper_bound", 1.0)
        _link(graph, last, "Out", normal, "In")
        _link(graph, normal, "Out", filt, "In")
        last = filt
        stages.append(f"nur Hänge bis {float(slope):.0f}°")
    heights = scene.scatter_heights(arguments)
    if heights["minCm"] is not None or heights["maxCm"] is not None:
        band, band_settings = _add(graph, unreal.PCGAttributeFilteringRangeSettings, -50, 0)
        _height_band(band_settings, heights["minCm"], heights["maxCm"])
        _link(graph, last, "Out", band, "In")
        last, last_pin = band, "InsideFilter"
        stages.append(heights["text"])
    else:
        last_pin = "Out"
    if spacing > 0:
        prune, _ = _add(graph, unreal.PCGSelfPruningSettings, 50, 0)
        _link(graph, last, last_pin, prune, "In")
        last, last_pin = prune, "Out"
        stages.append(f"Mindestabstand etwa {spacing} m")
    transform, transform_settings = _add(graph, unreal.PCGTransformPointsSettings, 250, 0)
    scale = arguments.get("scale") or [0.8, 1.25]
    low, high = (float(scale[0]), float(scale[-1])) if isinstance(scale, (list, tuple)) else (float(scale), float(scale))
    transform_settings.set_editor_property("uniform_scale", True)
    transform_settings.set_editor_property("scale_min", unreal.Vector(low, low, low))
    transform_settings.set_editor_property("scale_max", unreal.Vector(high, high, high))
    align = ops.flag(arguments, "alignToSurface", False)
    transform_settings.set_editor_property("absolute_rotation", not align)
    tilt = float(ops.number(arguments, "tilt", 0) or 0)
    # Nur Schlüsselwörter: Epics Python-Konstruktor heißt Rotator(roll, pitch, yaw). Positionsargumente
    # drehten hier früher zufällig um den Nickwinkel 0–360°, und die Hälfte der Bäume stand kopf.
    yaw_max = 360.0 if ops.flag(arguments, "randomYaw", True) else 0.0
    transform_settings.set_editor_property("rotation_min", unreal.Rotator(pitch=-tilt, yaw=0.0, roll=-tilt))
    transform_settings.set_editor_property("rotation_max", unreal.Rotator(pitch=tilt, yaw=yaw_max, roll=tilt))
    sink = float(ops.number(arguments, "sink", 0) or 0) * 100.0  # Meter in den Boden
    if sink:
        transform_settings.set_editor_property("offset_min", unreal.Vector(0, 0, -sink))
        transform_settings.set_editor_property("offset_max", unreal.Vector(0, 0, -sink))
    _link(graph, last, last_pin, transform, "In")
    stages.append(f"Größe {low}–{high}, " + ("an Oberfläche ausgerichtet" if align else "aufrecht") + ", zufällig gedreht")
    spawner, spawner_settings = _add(graph, unreal.PCGStaticMeshSpawnerSettings, 500, 0)
    entries = _mesh_entries(arguments.get("meshes") or [])
    selector = spawner_settings.get_editor_property("mesh_selector_parameters")
    selector.set_editor_property("mesh_entries", [entry for entry, _, _ in entries])
    _link(graph, transform, "Out", spawner, "In")
    _link(graph, spawner, "Out", out, "Out")
    stages.append("Meshes: " + ", ".join(f"{path.rpartition('/')[2]}×{weight}" for _, path, weight in entries))
    return stages, [path for _, path, _ in entries]


def _height_band(settings, low_cm, high_cm):
    """Filtert Punkte nach ihrer Weltposition Z ($Position.Z) zwischen low_cm und high_cm."""
    selector = settings.get_editor_property("target_attribute")
    selector.import_text("PCGBegin($Position.Z)PCGEnd")
    settings.set_editor_property("target_attribute", selector)
    for key, value in (("min_threshold", low_cm if low_cm is not None else -1.0e9),
                       ("max_threshold", high_cm if high_cm is not None else 1.0e9)):
        threshold = settings.get_editor_property(key)
        threshold.set_editor_property("use_constant_threshold", True)
        threshold.set_editor_property("inclusive", True)
        constant = threshold.get_editor_property("attribute_types")
        constant.set_editor_property("type", unreal.PCGMetadataTypes.DOUBLE)
        constant.set_editor_property("double_value", float(value))
        threshold.set_editor_property("attribute_types", constant)
        settings.set_editor_property(key, threshold)


def _area(arguments):
    """Mitte und Größe (cm) des Volumens: angegeben oder die erste Landschaft."""
    center = arguments.get("center")
    size = arguments.get("size")
    if center is not None and size is not None:
        cx, cy, cz = ops.vector_from(arguments, "center")
        sx, sy, _ = ops.scale_from(arguments, "size")
        return unreal.Vector(cx * 100.0, cy * 100.0, cz * 100.0), (sx * 100.0, sy * 100.0)
    world = ops.current_world()
    for actor in unreal.GameplayStatics.get_all_actors_of_class(world, unreal.LandscapeProxy):
        origin, extent = actor.get_actor_bounds(False)
        return origin, (extent.x * 2.0, extent.y * 2.0)
    raise ops.OpsError("unreal.pcg_area_missing", "Keine Landschaft in der Karte; center und size (Meter) angeben.")


@ops.operation("pcg.scatter", "Streut Meshes per PCG über die Landschaft (Dichte, Hang, Abstand, Größe) und erzeugt sie.")
def op_pcg_scatter(arguments, context):
    _require()
    name = ops.text(arguments, "name") or "PCG_Scatter"
    safe = "".join(char if char.isalnum() or char == "_" else "_" for char in name)
    folder = (ops.text(arguments, "folder") or DEFAULT_FOLDER).rstrip("/")
    asset_path = f"{folder}/{safe}"
    if unreal.EditorAssetLibrary.does_asset_exist(asset_path):
        if not ops.flag(arguments, "replace", True):
            raise ops.OpsError("unreal.asset_exists", f"{asset_path} existiert schon.")
        unreal.EditorAssetLibrary.delete_asset(asset_path)
    graph = unreal.AssetToolsHelpers.get_asset_tools().create_asset(safe, folder, unreal.PCGGraph, unreal.PCGGraphFactory())
    if graph is None:
        raise ops.OpsError("unreal.pcg_create_failed", f"{asset_path} ließ sich nicht anlegen.")
    stages, meshes = build_scatter_graph(graph, arguments)
    unreal.EditorAssetLibrary.save_loaded_asset(graph)
    ops.forget_asset_names()
    world = ops.current_world()
    center, (size_x, size_y) = _area(arguments)
    label = ops.text(arguments, "label") or safe
    for actor in unreal.GameplayStatics.get_all_actors_of_class(world, unreal.Actor):
        if actor.get_actor_label() == label and actor.get_components_by_class(unreal.PCGComponent):
            actor.get_components_by_class(unreal.PCGComponent)[0].cleanup_local(True)
            unreal.get_editor_subsystem(unreal.EditorActorSubsystem).destroy_actor(actor)
    with unreal.ScopedEditorTransaction("Missum PCG-Streuung"):
        volume = unreal.get_editor_subsystem(unreal.EditorActorSubsystem).spawn_actor_from_class(
            unreal.PCGVolume, unreal.Vector(center.x, center.y, center.z))
        volume.set_actor_label(label)
        # Das Volumen ist ein Würfel mit 200 Einheiten Kantenlänge; hoch genug für jede Geländehöhe.
        volume.set_actor_scale3d(unreal.Vector(size_x / 200.0, size_y / 200.0, 1000.0))
        component = volume.get_components_by_class(unreal.PCGComponent)[0]
        component.set_graph(graph)
        component.set_editor_property("generation_trigger", unreal.PCGComponentGenerationTrigger.GENERATE_ON_DEMAND)
        if arguments.get("seed") is not None:
            component.set_editor_property("seed", int(ops.number(arguments, "seed", 1)))
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    record = {"command": "pcg.scatter", "timeout": 180.0, "_timeoutCode": "unreal.pcg_timeout",
              "_timeoutMessage": "PCG wurde nicht rechtzeitig fertig."}

    def job():
        # Ein offen gebliebenes Editormenü hält die Welt an; PCG bliebe dann ohne Meldung bei 0 Instanzen.
        try:
            yield from ui.close_menus(context, 1)
        except BaseException:
            pass
        generate(component)
        started = time.monotonic()
        last, stable = -1, None
        while time.monotonic() - started < 170.0:
            yield 0.5
            total, _ = _instances(volume)
            if total > 0 and total == last:
                stable = stable or time.monotonic()
                if time.monotonic() - stable > 1.5:
                    break
            elif total == 0 and time.monotonic() - started > 20.0:
                break
            else:
                stable = None
            last = total
        total, per_mesh = _instances(volume)
        report = {"graph": asset_path, "actor": label, "stages": stages, "instances": total, "perMesh": per_mesh,
                  "area": {"center": ops.vector_dict(center), "sizeMeters": [round(size_x / 100.0, 1), round(size_y / 100.0, 1)]},
                  "nextStep": "Mit unreal.view.capture prüfen (views iso/top, actorName der Landschaft). Dichte oder Hang "
                              "ändern: denselben Aufruf mit anderen Werten (ersetzt Graph und Volumen)."}
        heights = scene.scatter_heights(arguments)
        if heights["waterCm"] is not None:
            report["water"] = {"levelMeters": round(heights["waterCm"] / 100.0, 2),
                               "note": "Unter Wasser und am Ufer wird nichts gesetzt (avoidWater=false hebt das auf, shore ändert den Abstand)."}
        if total == 0:
            generated = bool(component.get_editor_property("generated"))
            report["generated"] = generated
            report["hint"] = (("Keine Instanz entstanden: Dichte zu klein, maxSlope oder minHeight/maxHeight zu streng oder das "
                               "Volumen liegt nicht über der Landschaft.") if generated else
                              ("PCG hat nicht gerechnet (Editorwelt angehalten?). Offene Editormenüs oder Dialoge mit "
                               "unreal.ui operation=snapshot prüfen und schließen, dann operation=regenerate."))
        return report

    return ui.start_job(context, operation_id, job(), record)


PENDING_GENERATIONS = []


def generate(component):
    """Stößt die Erzeugung an. UE 5.9 hat PCGComponent.generate aus Python entfernt; dort plant
    PCGEditorSubsystem.ExecuteGraphInstance sie ein und die Editor-Ticks führen sie aus."""
    direct = getattr(component, "generate", None) or getattr(component, "generate_local", None)
    if direct is not None:
        direct(True)
        return "PCGComponent.generate"
    import unreal_toolsets as toolsets
    for toolset in ("PCGEditorSubsystem", "PCGToolset"):
        if toolsets.has_toolset(toolset):
            result = toolsets.start(toolset, "ExecuteGraphInstance", {"executionSource": {"refPath": component.get_path_name()}})
            error = str(getattr(result, "error", "") or "")
            if error:
                raise ops.OpsError("unreal.pcg_generate_failed", error[:800])
            # Das Ergebnisobjekt bis zum Ende behalten, sonst gilt die Erzeugung als aufgegeben.
            PENDING_GENERATIONS.append(result)
            del PENDING_GENERATIONS[:-8]
            return toolset + ".ExecuteGraphInstance"
    raise ops.OpsError("unreal.pcg_generate_unavailable",
                       "Dieser Editor bietet weder PCGComponent.generate noch PCGEditorSubsystem.ExecuteGraphInstance.")


@ops.operation("pcg.generate", "Erzeugt einen PCG-Actor neu (oder räumt ihn mit cleanup=true ab).")
def op_pcg_generate(arguments, context):
    _require()
    label = ops.text(arguments, "actor") or ops.text(arguments, "actorName")
    world = ops.current_world()
    matches = [(actor, component) for actor, component, _ in _components(world)
               if not label or actor.get_actor_label() == label or actor.get_name() == label]
    if not matches:
        raise ops.OpsError("unreal.pcg_actor_unknown", f"Kein PCG-Actor {label}." if label else "Kein PCG-Actor in der Karte.")
    done = []
    for actor, component in matches[:8]:
        if ops.flag(arguments, "cleanup", False):
            component.cleanup_local(True)
        else:
            generate(component)
        done.append(actor.get_actor_label())
    return {"actors": done, "cleanup": ops.flag(arguments, "cleanup", False),
            "nextStep": "Ergebnis nach 1–3 s mit unreal.landscape operation=pcgRead (Instanzen) oder unreal.view.capture prüfen."}
