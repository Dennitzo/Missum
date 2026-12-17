# SPDX-License-Identifier: MIT
"""Landschaften: aus einer Höhenkarte anlegen, umformen, lesen und mit einem Material versehen.

UE 5.8 hat keinen Python-Aufruf, der eine Landschaft anlegt. Missum bedient deshalb den Dialog
"Neue Landschaft > Aus Datei importieren" über die Slate-Steuerung (unreal_ui), genau so wie ein
Mensch, nur ohne Maus: Modus wählen, Datei eintragen, Importieren drücken. Die Einstellungen
(Ort, Maßstab, Material) setzt Missum direkt am Einstellungsobjekt des Landschaftsmodus.

Eine vorhandene Landschaft wird ohne Oberfläche umgeformt: die Höhen kommen als RG-kodiertes PNG
(R = oberes, G = unteres Byte der 16-Bit-Höhe) in ein Renderziel und von dort mit Epics
LandscapeImportHeightmapFromRenderTarget in die Landschaft. Die Höhenkarten selbst erzeugt und
rechnet der Missum-Adapter außerhalb des Editors.
"""

import math
import os
import time
import uuid

import unreal

import unreal_ops as ops
import unreal_toolsets as toolsets
import unreal_ui as ui


OBJECT_TOOLS = "editor_toolset.toolsets.object.ObjectTools"
DEFAULT_FOLDER = "/Game/MissumGenerated/Landscape"

# Beschriftungen der Oberfläche in den Sprachen, in denen Missum den Editor antrifft.
MODE_MENU_HINTS = ("modus", "mode")
MODE_LANDSCAPE = ("Landschaft", "Landscape")
MODE_SELECT = ("Auswahl", "Select", "Selection")
MANAGE_TAB = ("Verwalten", "Manage")
NEW_TOOL = ("Neu", "New")
IMPORT_FROM_FILE = ("Aus Datei importieren", "Import from File")
HEIGHTMAP_FILE = ("Höhenkartendatei", "Heightmap File")
IMPORT_BUTTON = ("Importieren", "Import")


# ---------------------------------------------------------------------------
# Lesen
# ---------------------------------------------------------------------------

def landscapes(world=None):
    world = world or ops.current_world()
    if world is None:
        return []
    found = []
    for actor in unreal.GameplayStatics.get_all_actors_of_class(world, unreal.LandscapeProxy):
        if actor is not None and isinstance(actor, unreal.Landscape):
            found.append(actor)
    return found


def find_landscape(arguments, required=True):
    items = landscapes()
    wanted = ops.text(arguments, "landscape") or ops.text(arguments, "actorName")
    if wanted:
        lowered = wanted.lower()
        for actor in items:
            if lowered in (actor.get_name().lower(), actor.get_actor_label().lower()):
                return actor
        raise ops.OpsError("unreal.landscape_unknown",
                           f"Keine Landschaft {wanted}. Vorhanden: {', '.join(a.get_actor_label() for a in items) or 'keine'}.")
    if not items:
        if required:
            raise ops.OpsError("unreal.landscape_missing",
                               "Die Karte hat keine Landschaft. unreal.landscape operation=create legt eine an.")
        return None
    return items[0]


def _int(actor, name, default=0):
    try:
        return int(actor.get_editor_property(name))
    except BaseException:
        return default


def describe(actor):
    origin, extent = actor.get_actor_bounds(False)
    scale = actor.get_actor_scale3d()
    components = actor.get_components_by_class(unreal.LandscapeComponent)
    location = actor.get_actor_location()
    resolution_x = int(round(extent.x * 2.0 / max(scale.x, 1e-3))) + 1
    resolution_y = int(round(extent.y * 2.0 / max(scale.y, 1e-3))) + 1
    per_side = max(1, int(round(math.sqrt(max(len(components), 1)))))
    quads = _int(actor, "component_size_quads") or (resolution_x - 1) // per_side
    material = actor.get_editor_property("landscape_material")
    layers = []
    try:
        layers = [str(layer.get_editor_property("name")) for layer in (actor.get_edit_layers_bp() or [])]
    except BaseException:
        pass
    return {
        "name": actor.get_name(), "label": actor.get_actor_label(),
        "location": ops.vector_dict(location), "scale": ops.vector_dict(scale),
        "resolution": [resolution_x, resolution_y],
        "components": len(components), "componentQuads": quads,
        "center": ops.vector_dict(unreal.Vector(origin.x, origin.y, location.z)),
        "sizeMeters": [round(extent.x * 2 / 100.0, 1), round(extent.y * 2 / 100.0, 1)],
        "heightRangeMeters": [round((origin.z - extent.z) / 100.0, 1), round((origin.z + extent.z) / 100.0, 1)],
        "boundsMin": ops.vector_dict(unreal.Vector(origin.x - extent.x, origin.y - extent.y, origin.z - extent.z)),
        "boundsMax": ops.vector_dict(unreal.Vector(origin.x + extent.x, origin.y + extent.y, origin.z + extent.z)),
        "material": material.get_path_name().split(".")[0] if material is not None else None,
        "editLayers": layers,
        # Höhenformel des Imports: z = Ort.z + (Wert - 32768) / 128 * Maßstab.z
        "heightFormula": "z_cm = location.z + (value16 - 32768) * scale.z / 128",
    }


@ops.operation("landscape.read", "Landschaften der Karte: Größe, Auflösung, Höhenbereich, Material, Ebenen; optional Höhen an Punkten.")
def op_landscape_read(arguments, context):
    items = landscapes()
    report = {"landscapes": [describe(actor) for actor in items], "count": len(items)}
    points = arguments.get("points")
    if items and isinstance(points, list) and points:
        report["samples"] = sample_heights(items[0], points[:64])
    if not items:
        report["nextStep"] = ("Keine Landschaft. unreal.landscape operation=create mit generate (Höhenkarte nach "
                              "Beschreibung) oder heightmap (vorhandene PNG/RAW-Datei).")
    return report


def sample_heights(actor, points):
    """Höhe der Landschaft an Punkten in Metern ([x, y] oder {x, y}); Linienzug von weit oben nach unten.

    Meter wie bei Heightmap-Merkmalen und PCG-Mitte: in cm verwechselte der Agent die Einheiten und las
    Höhen am falschen Ort. Ergebnis enthält z in Metern und zCm für Actor-Platzierungen.
    """
    origin, extent = actor.get_actor_bounds(False)
    top = origin.z + extent.z + 10000.0
    bottom = origin.z - extent.z - 10000.0
    samples = []
    for point in points:
        if isinstance(point, dict):
            x, y = float(point.get("x", 0.0)) * 100.0, float(point.get("y", 0.0)) * 100.0
        elif isinstance(point, (list, tuple)) and len(point) >= 2:
            x, y = float(point[0]) * 100.0, float(point[1]) * 100.0
        else:
            continue
        height = None
        try:
            # Weltkontext ist die Welt, nicht die Landschaft: ignore_self würde sonst genau sie ausblenden.
            hit = unreal.SystemLibrary.line_trace_single(ops.current_world(), unreal.Vector(x, y, top),
                                                         unreal.Vector(x, y, bottom),
                                                         unreal.TraceTypeQuery.TRACE_TYPE_QUERY1, True, [],
                                                         unreal.DrawDebugTrace.NONE, False)
            if hit is not None:
                fields = hit.to_tuple()
                if fields and fields[0]:
                    height = float(fields[4].z)
        except BaseException:
            height = None
        samples.append({"x": round(x / 100.0, 2), "y": round(y / 100.0, 2),
                        "z": None if height is None else round(height / 100.0, 2),
                        "zCm": None if height is None else round(height, 1)})
    return samples


# ---------------------------------------------------------------------------
# Einstellungsobjekt des Landschaftsmodus
# ---------------------------------------------------------------------------

def ui_settings_path():
    for item in unreal.ObjectIterator(unreal.Object):
        try:
            if item.get_class().get_name() == "LandscapeEditorObject" and "Default__" not in item.get_path_name():
                return item.get_path_name()
        except BaseException:
            continue
    return ""


def object_tool(tool, payload):
    library = toolsets.registry()
    if library is None:
        raise ops.OpsError("unreal.toolsets_unavailable", "ToolsetRegistry ist nicht geladen.")
    result = library.execute_tool(OBJECT_TOOLS, tool, __import__("json").dumps(payload, ensure_ascii=False))
    error = str(getattr(result, "error", "") or "") if result is not None else "kein Ergebnis"
    if error:
        raise ops.OpsError("unreal.landscape_settings", f"{tool}: {error[:500]}")
    raw = str(getattr(result, "value", "") or "")
    import json
    try:
        value = json.loads(raw).get("returnValue") if raw else None
    except ValueError:
        value = raw
    if isinstance(value, str):
        try:
            value = json.loads(value)
        except ValueError:
            pass
    return value


def set_settings(path, values):
    import json
    return object_tool("set_properties", {"instance": {"refPath": path}, "values": json.dumps(values)})


def get_settings(path, names):
    return object_tool("get_properties", {"instance": {"refPath": path}, "properties": list(names)}) or {}


# ---------------------------------------------------------------------------
# Anlegen über den Dialog
# ---------------------------------------------------------------------------

def _in_landscape_mode(nodes):
    return bool(ui.find(nodes, MANAGE_TAB, role="checkbox") and ui.find(nodes, IMPORT_BUTTON + NEW_TOOL, role="checkbox",
                                                                          include_disabled=True))


def _mode_button(nodes):
    for node in nodes:
        if node["role"] not in ("button", "combobox") or not node["visible"]:
            continue
        texts = " ".join(node["texts"]).lower()
        if any(hint in texts for hint in MODE_MENU_HINTS) or any(name.lower() == texts.strip() for name in MODE_LANDSCAPE):
            return node
    return None


def switch_mode(context, record, entries, stage):
    """Generator: öffnet das Modusmenü der Werkzeugleiste und wählt einen Eintrag."""
    record["stage"] = stage
    nodes = ui.snapshot(context)
    button = _mode_button(nodes)
    if button is None:
        raise ops.OpsError("unreal.ui_target_unknown", "Das Modusmenü der Werkzeugleiste wurde nicht gefunden.")
    # Nur Einträge des frisch aufgeklappten Menüs zählen: „Auswahl“ hieß sonst auch das Hauptmenü und der
    # Modusknopf selbst; ein dort geöffnetes Menü blieb offen und hielt die Editorwelt an.
    before = {node["ref"] for node in nodes if node.get("ref")}
    baseline = len(ui.windows())
    ui.click(button)
    yield 0.4
    entry = yield from ui.wait_for(
        context, record, stage,
        lambda items: ui.find([item for item in items if item.get("ref") not in before], entries,
                              role=("generic", "menuitem", "button")),
        timeout=8.0)
    ui.click(entry)
    yield 0.6
    yield from ui.close_menus(context, baseline)


def _water_material(folder):
    path = folder.rstrip("/") + "/M_Wasser"
    if unreal.EditorAssetLibrary.does_asset_exist(path):
        return unreal.load_asset(path)
    tools = unreal.AssetToolsHelpers.get_asset_tools()
    material = tools.create_asset("M_Wasser", folder, unreal.Material, unreal.MaterialFactoryNew())
    library = unreal.MaterialEditingLibrary
    color = library.create_material_expression(material, unreal.MaterialExpressionConstant3Vector, -400, 0)
    color.set_editor_property("constant", unreal.LinearColor(0.015, 0.06, 0.09, 1.0))
    library.connect_material_property(color, "", unreal.MaterialProperty.MP_BASE_COLOR)
    for value, prop, y in ((0.04, unreal.MaterialProperty.MP_ROUGHNESS, 150), (1.0, unreal.MaterialProperty.MP_SPECULAR, 250)):
        constant = library.create_material_expression(material, unreal.MaterialExpressionConstant, -400, y)
        constant.set_editor_property("r", value)
        library.connect_material_property(constant, "", prop)
    library.recompile_material(material)
    unreal.EditorAssetLibrary.save_loaded_asset(material)
    return material


def place_water(landscape, level_meters):
    """Ebene Wasserfläche über die ganze Landschaft in Höhe level_meters; das Gelände verdeckt sie außerhalb der Mulden."""
    world = ops.current_world()
    origin, extent = landscape.get_actor_bounds(False)
    z = landscape.get_actor_location().z + level_meters * 100.0
    existing = [actor for actor in unreal.GameplayStatics.get_all_actors_of_class(world, unreal.StaticMeshActor)
                if actor.get_actor_label() == "Wasser"]
    actor = existing[0] if existing else ops.actor_subsystem().spawn_actor_from_class(
        unreal.StaticMeshActor, unreal.Vector(origin.x, origin.y, z), unreal.Rotator(pitch=0.0, yaw=0.0, roll=0.0))
    component = actor.static_mesh_component
    component.set_static_mesh(unreal.load_asset("/Engine/BasicShapes/Plane"))
    component.set_collision_profile_name("NoCollision")
    actor.set_actor_location(unreal.Vector(origin.x, origin.y, z), False, False)
    actor.set_actor_scale3d(unreal.Vector(extent.x * 2.0 / 100.0, extent.y * 2.0 / 100.0, 1.0))
    actor.set_actor_label("Wasser")
    world_package = world.get_outermost().get_name()
    folder = world_package.rpartition("/")[0] + "/Materials"
    try:
        component.set_material(0, _water_material(folder))
    except BaseException:
        pass
    ops.mark_world_dirty(world)
    return {"actor": "Wasser", "levelMeters": level_meters, "zCm": round(z, 1),
            "note": "Ebene Wasserfläche ohne Kollision über die ganze Landschaft; sichtbar nur, wo das Gelände tiefer liegt."}


def native_subsystem():
    """UE 5.9 bringt LandscapeEditorSubsystem mit: Landschaften entstehen ohne den Dialog des Landschaftsmodus."""
    kind = getattr(unreal, "LandscapeEditorSubsystem", None)
    if kind is None or not hasattr(kind, "create_landscape"):
        return None
    try:
        return unreal.get_editor_subsystem(kind)
    except BaseException:
        return None


def _png_size(path):
    try:
        with open(path, "rb") as stream:
            head = stream.read(24)
        if head[:8] == b"\x89PNG\r\n\x1a\n":
            return int.from_bytes(head[16:20], "big"), int.from_bytes(head[20:24], "big")
    except OSError:
        pass
    return None


def create_native(subsystem, heightmap, location, xy_scale, z_scale, material):
    """Flache Landschaft in der Auflösung der Höhenkarte anlegen und die Datei in die Ebene "Layer" laden."""
    size = _png_size(heightmap)
    if size is None and heightmap.lower().endswith((".r16", ".raw")):
        side = int(round((os.path.getsize(heightmap) / 2) ** 0.5))
        size = (side, side)
    if size is None:
        raise ops.OpsError("unreal.landscape_heightmap_invalid", "Die Höhenkarte ist kein 16-Bit-PNG, .r16 oder .raw.")
    counts = [max(1, int(round((side - 1) / 63.0))) for side in size]
    exact = all(count * 63 + 1 == side for count, side in zip(counts, size))
    layout = {"componentCount": counts, "quadsPerSection": 63, "sectionsPerComponent": 1,
              "resolution": [count * 63 + 1 for count in counts], "heightmap": list(size), "resampled": not exact}
    try:
        created = subsystem.create_landscape(unreal.Vector(location[0], location[1], location[2]), unreal.Rotator(0.0, 0.0, 0.0),
                                             unreal.Vector(xy_scale, xy_scale, z_scale),
                                             unreal.IntPoint(counts[0], counts[1]), 1, 63, material)
    except BaseException as error:
        raise ops.OpsError("unreal.landscape_create_failed", f"create_landscape: {str(error)[:600]}")
    if created is None:
        raise ops.OpsError("unreal.landscape_create_failed", "create_landscape lieferte keine Landschaft.")
    try:
        subsystem.import_heightmap_from_file(created, "Layer", heightmap.replace("\\", "/"), not exact, False)
    except BaseException as error:
        try:
            subsystem.delete_landscape(created)
        except BaseException:
            pass
        raise ops.OpsError("unreal.landscape_heightmap_invalid", f"Die Höhenkarte wurde abgelehnt: {str(error)[:600]}")
    return created, layout


@ops.operation("landscape.create", "Legt eine Landschaft aus einer Höhenkarte an (UE 5.9 nativ, davor über den Dialog Neue Landschaft).")
def op_landscape_create(arguments, context):
    native = native_subsystem()
    if native is None:
        ui.require()
    heightmap = ops.text(arguments, "heightmapPath")
    if not heightmap or not os.path.isfile(heightmap):
        raise ops.OpsError("unreal.landscape_heightmap_missing", "Die Höhenkarte fehlt oder ist keine Datei.")
    if ops.flag(arguments, "playInEditor", False) or ops.current_world() is None:
        raise ops.OpsError("unreal.landscape_no_world", "Keine bearbeitbare Editorwelt offen.")
    before = {actor.get_name() for actor in landscapes()}
    if before and not ops.flag(arguments, "additional", False):
        raise ops.OpsError("unreal.landscape_exists",
                           f"Die Karte hat schon eine Landschaft ({', '.join(sorted(before))}). Umformen mit "
                           "operation=heightmap; eine zweite nur mit additional=true.")
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    xy_scale = float(ops.number(arguments, "xyScale", 100.0) or 100.0)
    z_scale = float(ops.number(arguments, "zScale", 100.0) or 100.0)
    location = ops.vector_from(arguments, "location") if arguments.get("location") is not None else (0.0, 0.0, 0.0)
    material_path = ops.text(arguments, "material")
    material = None
    if material_path:
        material = ops.load_asset(ops.resolve_asset_path(material_path, what="Material"))
        if material is None or not isinstance(material, unreal.MaterialInterface):
            raise ops.OpsError("unreal.material_unknown", f"{material_path} ist kein Material.")
    label = ops.text(arguments, "label")
    if native is not None:
        created, layout = create_native(native, heightmap, location, xy_scale, z_scale, material)
        if label:
            created.set_actor_label(label)
        report = describe(created)
        report["route"] = "LandscapeEditorSubsystem"
        report["settings"] = layout
        if arguments.get("waterLevel") is not None:
            report["water"] = place_water(created, float(arguments["waterLevel"]))
        report["nextStep"] = ("Prüfen mit unreal.view.capture (actorName der Landschaft, views iso und top). Material "
                              "mit unreal.landscape operation=material, Höhen nachbessern mit operation=heightmap.")
        return {"landscape": report, "operationId": operation_id, "state": "completed"}
    record = {"command": "landscape.create", "timeout": 240.0}

    def job():
        record["stage"] = "Oberfläche vorbereiten"
        if ui.ensure_observer(context):
            yield 0.4
        nodes = ui.snapshot(context)
        if not _in_landscape_mode(nodes):
            yield from switch_mode(context, record, MODE_LANDSCAPE, "Landschaftsmodus wählen")
        yield from ui.wait_for(context, record, "Landschaftsmodus", _in_landscape_mode, timeout=15.0)
        nodes = ui.snapshot(context)
        new_tool = ui.find(nodes, NEW_TOOL, role="checkbox")
        if new_tool is not None and "unchecked" in new_tool["flags"]:
            ui.click(new_tool)
            yield 0.4
        choice = yield from ui.wait_for(context, record, "Aus Datei importieren",
                                        lambda items: ui.find(items, IMPORT_FROM_FILE, role="checkbox"), timeout=10.0)
        if "checked" not in choice["flags"] or "unchecked" in choice["flags"]:
            ui.click(choice)
            yield 0.5
        path = ui_settings_path()
        if not path:
            raise ops.OpsError("unreal.landscape_settings", "Das Einstellungsobjekt des Landschaftsmodus fehlt.")
        # Ohne Material bleibt die Liste kurz und der Knopf Importieren sichtbar; das Material kommt danach an den Actor.
        set_settings(path, {"newLandscape_Material": None, "importLandscape_HeightmapFilename": "",
                            "newLandscape_Location": {"x": location[0], "y": location[1], "z": location[2]},
                            "newLandscape_Rotation": {"pitch": 0.0, "yaw": 0.0, "roll": 0.0},
                            "newLandscape_Scale": {"x": xy_scale, "y": xy_scale, "z": z_scale}})
        yield 0.4
        record["stage"] = "Höhenkarte eintragen"
        nodes = ui.snapshot(context)
        anchor = ui.find(nodes, HEIGHTMAP_FILE, role=("generic", "text"))
        field = ui.following(nodes, anchor, "textbox") if anchor is not None else None
        if field is not None:
            inner = ui.following(nodes, field, "textbox", limit=2)
            if inner is not None and inner["parent"] == field["ref"]:
                field = inner
        if field is None:
            raise ops.OpsError("unreal.ui_target_unknown", "Das Feld für die Höhenkartendatei wurde nicht gefunden.")
        # Type hängt an vorhandenen Text an: Feld fokussieren, alles markieren, dann überschreiben.
        ui.click(field)
        yield 0.15
        ui.call("PressKey", {"Key": "Ctrl+A"})
        ui.type_into(field, heightmap.replace("\\", "/"), submit=True)
        yield 0.8
        state = get_settings(path, ["importLandscape_HeightmapImportResult", "importLandscape_HeightmapErrorMessage",
                                    "newLandscape_ComponentCount", "newLandscape_QuadsPerSection",
                                    "newLandscape_SectionsPerComponent"])
        typed = str((get_settings(path, ["importLandscape_HeightmapFilename"]) or {}).get("importLandscape_HeightmapFilename") or "")
        if typed.replace("\\", "/").lower() != heightmap.replace("\\", "/").lower():
            raise ops.OpsError("unreal.landscape_heightmap_invalid",
                               f"Das Dateifeld enthält '{typed[:200]}' statt der Höhenkarte; die Eingabe kam nicht sauber an.")
        if str(state.get("importLandscape_HeightmapImportResult")) == "Error":
            raise ops.OpsError("unreal.landscape_heightmap_invalid",
                               "Die Höhenkarte wurde abgelehnt: " + str(state.get("importLandscape_HeightmapErrorMessage")))
        set_settings(path, {"newLandscape_Scale": {"x": xy_scale, "y": xy_scale, "z": z_scale}})
        yield 0.3
        button = yield from ui.wait_for(context, record, "Importieren drücken",
                                        lambda items: ui.find(items, IMPORT_BUTTON, role="button"), timeout=10.0)
        ui.click(button)
        record["stage"] = "Landschaft wird erzeugt"
        deadline = time.monotonic() + 180.0
        created = None
        while created is None:
            yield 0.5
            fresh = [actor for actor in landscapes() if actor.get_name() not in before]
            if fresh and fresh[0].get_components_by_class(unreal.LandscapeComponent):
                created = fresh[0]
            elif time.monotonic() > deadline:
                raise ops.OpsError("unreal.landscape_create_failed", "Nach dem Import erschien keine Landschaft.")
        yield 1.0
        try:
            yield from switch_mode(context, record, MODE_SELECT, "Auswahlmodus")
        except ops.OpsError:
            pass
        if label:
            created.set_actor_label(label)
        if material is not None:
            created.set_editor_property("landscape_material", material)
        report = describe(created)
        report["settings"] = state
        if arguments.get("waterLevel") is not None:
            # Die Vorschau färbt alles unter waterLevel blau; ohne Wasserfläche wäre der See nur eine Mulde.
            report["water"] = place_water(created, float(arguments["waterLevel"]))
        report["nextStep"] = ("Prüfen mit unreal.view.capture (actorName der Landschaft, views iso und top). Material "
                              "mit unreal.landscape operation=material, Höhen nachbessern mit operation=heightmap.")
        return {"landscape": report}

    return ui.start_job(context, operation_id, job(), record)


# ---------------------------------------------------------------------------
# Umformen einer vorhandenen Landschaft
# ---------------------------------------------------------------------------

@ops.operation("landscape.heightmap", "Schreibt eine Höhenkarte (RG-kodiertes PNG) in eine vorhandene Landschaft.")
def op_landscape_heightmap(arguments, context):
    actor = find_landscape(arguments)
    path = ops.text(arguments, "rgPath")
    if not path or not os.path.isfile(path):
        raise ops.OpsError("unreal.landscape_heightmap_missing", "Die aufbereitete Höhenkarte (rgPath) fehlt.")
    world = ops.current_world()
    report = describe(actor)
    width, height = report["resolution"]
    texture = unreal.RenderingLibrary.import_file_as_texture2d(world, path.replace("\\", "/"))
    if texture is None:
        raise ops.OpsError("unreal.landscape_heightmap_invalid", "Die Höhenkarte ließ sich nicht laden.")
    texture.set_editor_property("srgb", False)
    texture.set_editor_property("filter", unreal.TextureFilter.TF_NEAREST)
    # Unkomprimiert, sonst zerstört die Blockkompression die beiden Höhenbytes.
    texture.set_editor_property("compression_settings", unreal.TextureCompressionSettings.TC_VECTOR_DISPLACEMENTMAP)
    if (texture.blueprint_get_size_x(), texture.blueprint_get_size_y()) != (width, height):
        raise ops.OpsError("unreal.landscape_resolution",
                           f"Die Höhenkarte hat {texture.blueprint_get_size_x()}×{texture.blueprint_get_size_y()} Pixel, "
                           f"die Landschaft {width}×{height}.")
    target = unreal.RenderingLibrary.create_render_target2d(world, width, height,
                                                             unreal.TextureRenderTargetFormat.RTF_RGBA8,
                                                             unreal.LinearColor(0, 0, 0, 1), False)
    canvas, _size, draw_context = unreal.RenderingLibrary.begin_draw_canvas_to_render_target(world, target)
    canvas.draw_texture(texture, unreal.Vector2D(0, 0), unreal.Vector2D(width, height), unreal.Vector2D(0, 0),
                        unreal.Vector2D(1, 1), unreal.LinearColor(1, 1, 1, 1), unreal.BlendMode.BLEND_OPAQUE,
                        0.0, unreal.Vector2D(0.5, 0.5))
    unreal.RenderingLibrary.end_draw_canvas_to_render_target(world, draw_context)
    probe = unreal.RenderingLibrary.read_render_target_raw_pixel(world, target, width // 2, height // 2)
    layer = int(ops.number(arguments, "editLayer", 0) or 0)
    imported = actor.landscape_import_heightmap_from_render_target(target, True, layer)
    if imported:
        # Mit Bearbeitungsebenen landet der Import in der Ebene; sichtbar wird er erst, wenn die Ebenen neu
        # zusammengeführt sind. Ohne diesen Anstoß meldete der Import Erfolg und die Form blieb im Test unverändert.
        merge = getattr(actor, "force_layers_full_update", None)
        if merge is not None:
            merge()
    if not imported:
        raise ops.OpsError("unreal.landscape_heightmap_failed",
                           "Die Landschaft nahm die Höhenkarte nicht an (Ausgabeprotokoll: LandscapeImportHeightmapFromRenderTarget).")
    after = describe(actor)
    return {"landscape": after, "centerValue": int(probe.r) * 256 + int(probe.g),
            "operationId": ops.text(arguments, "operationId"),
            "nextStep": "Mit unreal.view.capture (actorName der Landschaft) prüfen."}


# ---------------------------------------------------------------------------
# Material: vorhandenes zuweisen oder ein Automaterial nach Hang und Höhe bauen
# ---------------------------------------------------------------------------

def _rgb(value, default=None):
    """Farbe als "#RRGGBB" (sRGB, wird linearisiert), [r, g, b] oder {r, g, b} (linear 0..1)."""
    if value is None or value == "":
        return default
    if isinstance(value, str):
        text = value.strip().lstrip("#")
        if len(text) not in (6, 8) or any(c not in "0123456789abcdefABCDEF" for c in text):
            raise ops.OpsError("unreal.landscape_color", f"Farbe {value!r} ist kein #RRGGBB.")
        parts = [int(text[index:index + 2], 16) / 255.0 for index in (0, 2, 4)]
        return [((part + 0.055) / 1.055) ** 2.4 if part > 0.04045 else part / 12.92 for part in parts]
    if isinstance(value, dict):
        return [float(value.get(key, 0.0)) for key in ("r", "g", "b")]
    if isinstance(value, (list, tuple)) and len(value) >= 3:
        return [float(part) for part in value[:3]]
    raise ops.OpsError("unreal.landscape_color", f"Farbe {value!r}: #RRGGBB, [r, g, b] oder {{r, g, b}} angeben.")


def _expression(material, kind, x, y):
    node_class = getattr(unreal, kind, None)
    if node_class is None:
        raise ops.OpsError("unreal.material_expression_unknown", f"{kind} gibt es in dieser Engine nicht.")
    return unreal.MaterialEditingLibrary.create_material_expression(material, node_class, int(x), int(y))


def _connect(source, target, source_output="", target_input=""):
    if not unreal.MaterialEditingLibrary.connect_material_expressions(source, source_output, target, target_input):
        raise ops.OpsError("unreal.material_connect_failed",
                           f"{source.get_class().get_name()} → {target.get_class().get_name()}.{target_input} ließ sich nicht verbinden.")


def _constant(material, value, x, y):
    node = _expression(material, "MaterialExpressionConstant", x, y)
    node.set_editor_property("r", float(value))
    return node


def _mask(material, source, channels, x, y):
    node = _expression(material, "MaterialExpressionComponentMask", x, y)
    for channel in "rgba":
        node.set_editor_property(channel, channel in channels)
    _connect(source, node)
    return node


def _binary(material, kind, a, b, x, y):
    node = _expression(material, kind, x, y)
    _connect(a, node, "", "A")
    _connect(b, node, "", "B")
    return node


def _saturate(material, source, x, y):
    node = _expression(material, "MaterialExpressionSaturate", x, y)
    _connect(source, node)
    return node


def texture_set(path):
    """Albedo-, Normal- und Rauheitstextur eines Materials oder einer Materialinstanz (etwa einer Megascans-Oberfläche)."""
    asset = ops.load_asset(ops.resolve_asset_path(path, what="Material oder Textur"))
    if asset is None:
        raise ops.OpsError("unreal.asset_unknown", f"{path} wurde nicht gefunden.")
    if isinstance(asset, unreal.Texture):
        return {"albedo": asset}
    found = {}
    textures = []
    try:
        if isinstance(asset, unreal.MaterialInstance):
            for name in unreal.MaterialEditingLibrary.get_texture_parameter_names(asset) or []:
                value = unreal.MaterialEditingLibrary.get_material_instance_texture_parameter_value(asset, name)
                if value is not None:
                    textures.append((str(name).lower() + " " + value.get_name().lower(), value))
    except BaseException:
        textures = []
    if not textures:
        # Importierte Megascans-Oberflächen (glTF) sind Materialien mit festen Texturen statt Parametern.
        try:
            for value in unreal.MaterialEditingLibrary.get_used_textures(asset) or []:
                textures.append((value.get_name().lower(), value))
        except BaseException:
            pass
    for name, value in textures:
        if ("normal" in name or name.endswith("_n") or "_nrm" in name) and "normal" not in found:
            found["normal"] = value
        elif any(word in name for word in ("albedo", "basecolor", "base_color", "base color", "diffuse", "color", "_d"))\
                and "albedo" not in found:
            found["albedo"] = value
        elif any(word in name for word in ("rough", "orm", "arm", "metallicroughness")) and "roughness" not in found:
            found["roughness"] = value
    if "albedo" not in found and textures:
        found["albedo"] = textures[0][1]
    return found


def _layer_color(material, layer, uv, x, y):
    """Farbe und Normale einer Schicht: Textur (aus texture, material) oder feste Farbe."""
    textures = {}
    if layer.get("material") or layer.get("texture"):
        textures = texture_set(layer.get("material") or layer.get("texture"))
    color = None
    normal = None
    if textures.get("albedo") is not None:
        sample = _expression(material, "MaterialExpressionTextureSample", x, y)
        sample.set_editor_property("texture", textures["albedo"])
        _connect(uv, sample, "", "UVs")
        color = sample
        tint = _rgb(layer.get("tint"))
        if tint is not None:
            tint_node = _expression(material, "MaterialExpressionConstant3Vector", x, y + 160)
            tint_node.set_editor_property("constant", unreal.LinearColor(float(tint[0]), float(tint[1]), float(tint[2]), 1.0))
            color = _binary(material, "MaterialExpressionMultiply", sample, tint_node, x + 200, y)
    else:
        rgb = _rgb(layer.get("color"), [0.3, 0.3, 0.3])
        node = _expression(material, "MaterialExpressionConstant3Vector", x, y)
        node.set_editor_property("constant", unreal.LinearColor(float(rgb[0]), float(rgb[1]), float(rgb[2]), 1.0))
        color = node
    if textures.get("normal") is not None:
        sample = _expression(material, "MaterialExpressionTextureSample", x, y + 260)
        sample.set_editor_property("texture", textures["normal"])
        sample.set_editor_property("sampler_type", unreal.MaterialSamplerType.SAMPLERTYPE_NORMAL)
        _connect(uv, sample, "", "UVs")
        normal = sample
    return color, normal, sorted(textures)


@ops.operation("landscape.material", "Weist der Landschaft ein Material zu oder baut ein Automaterial nach Hang und Höhe.")
def op_landscape_material(arguments, context):
    actor = find_landscape(arguments)
    material_path = ops.text(arguments, "material")
    layers = arguments.get("layers")
    if material_path and not layers:
        material = ops.load_asset(ops.resolve_asset_path(material_path, what="Material"))
        if material is None or not isinstance(material, unreal.MaterialInterface):
            raise ops.OpsError("unreal.material_unknown", f"{material_path} ist kein Material.")
        with unreal.ScopedEditorTransaction("Missum Landschaftsmaterial"):
            actor.set_editor_property("landscape_material", material)
        return {"landscape": describe(actor), "material": material.get_path_name().split(".")[0],
                "operationId": ops.text(arguments, "operationId")}
    if not isinstance(layers, list) or not layers:
        raise ops.OpsError("unreal.landscape_material_missing",
                           "material (vorhandenes Material) oder layers (Automaterial: Grundschicht, dann Schichten mit "
                           "slopeMin/heightMin) angeben.")
    # Mit layers ist material der Name des neuen Automaterials (naheliegend gelesen); ohne beides der Standardname.
    name = (ops.text(arguments, "name") or (material_path.rstrip("/").split("/")[-1].split(".")[0] if material_path else "")
            or "M_" + (actor.get_actor_label() or "Landscape").replace(" ", "_") + "_Auto")
    folder = ops.text(arguments, "folder") or DEFAULT_FOLDER
    asset_path = f"{folder.rstrip('/')}/{name}"
    if unreal.EditorAssetLibrary.does_asset_exist(asset_path):
        if not ops.flag(arguments, "replace", True):
            raise ops.OpsError("unreal.asset_exists", f"{asset_path} existiert schon.")
        unreal.EditorAssetLibrary.delete_asset(asset_path)
    tools = unreal.AssetToolsHelpers.get_asset_tools()
    material = tools.create_asset(name, folder.rstrip("/"), unreal.Material, unreal.MaterialFactoryNew())
    if material is None:
        raise ops.OpsError("unreal.material_create_failed", f"{asset_path} ließ sich nicht anlegen.")
    world_position = _expression(material, "MaterialExpressionWorldPosition", -2200, 0)
    planar = _mask(material, world_position, "rg", -2000, 0)
    height = _mask(material, world_position, "b", -2000, 300)
    normal_ws = _expression(material, "MaterialExpressionVertexNormalWS", -2200, 600)
    up = _mask(material, normal_ws, "b", -2000, 600)
    side_weight = None
    used = []
    color = normal = None
    for index, layer in enumerate(layers[:6]):
        if not isinstance(layer, dict):
            continue
        y = index * 700
        tiling = max(0.05, float(layer.get("tiling", 4.0)))  # Meter je Texturwiederholung
        uv = _binary(material, "MaterialExpressionDivide", planar, _constant(material, tiling * 100.0, -1800, y + 80),
                     -1600, y)
        layer_color, layer_normal, maps = _layer_color(material, layer, uv, -1300, y)
        if layer.get("slopeMin") is not None and index > 0 and maps and not layer.get("topProjection"):
            # Hangschichten von der Seite projizieren (X- und Y-Wand, nach Normale gemischt): von oben projiziert
            # zieht sich jede Textur an steilen Flanken zu Streifen.
            if side_weight is None:
                ax = _expression(material, "MaterialExpressionAbs", -1900, 800)
                _connect(_mask(material, normal_ws, "r", -2000, 800), ax)
                ay = _expression(material, "MaterialExpressionAbs", -1900, 900)
                _connect(_mask(material, normal_ws, "g", -2000, 900), ay)
                total = _binary(material, "MaterialExpressionAdd", ax, ay, -1750, 850)
                total = _binary(material, "MaterialExpressionAdd", total, _constant(material, 0.001, -1900, 960), -1650, 850)
                side_weight = _binary(material, "MaterialExpressionDivide", ax, total, -1550, 850)
            scale = _constant(material, tiling * 100.0, -1800, y + 240)
            uv_x = _binary(material, "MaterialExpressionDivide", _mask(material, world_position, "gb", -1800, y + 160),
                           scale, -1600, y + 160)
            uv_y = _binary(material, "MaterialExpressionDivide", _mask(material, world_position, "rb", -1800, y + 320),
                           scale, -1600, y + 320)
            color_x, normal_x, _ = _layer_color(material, layer, uv_x, -1300, y + 160)
            color_y, normal_y, _ = _layer_color(material, layer, uv_y, -1300, y + 320)
            blended = _expression(material, "MaterialExpressionLinearInterpolate", -1050, y + 200)
            _connect(color_y, blended, "", "A")
            _connect(color_x, blended, "", "B")
            _connect(side_weight, blended, "", "Alpha")
            layer_color = blended
            if normal_x is not None and normal_y is not None:
                blended_normal = _expression(material, "MaterialExpressionLinearInterpolate", -1050, y + 360)
                _connect(normal_y, blended_normal, "", "A")
                _connect(normal_x, blended_normal, "", "B")
                _connect(side_weight, blended_normal, "", "Alpha")
                layer_normal = blended_normal
            maps = maps + ["sideProjection"]
        alpha = None
        x = -900
        slope_min = layer.get("slopeMin")
        if slope_min is not None and index > 0:
            # Hang in Grad: Normale.z fällt von 1 (eben) auf cos(Winkel). Weiche Kante über blend Grad.
            blend = max(1.0, float(layer.get("blend", 6.0)))
            low = math.cos(math.radians(min(89.0, float(slope_min) + blend)))
            high = math.cos(math.radians(max(0.0, float(slope_min) - blend)))
            ramp = _binary(material, "MaterialExpressionSubtract", _constant(material, high, x - 200, y + 400), up, x, y + 400)
            scaled = _binary(material, "MaterialExpressionMultiply", ramp,
                             _constant(material, 1.0 / max(high - low, 1e-3), x - 200, y + 480), x + 150, y + 400)
            alpha = _saturate(material, scaled, x + 300, y + 400)
        for key, sign in (("heightMin", 1.0), ("heightMax", -1.0)):
            value = layer.get(key)
            if value is None or index == 0:
                continue
            blend = max(10.0, float(layer.get("heightBlend", 5.0)) * 100.0)
            offset = _binary(material, "MaterialExpressionSubtract", height,
                             _constant(material, float(value) * 100.0, x - 200, y + 560), x, y + 560)
            scaled = _binary(material, "MaterialExpressionMultiply", offset,
                             _constant(material, sign / blend, x - 200, y + 620), x + 150, y + 560)
            part = _saturate(material, scaled, x + 300, y + 560)
            alpha = part if alpha is None else _binary(material, "MaterialExpressionMultiply", alpha, part, x + 450, y + 480)
        if color is None:
            color, normal = layer_color, layer_normal
        else:
            if alpha is None:
                alpha = _constant(material, float(layer.get("amount", 0.5)), x + 300, y + 400)
            mixed = _expression(material, "MaterialExpressionLinearInterpolate", x + 650, y)
            _connect(color, mixed, "", "A")
            _connect(layer_color, mixed, "", "B")
            _connect(alpha, mixed, "", "Alpha")
            color = mixed
            if layer_normal is not None or normal is not None:
                flat = _expression(material, "MaterialExpressionConstant3Vector", x + 400, y + 260)
                flat.set_editor_property("constant", unreal.LinearColor(0.0, 0.0, 1.0, 1.0))
                normal_mix = _expression(material, "MaterialExpressionLinearInterpolate", x + 650, y + 260)
                _connect(normal or flat, normal_mix, "", "A")
                _connect(layer_normal or flat, normal_mix, "", "B")
                _connect(alpha, normal_mix, "", "Alpha")
                normal = normal_mix
        used.append({"name": layer.get("name") or f"Schicht {index + 1}", "maps": maps,
                     "rule": {key: layer.get(key) for key in ("slopeMin", "heightMin", "heightMax") if layer.get(key) is not None}
                     or ("Grundschicht" if index == 0 else "fester Anteil")})
    unreal.MaterialEditingLibrary.connect_material_property(color, "", unreal.MaterialProperty.MP_BASE_COLOR)
    if normal is not None:
        unreal.MaterialEditingLibrary.connect_material_property(normal, "", unreal.MaterialProperty.MP_NORMAL)
    roughness = _constant(material, float(ops.number(arguments, "roughness", 0.85) or 0.85), -300, -200)
    unreal.MaterialEditingLibrary.connect_material_property(roughness, "", unreal.MaterialProperty.MP_ROUGHNESS)
    unreal.MaterialEditingLibrary.recompile_material(material)
    unreal.EditorAssetLibrary.save_loaded_asset(material)
    ops.forget_asset_names()
    with unreal.ScopedEditorTransaction("Missum Landschaftsmaterial"):
        actor.set_editor_property("landscape_material", material)
    return {"landscape": describe(actor), "material": asset_path, "layers": used,
            "operationId": ops.text(arguments, "operationId"),
            "nextStep": "Mit unreal.view.capture prüfen: Hänge und Höhenlagen sollten die passende Schicht zeigen."}
