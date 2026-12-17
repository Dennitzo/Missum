# SPDX-License-Identifier: MIT
"""Szenenaufbau des Missum-Unreal-Kanals: Actors setzen, streuen, entfernen und die Karte lesen.

Setzen ist hier mehr als ein Aufruf je Actor: eine Liste von Objekten in einem Schritt, auf Wunsch
auf den Boden gestellt und in einen Outliner-Ordner gelegt. Streuen verteilt Assets zufällig, aber
wiederholbar über eine Fläche. Beides läuft in einer Editor-Transaktion (ein Strg+Z nimmt den Schritt
zurück) und merkt sich die betroffenen Actors als Ziel der nächsten Aufnahme.

Die Geometrie (Stichproben, Abstandsraster, Standregel) kommt ohne Engine aus und ist im Selbsttest
abgedeckt.
"""

import hashlib
import math
import random
import re

import unreal

import unreal_ops as ops
import unreal_views as views


WATER_CLASSES = ("WaterBody", "WaterBodyLake", "WaterBodyRiver", "WaterBodyOcean", "WaterBodyCustom")


def water_level_cm(world=None):
    """Höhe (cm) der höchsten Wasserfläche der Karte: der von landscape.create angelegte Actor „Wasser“
    oder ein Wasserkörper des Water-Plugins. None ohne Wasser."""
    level = None
    for actor in unreal.GameplayStatics.get_all_actors_of_class(world or ops.current_world(), unreal.Actor):
        label = actor.get_actor_label().lower()
        if not (label.startswith("wasser") or label.startswith("water") or actor.get_class().get_name() in WATER_CLASSES):
            continue
        if actor.get_class().get_name() not in WATER_CLASSES and not isinstance(actor, unreal.StaticMeshActor):
            continue
        z = actor.get_actor_location().z
        level = z if level is None else max(level, z)
    return level


def scatter_heights(arguments):
    """Höhenband der Streuung in cm: minHeight/maxHeight (Meter, Weltkoordinaten) und das Wasser der
    Karte mit Uferabstand shore (Meter, Vorgabe 1). avoidWater=false streut auch unter Wasser."""
    low = ops.number(arguments, "minHeight", None)
    high = ops.number(arguments, "maxHeight", None)
    low_cm = float(low) * 100.0 if low is not None else None
    high_cm = float(high) * 100.0 if high is not None else None
    parts = []
    water = water_level_cm() if ops.flag(arguments, "avoidWater", True) else None
    if water is not None:
        shore = float(ops.number(arguments, "shore", 1.0) or 0.0)
        floor = water + shore * 100.0
        if low_cm is None or floor > low_cm:
            low_cm = floor
            parts.append(f"Wasser bei {water / 100.0:.1f} m, Ufer {shore:g} m frei")
    if low_cm is not None:
        parts.insert(0, f"ab {low_cm / 100.0:.1f} m Höhe")
    if high_cm is not None:
        parts.append(f"bis {high_cm / 100.0:.1f} m Höhe")
    return {"minCm": low_cm, "maxCm": high_cm, "waterCm": water, "text": "nur " + ", ".join(parts) if parts else ""}


MAX_PLACE_ITEMS = 100
COVERED_NOTE = ("coveredBy: über dem Standplatz liegt weitere Geometrie (Dach, Baumkrone oder ein Hügel, in dem der "
                "Actor steckt). Für die oberste Fläche position.z weglassen.")
MAX_SCATTER_ACTORS = 400
MAX_SCATTER_INSTANCES = 5000
GROUND_LAYERS = 6
TRACE_DEPTH = 500000.0
READ_LIMIT_DEFAULT = 60
PRIMITIVE_ALIASES = {
    "würfel": "cube", "wuerfel": "cube", "box": "cube", "quader": "cube", "block": "cube",
    "kugel": "sphere", "ball": "sphere", "ebene": "plane", "fläche": "plane", "flaeche": "plane",
    "zylinder": "cylinder", "säule": "cylinder", "saeule": "cylinder", "kegel": "cone",
}
# Diese Assetklassen haben keinen Actor; die Meldung sagt, wie man sie stattdessen verwendet.
NOT_PLACEABLE = {
    "Texture2D": "Texturen gehören in ein Material (unreal.material create mit texture).",
    "Material": "Materialien werden zugewiesen: unreal.material operation=assign mit actorName.",
    "MaterialInstanceConstant": "Materialien werden zugewiesen: unreal.material operation=assign mit actorName.",
    "MaterialFunction": "Materialfunktionen sind Bausteine für Materialien und stehen nicht in der Karte.",
    "World": "Karten werden geöffnet: unreal.level operation=open.",
}


# ---------------------------------------------------------------------------
# Geometrie ohne Engine
# ---------------------------------------------------------------------------

contact_offset = views.contact_offset


def stable_seed(value):
    """Startwert des Zufalls aus einer Zahl oder einem Text; derselbe Aufruf streut wieder gleich."""
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return int(value)
    return int(hashlib.sha256(str(value or "missum").encode("utf-8")).hexdigest()[:12], 16)


def sample_area(rng, shape, radius, inner_radius=0.0, size=(0.0, 0.0)):
    """Ein zufälliger Punkt (dx, dy) relativ zur Mitte, gleichmäßig über Kreis, Ring oder Rechteck."""
    if shape == "box":
        return (rng.uniform(-size[0] / 2.0, size[0] / 2.0), rng.uniform(-size[1] / 2.0, size[1] / 2.0))
    inner = max(0.0, min(inner_radius, radius))
    distance = math.sqrt(rng.uniform(inner * inner, radius * radius))
    angle = rng.uniform(0.0, 2.0 * math.pi)
    return (distance * math.cos(angle), distance * math.sin(angle))


class SpacingGrid:
    """Hält einen Mindestabstand zwischen Punkten, ohne jeden gegen jeden zu prüfen."""

    def __init__(self, spacing):
        self.spacing = max(float(spacing), 0.0)
        self.cells = {}

    def _cell(self, x, y):
        return (int(math.floor(x / self.spacing)), int(math.floor(y / self.spacing)))

    def free(self, x, y):
        if self.spacing <= 0.0:
            return True
        column, row = self._cell(x, y)
        for other_column in (column - 1, column, column + 1):
            for other_row in (row - 1, row, row + 1):
                for other_x, other_y in self.cells.get((other_column, other_row), ()):
                    if (other_x - x) ** 2 + (other_y - y) ** 2 < self.spacing ** 2:
                        return False
        return True

    def add(self, x, y):
        if self.spacing > 0.0:
            self.cells.setdefault(self._cell(x, y), []).append((x, y))


def name_matcher(value):
    """Prüffunktion für Namensfilter: Leerzeichen heißt UND, a|b nennt Alternativen; None ohne Filter."""
    groups = [[part for part in word.split("|") if part]
              for word in re.split(r"[\s,]+", str(value or "").strip().lower()) if word]
    groups = [group for group in groups if group]
    if not groups:
        return None
    return lambda *texts: _match_groups(groups, texts)


def _match_groups(groups, texts):
    lowered = [str(text or "").lower() for text in texts]
    return all(any(alternative in text for alternative in group for text in lowered) for group in groups)


def rounded(vector, digits=0):
    return {axis: (round(value, digits) if digits else int(round(value))) for axis, value in vector.items()}


# ---------------------------------------------------------------------------
# Lesen aus der Welt
# ---------------------------------------------------------------------------

def editable_world():
    if ops.in_play_session():
        raise ops.OpsError("unreal.pie_running",
                           "Die Spielvorschau läuft; währenddessen gibt es keine bearbeitbare Editorwelt. "
                           "Vorschau beenden (unreal.toolset call EditorAppToolset StopPIE).")
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    return world


def folder_of(actor):
    try:
        value = str(actor.get_folder_path() or "")
    except BaseException:
        return ""
    return "" if value == "None" else value


def mesh_of(actor):
    """Paketpfad des Netzes eines Actors oder ""."""
    try:
        component = actor.get_component_by_class(unreal.StaticMeshComponent)
        mesh = component.get_editor_property("static_mesh") if component is not None else None
        return mesh.get_path_name().split(".", 1)[0] if mesh is not None else ""
    except BaseException:
        return ""


def mesh_bounds(actor):
    """(Unterkante, Oberkante) der Netze eines Actors oder None, wenn er keine hat.

    Nur Netze zählen: Symbolbilder, Auslöser und Lichtkegel eines Blueprints gehören nicht zur Standfläche.
    """
    low, high = None, None
    try:
        components = actor.get_components_by_class(unreal.MeshComponent)
    except BaseException:
        components = []
    for component in components or []:
        try:
            origin, extent, _ = unreal.SystemLibrary.get_component_bounds(component)
        except BaseException:
            continue
        if extent.x <= 0.0 and extent.y <= 0.0 and extent.z <= 0.0:
            continue
        low = origin.z - extent.z if low is None else min(low, origin.z - extent.z)
        high = origin.z + extent.z if high is None else max(high, origin.z + extent.z)
    return None if low is None else (low, high)


class Ground:
    """Bodensuche einer Operation: Strahl nach unten, mit Höhenbereich der Szene als Rückfall."""

    def __init__(self, world, only=None):
        self.world = world
        self.only = name_matcher(only) if only else None
        self.span = None
        self.landed = {}
        self.passed = {}
        self.own = []
        self._standing = {}

    def _stands(self, actor):
        """Steht dieser Actor selbst auf dem Boden (Pflanze, Mast, Stamm), statt etwas zu tragen?"""
        try:
            key = actor.get_path_name()
        except BaseException:
            return False
        if key not in self._standing:
            self._standing[key] = views.stands_on_ground(actor)
        return self._standing[key]

    def _span(self):
        if self.span is None:
            content = [actor for actor in ops.actors_in_world(self.world) if views.shows_content(actor)]
            minimum, maximum, _ = views.bounds_of(content)
            self.span = (100000.0, -100000.0) if minimum is None else (maximum[2] + 2000.0, minimum[2] - 2000.0)
        return self.span

    def _accepts(self, actor):
        if self.only is None:
            if actor is None or not self._stands(actor):
                return True
            names = ops.actor_names(actor) or ("", "", "")
            label = names[1] or names[0]
            self.passed[label] = self.passed.get(label, 0) + 1
            return False
        if actor is None:
            return False
        names = ops.actor_names(actor) or ("", "", "")
        try:
            class_name = actor.get_class().get_name()
        except BaseException:
            class_name = ""
        return self.only(names[0], names[1], class_name, mesh_of(actor))

    def _first(self, x, y, top, bottom, ignored):
        skip = list(ignored)
        for _ in range(GROUND_LAYERS):
            hit = views.ground_height(self.world, x, y, top, bottom, skip)
            if hit is None:
                return None
            if self._accepts(hit["actor"]):
                return hit
            if hit["actor"] is None:
                return None
            skip.append(hit["actor"])
        return None

    def find(self, x, y, start_z=None, ignored=()):
        """Die Fläche, auf der etwas an (x, y) steht: die erste unter start_z, sonst die oberste der Szene."""
        hit = None
        if start_z is not None:
            hit = self._first(x, y, start_z, start_z - TRACE_DEPTH, ignored)
        if hit is None:
            top, bottom = self._span()
            if start_z is None or top > start_z:
                hit = self._first(x, y, top, bottom, ignored)
        return hit

    def note(self, hit):
        label = self.label(hit)
        self.landed[label] = self.landed.get(label, 0) + 1
        return label

    @staticmethod
    def label(hit):
        names = ops.actor_names(hit["actor"]) if hit.get("actor") is not None else None
        return (names[1] or names[0]) if names else "Geometrie ohne Actor"

    def cover(self, x, y, above_z, ignored=()):
        """Was über einer Stelle liegt (Dach, Krone oder der Hügel, in dem sie steckt) oder None."""
        top, _ = self._span()
        if top <= above_z + 20.0:
            return None
        hit = views.ground_height(self.world, x, y, top, above_z + 20.0, list(ignored))
        if hit is None:
            return None
        return {"by": self.label(hit), "heightAbove": int(round(hit["z"] - above_z))}


def passed_note(ground):
    """Pflanzen und schlanke Objekte, unter denen der Boden gesucht wurde, statt auf ihnen zu landen."""
    names = sorted(ground.passed, key=lambda name: -ground.passed[name])
    return ("Nicht als Boden gewertet (Pflanzen, schlanke Objekte): " + ", ".join(names[:6])
            + (f" und {len(names) - 6} weitere" if len(names) > 6 else "") + ". Mit onlyOn lässt sich darauf setzen.")


def settle_on_ground(actor, ground, offset=0.0, align=False, ignored=(), from_top=False):
    """Stellt einen Actor auf die Fläche unter ihm (from_top: auf die oberste Fläche der Szene).

    Liefert den Befund oder None ohne Boden. Liegt über dem Standplatz weitere Geometrie, steht das im
    Befund: der Actor steht dann unter einem Dach oder steckt in einem Hügel.
    """
    location = actor.get_actor_location()
    bounds = mesh_bounds(actor)
    if bounds is None:
        capsule = actor.get_component_by_class(unreal.CapsuleComponent)
        if capsule is not None:
            # PlayerStart und Figuren stehen mit der Kapsel auf dem Boden; steckt sie im Gelände,
            # entsteht beim Spielstart keine Spielfigur und die Kamera bleibt bei (0,0,0).
            half = float(capsule.get_scaled_capsule_half_height())
            hit = ground.find(location.x, location.y, location.z + 2.0 * half + 50.0, [actor] + list(ignored))
            if hit is None:
                return None
            actor.set_actor_location(unreal.Vector(location.x, location.y, hit["z"] + half + 2.0 + offset), False, False)
            return {"z": round(hit["z"], 1), "on": ground.note(hit), "contact": "capsule"}
        # Lichter, Kameras, Töne und leere Actors haben keine Standfläche; ihre Höhe ist gewollt.
        return {"skipped": "kein Netz, Höhe wie angegeben"}
    hit = ground.find(location.x, location.y, None if from_top else bounds[1] + 50.0, [actor] + list(ignored))
    if hit is None:
        return None
    if align:
        yaw = math.radians(actor.get_actor_rotation().yaw)
        try:
            actor.set_actor_rotation(unreal.MathLibrary.make_rot_from_zx(
                unreal.Vector(*hit["normal"]), unreal.Vector(math.cos(yaw), math.sin(yaw), 0.0)), False)
        except BaseException:
            pass
        bounds = mesh_bounds(actor) or bounds
    lift, rule = contact_offset(location.z, bounds[0], bounds[1] - bounds[0])
    actor.set_actor_location(unreal.Vector(location.x, location.y, hit["z"] + lift + offset), False, False)
    found = {"z": round(hit["z"], 1), "on": ground.note(hit), "contact": rule}
    if not from_top:
        covered = ground.cover(location.x, location.y, hit["z"] + bounds[1] - bounds[0], [actor] + list(ignored))
        if covered is not None:
            found["coveredBy"] = covered
    return found


# ---------------------------------------------------------------------------
# Was gesetzt wird
# ---------------------------------------------------------------------------

def names_height(value):
    """True, wenn eine Ortsangabe eine Höhe nennt ({x, y, z}, [x, y, z], "1, 2, 3")."""
    if isinstance(value, dict):
        return any(str(key).lower() == "z" and item is not None for key, item in value.items())
    if isinstance(value, (list, tuple)):
        return len(value) >= 3
    if isinstance(value, str):
        return "z" in value.lower() or len(re.findall(r"[-+]?\d", value)) >= 3
    return False


def read_point(value):
    """(Ort, Höhe genannt) aus einer Ortsangabe in jeder Schreibweise."""
    return ops.vector_from({"point": value}, "point"), names_height(value)


def read_position(item):
    """Ort eines Eintrags: position, location (Unreals eigener Name) oder x/y/z direkt im Eintrag."""
    if isinstance(item, dict):
        for key in ("position", "location"):
            if item.get(key) is not None:
                return read_point(item[key])
        if any(axis in item for axis in ("x", "y", "z")):
            return read_point({axis: item.get(axis) for axis in ("x", "y", "z") if item.get(axis) is not None})
    return (0.0, 0.0, 0.0), False


def resolve_source(item, cache):
    """Wählt, was ein Eintrag setzt: ("asset"|"class", Objekt, Anzeigename, Angaben)."""
    asset_path = next((ops.text(item, key) for key in ("assetPath", "meshPath", "blueprintPath", "asset")
                       if ops.text(item, key)), "")
    primitive = ops.text(item, "primitive").strip().lower()
    class_name = ops.text(item, "actorClass")
    if asset_path.startswith("/Script/"):
        asset_path, class_name = "", asset_path
    if asset_path and "/" not in asset_path and PRIMITIVE_ALIASES.get(asset_path.lower(), asset_path.lower()) in ops.BASIC_SHAPES \
            and asset_path.lower() not in ops.asset_names():
        asset_path, primitive = "", asset_path.lower()
    key = (asset_path.lower(), primitive, class_name)
    if key in cache:
        return cache[key]
    if asset_path:
        path = ops.resolve_asset_path(asset_path, prefer=ops.PLACEABLE_ASSET_CLASSES)
        asset = ops.load_asset(path)
        if asset is None:
            raise ops.OpsError("unreal.asset_missing", f"Das Asset {path} lädt nicht.")
        kind = asset.get_class().get_name()
        if kind in NOT_PLACEABLE:
            raise ops.OpsError("unreal.asset_not_placeable",
                               f"{path} ist ein {kind} und hat keinen Actor. {NOT_PLACEABLE[kind]}")
        info = {"assetPath": path, "class": kind}
        if kind.startswith("FoliageType"):
            mesh = ops.attribute(asset, "mesh")
            if mesh is None:
                raise ops.OpsError("unreal.asset_not_placeable",
                                   f"{path} ist ein {kind} ohne Netz und lässt sich nicht einzeln setzen.")
            info["foliageType"] = asset
            info["note"] = (f"{path.rpartition('/')[2]} ist ein Bewuchstyp; gesetzt wird sein Netz "
                            f"{mesh.get_path_name().split('.', 1)[0]}. Für viele Exemplare unreal.actor scatter.")
            asset = mesh
        source = ("asset", asset, path.rpartition("/")[2], info)
    elif primitive:
        shape = PRIMITIVE_ALIASES.get(primitive, primitive)
        mesh_path = ops.BASIC_SHAPES.get(shape)
        if mesh_path is None:
            raise ops.OpsError("unreal.primitive_unknown",
                               "Grundformen sind " + ", ".join(sorted(ops.BASIC_SHAPES)) + ".")
        mesh = ops.load_asset(mesh_path)
        if mesh is None:
            raise ops.OpsError("unreal.primitive_mesh_missing", f"Die Grundform {mesh_path} fehlt in dieser Engine.")
        source = ("asset", mesh, shape.capitalize(), {"primitive": shape})
    elif class_name:
        wanted = ops.placeable_class(class_name)
        if wanted is None:
            raise ops.OpsError("unreal.class_missing",
                               f"Die Klasse {class_name} wurde nicht gefunden. Engineklassen heißen z. B. PointLight "
                               "oder /Script/Engine.TriggerBox; Blueprints setzt assetPath (/Game/.../BP_Name).")
        source = ("class", wanted, class_name.rpartition(".")[2].rpartition("/")[2], {"actorClass": class_name})
    else:
        raise ops.OpsError("unreal.place_target_required",
                           "Es fehlt, was gesetzt wird: assetPath (Pfad oder Name eines Assets aus unreal.asset search), "
                           "primitive (cube, sphere, plane, cylinder, cone) oder actorClass.")
    cache[key] = source
    return source


def spawn(handler, source, position, angles):
    kind, payload = source[0], source[1]
    location, rotation = ops.make_vector(position), ops.make_rotator(angles)
    if kind == "class":
        created, form = ops.call_any(handler, "spawn_actor_from_class", [(payload, location, rotation)])
    else:
        created, form = ops.call_any(handler, "spawn_actor_from_object", [(payload, location, rotation)])
    return created, form


def unique_labels(world):
    labels = set()
    for actor in ops.actors_in_world(world):
        names = ops.actor_names(actor)
        if names is not None:
            labels.add(names[1])
    return labels


def group_bounds(actors, skip_huge=False):
    minimum, maximum, used = views.bounds_of(actors, skip_huge=skip_huge)
    if minimum is None:
        return None
    return {"center": {axis: int(round((low + high) / 2.0)) for axis, low, high in zip("xyz", minimum, maximum)},
            "sizeCm": {axis: int(round(high - low)) for axis, low, high in zip("xyz", minimum, maximum)}}


def actor_handler():
    handler = ops.actor_subsystem()
    if handler is None:
        raise ops.OpsError("unreal.actor_subsystem_missing", "Der Editor stellt kein EditorActorSubsystem zur Verfügung.")
    return handler


# ---------------------------------------------------------------------------
# Setzen
# ---------------------------------------------------------------------------

@ops.operation("actor.place", "Setzt ein oder mehrere Assets, Grundformen oder Klassen in die Karte, auf Wunsch auf den Boden.")
def op_actor_place(arguments, context):
    handler = actor_handler()
    world = editable_world()
    items = arguments.get("items")
    single = items is None
    if single:
        items = [{}]
    elif isinstance(items, dict):
        items = [items]
    if not isinstance(items, list) or not items or not all(isinstance(item, dict) for item in items):
        raise ops.OpsError("unreal.place_items_invalid",
                           "items ist eine Liste von Objekten, je mit position und bei Bedarf assetPath, rotation, scale, label.")
    if len(items) > MAX_PLACE_ITEMS:
        raise ops.OpsError("unreal.place_too_many",
                           f"{len(items)} Einträge in einem Aufruf; höchstens {MAX_PLACE_ITEMS}. Für viele gleichartige "
                           "Objekte unreal.actor operation=scatter verwenden.")
    shared = {key: value for key, value in arguments.items() if key not in ("items", "operationId", "operation")}
    merged = [dict(shared, **item) for item in items]
    # Erst alles auflösen: ein fehlendes Asset lehnt den Aufruf ab, bevor irgendetwas in der Karte steht.
    cache = {}
    sources = [resolve_source(item, cache) for item in merged]

    ground = None
    placed, reports, failures, notes = [], [], [], []
    labels = None
    with unreal.ScopedEditorTransaction("Missum: Actors setzen"):
        for index, (item, source) in enumerate(zip(merged, sources)):
            position, has_height = read_position(item)
            angles = ops.angles_from(item, "rotation")
            try:
                actor, form = spawn(handler, source, position, angles)
            except ops.OpsError as error:
                actor, form = None, error.message
            if actor is None:
                failures.append({"index": index, "what": source[2],
                                 "error": f"Ein {source[3].get('class', 'Objekt')} ließ sich nicht als Actor setzen ({form})."})
                continue
            scale = ops.scale_from(item)
            if scale != (1.0, 1.0, 1.0):
                try:
                    actor.set_actor_scale3d(ops.make_vector(scale))
                except BaseException:
                    pass
            label = ops.text(item, "label")
            if label:
                if labels is None:
                    labels = unique_labels(world)
                wanted, counter = label, 1
                while wanted in labels:
                    counter += 1
                    wanted = f"{label}_{counter}"
                labels.add(wanted)
                try:
                    actor.set_actor_label(wanted)
                except BaseException as error:
                    notes.append(f"Beschriftung {wanted} nicht angenommen: {error}")
            if "visible" in item:
                ops.set_actor_visible(actor, ops.flag(item, "visible", True))
            folder = ops.text(item, "folder").strip().strip("/")
            if folder:
                try:
                    actor.set_folder_path(folder)
                except BaseException:
                    pass
            entry = {"name": actor.get_name()}
            if ops.flag(item, "snapToGround", False):
                ground = ground or Ground(world, ops.text(item, "onlyOn"))
                found = settle_on_ground(actor, ground, float(ops.number(item, "groundOffset", 0.0)),
                                         ops.flag(item, "alignToGround", False), from_top=not has_height)
                if found is None:
                    entry["groundNote"] = ("Unter dieser Stelle liegt keine Fläche mit Kollision; die Höhe blieb "
                                           "unverändert.")
                elif "skipped" in found:
                    entry["groundNote"] = found["skipped"]
                else:
                    entry["ground"] = found
                    if "coveredBy" in found and COVERED_NOTE not in notes:
                        notes.append(COVERED_NOTE)
            placed.append(actor)
            names = ops.actor_names(actor) or ("", "", "")
            if names[1] and names[1] != names[0]:
                entry["label"] = names[1]
            entry.update({key: value for key, value in source[3].items() if key in ("assetPath", "primitive", "actorClass")})
            entry["location"] = rounded(ops.vector_dict(actor.get_actor_location()), 1)
            if mesh_bounds(actor) is not None:
                try:
                    _, extent = actor.get_actor_bounds(False)
                    entry["sizeCm"] = {"x": int(round(extent.x * 2)), "y": int(round(extent.y * 2)),
                                       "z": int(round(extent.z * 2))}
                except BaseException:
                    pass
            if source[3].get("note") and source[3]["note"] not in notes:
                notes.append(source[3]["note"])
            reports.append(entry)
            last_form = "spawn_actor_from_class" if source[0] == "class" else "spawn_actor_from_object"
    if not placed:
        raise ops.OpsError("unreal.actor_spawn_failed",
                           "Kein Actor wurde gesetzt: " + "; ".join(item["error"] for item in failures[:3]))
    ops.mark_world_dirty(world)
    views.note_touched(world, context, placed)

    if single:
        # Ein einzelner Actor kommt mit vollem Steckbrief zurück, wie ihn actor read liefert.
        report = ops.actor_report(placed[0])
        report.update({key: value for key, value in reports[0].items() if key in ("ground", "groundNote", "assetPath",
                                                                                 "primitive", "actorClass")})
        report["spawnForm"] = str(last_form)
    else:
        report = {"placed": len(placed), "requested": len(items), "actors": reports}
        bounds = group_bounds(placed)
        if bounds:
            report["bounds"] = bounds
        if failures:
            report["failed"] = failures
    if ground is not None and ground.landed:
        report["landedOn"] = dict(sorted(ground.landed.items(), key=lambda entry: -entry[1])[:8])
    if ground is not None and ground.passed:
        report["notGround"] = passed_note(ground)
    if notes:
        report["notes"] = notes
    report["world"] = world.get_path_name()
    report["actorCount"] = len(ops.actors_in_world(world))
    report["operationId"] = ops.text(arguments, "operationId")
    report["message"] = ("Schauspieler gesetzt; die Karte enthält ungespeicherte Änderungen. Ansehen: unreal.view.capture "
                         "mit views (zielt ohne Angabe auf das Gesetzte).")
    return report


# ---------------------------------------------------------------------------
# Streuen
# ---------------------------------------------------------------------------

def scatter_area(world, arguments):
    """Fläche einer Streuung: (Mitte, Form, Radius, Innenradius, Rechteckgröße, Höhe gegeben)."""
    around = ops.text(arguments, "actorName")
    center, has_z = read_point(arguments.get("center"))
    if arguments.get("center") is None:
        if not around:
            raise ops.OpsError("unreal.scatter_area_required",
                               "scatter braucht die Mitte der Fläche: center {x, y} (z nur, wenn es mehrere Ebenen gibt) "
                               "oder actorName für die Umgebung eines Actors; dazu radius in cm.")
        origin, extent = ops.find_actor(world, around).get_actor_bounds(False)
        center, has_z = (origin.x, origin.y, origin.z + extent.z), True
    size = arguments.get("areaSize")
    if size is not None:
        width, depth, _ = ops.vector_from(arguments, "areaSize")
        if width <= 0.0 or depth <= 0.0:
            raise ops.OpsError("unreal.scatter_area_invalid", "areaSize braucht x und y größer als null (cm).")
        return center, "box", max(width, depth) / 2.0, 0.0, (width, depth), has_z
    radius = float(ops.number(arguments, "radius", 1000.0))
    if radius <= 0.0:
        raise ops.OpsError("unreal.scatter_area_invalid", "radius muss größer als null sein (cm).")
    inner = max(0.0, float(ops.number(arguments, "innerRadius", 0.0)))
    if inner >= radius:
        raise ops.OpsError("unreal.scatter_area_invalid", "innerRadius muss kleiner als radius sein.")
    return center, "ring" if inner > 0.0 else "disc", radius, inner, (0.0, 0.0), has_z


def scatter_sources(arguments):
    named = arguments.get("assetPaths")
    if isinstance(named, str):
        named = [part.strip() for part in re.split(r"[,;\n]+", named) if part.strip()]
    entries = [{"assetPath": str(item)} for item in (named or [])]
    if not entries:
        entries = [{key: arguments[key] for key in ("assetPath", "primitive", "actorClass") if arguments.get(key)}]
    cache = {}
    return [resolve_source(entry, cache) for entry in entries]


def footprint(source):
    """Ungefähre Breite eines Assets in cm für den Standardabstand; 0, wenn unbekannt."""
    try:
        bounds = source[1].get_bounds()
        return 2.0 * max(float(bounds.box_extent.x), float(bounds.box_extent.y))
    except BaseException:
        return 0.0


@ops.operation("actor.scatter", "Verteilt Assets zufällig, aber wiederholbar über eine Fläche und stellt sie auf den Boden.")
def op_actor_scatter(arguments, context):
    handler = actor_handler()
    world = editable_world()
    sources = scatter_sources(arguments)
    instanced = [source for source in sources if "foliageType" in source[3]]
    if instanced and len(instanced) != len(sources):
        raise ops.OpsError("unreal.scatter_mixed",
                           "Bewuchstypen (FoliageType) und Netze lassen sich nicht in einem Aufruf mischen; je ein Aufruf.")
    count = int(ops.number(arguments, "count", 12))
    most = MAX_SCATTER_INSTANCES if instanced else MAX_SCATTER_ACTORS
    if count < 1 or count > most:
        raise ops.OpsError("unreal.scatter_count",
                           f"count muss zwischen 1 und {most} liegen."
                           + ("" if instanced else " Für Massenbewuchs (Gras, Unterholz) einen FoliageType streuen: "
                              "unreal.asset search classFilter=foliage; davon gehen bis 5000 Instanzen je Aufruf."))
    center, shape, radius, inner, size, has_z = scatter_area(world, arguments)
    seed = stable_seed(arguments.get("seed") if arguments.get("seed") is not None else ops.text(arguments, "operationId"))
    rng = random.Random(seed)
    scale_low = float(ops.number(arguments, "scaleMin", 1.0))
    scale_high = float(ops.number(arguments, "scaleMax", scale_low))
    if scale_low <= 0.0 or scale_high < scale_low:
        raise ops.OpsError("unreal.scatter_scale", "scaleMin muss größer als null und scaleMax mindestens scaleMin sein.")
    spacing = ops.number(arguments, "minDistance")
    if spacing is None:
        widths = [width for width in (footprint(source) for source in sources) if width > 0.0]
        spacing = 0.5 * (sum(widths) / len(widths)) * (scale_low + scale_high) / 2.0 if widths else 0.0
    spacing = max(0.0, float(spacing))
    snap = ops.flag(arguments, "snapToGround", True)
    align = ops.flag(arguments, "alignToGround", False)
    offset = float(ops.number(arguments, "groundOffset", 0.0))
    max_slope = ops.number(arguments, "maxSlope")
    random_yaw = ops.flag(arguments, "randomYaw", True)
    base_angles = ops.angles_from(arguments, "rotation")
    ground = Ground(world, ops.text(arguments, "onlyOn"))
    band = scatter_heights(arguments) if snap else {"minCm": None, "maxCm": None, "waterCm": None, "text": ""}
    start_z = center[2] + (radius if shape != "box" else max(size) / 2.0) * 0.5 + 500.0 if has_z else None
    grid = SpacingGrid(spacing)
    rejected = {"noGround": 0, "tooSteep": 0, "tooClose": 0, "outsideHeight": 0}
    covered = {}
    points = []
    attempts, limit = 0, count * 40 + 200
    while len(points) < count and attempts < limit:
        attempts += 1
        dx, dy = sample_area(rng, shape, radius, inner, size)
        x, y = center[0] + dx, center[1] + dy
        if not grid.free(x, y):
            rejected["tooClose"] += 1
            continue
        z, normal, landed = center[2], (0.0, 0.0, 1.0), None
        if snap:
            hit = ground.find(x, y, start_z, ground.own)
            if hit is None:
                rejected["noGround"] += 1
                continue
            if max_slope is not None and math.degrees(math.acos(max(-1.0, min(1.0, hit["normal"][2])))) > float(max_slope):
                rejected["tooSteep"] += 1
                continue
            if ((band["minCm"] is not None and hit["z"] < band["minCm"])
                    or (band["maxCm"] is not None and hit["z"] > band["maxCm"])):
                rejected["outsideHeight"] += 1
                continue
            z, normal, landed = hit["z"], hit["normal"], hit
            if start_z is not None:
                above = ground.cover(x, y, z + 100.0, ground.own)
                if above is not None:
                    covered[above["by"]] = covered.get(above["by"], 0) + 1
        grid.add(x, y)
        source = sources[len(points) % len(sources)]
        points.append({"x": x, "y": y, "z": z, "normal": normal, "hit": landed, "source": source,
                       "scale": rng.uniform(scale_low, scale_high),
                       "yaw": rng.uniform(0.0, 360.0) if random_yaw else base_angles[1]})
    if not points:
        raise ops.OpsError("unreal.scatter_empty",
                           "Keine Stelle der Fläche war geeignet: "
                           + ", ".join(f"{key} {value}" for key, value in rejected.items() if value)
                           + ". Fläche (center, radius) prüfen; ohne Boden snapToGround=false und center.z angeben.")
    for point in points:
        if point["hit"] is not None:
            ground.note(point["hit"])

    folder = ops.text(arguments, "folder").strip().strip("/")
    per_asset, placed, result = {}, [], {}
    with unreal.ScopedEditorTransaction("Missum: Assets streuen"):
        if instanced:
            for source in sources:
                transforms = []
                for point in points:
                    if point["source"] is not source:
                        continue
                    rotation = _point_rotation(point, align, base_angles)
                    transforms.append(unreal.Transform(
                        location=unreal.Vector(point["x"], point["y"], point["z"] + offset), rotation=rotation,
                        scale=unreal.Vector(point["scale"], point["scale"], point["scale"])))
                if transforms:
                    unreal.InstancedFoliageActor.add_instances(world, source[3]["foliageType"], transforms)
                    per_asset[source[3]["assetPath"]] = len(transforms)
            result["foliageInstances"] = sum(per_asset.values())
            result["note"] = ("Als Bewuchs-Instanzen gesetzt (ein InstancedFoliageActor, keine einzelnen Actors). "
                              "Zurücknehmen: Strg+Z im Editor oder unreal.actor remove mit foliageType.")
        else:
            if not folder:
                folder = "Missum/Scatter_" + hashlib.sha256(f"{seed}:{ops.text(arguments, 'operationId')}".encode()).hexdigest()[:6]
            prefix = ops.text(arguments, "labelPrefix")
            labels = unique_labels(world) if prefix else set()
            lifts, counter = {}, 0
            for point in points:
                source = point["source"]
                rotation = _point_rotation(point, align, base_angles)
                actor, _ = spawn(handler, source, (point["x"], point["y"], point["z"]),
                                 (rotation.pitch, rotation.yaw, rotation.roll))
                if actor is None:
                    continue
                if abs(point["scale"] - 1.0) > 1e-6:
                    actor.set_actor_scale3d(unreal.Vector(point["scale"], point["scale"], point["scale"]))
                if snap:
                    # Die Standregel je Asset einmal messen; sie skaliert mit dem Maßstab.
                    if id(source) not in lifts:
                        bounds = mesh_bounds(actor)
                        lifts[id(source)] = (0.0 if bounds is None else contact_offset(
                            actor.get_actor_location().z, bounds[0], bounds[1] - bounds[0])[0]) / point["scale"]
                    actor.set_actor_location(unreal.Vector(
                        point["x"], point["y"], point["z"] + lifts[id(source)] * point["scale"] + offset), False, False)
                elif offset:
                    actor.set_actor_location(unreal.Vector(point["x"], point["y"], point["z"] + offset), False, False)
                try:
                    actor.set_folder_path(folder)
                except BaseException:
                    pass
                if prefix:
                    counter += 1
                    wanted = f"{prefix}_{counter:03d}"
                    while wanted in labels:
                        counter += 1
                        wanted = f"{prefix}_{counter:03d}"
                    labels.add(wanted)
                    try:
                        actor.set_actor_label(wanted)
                    except BaseException:
                        pass
                ground.own.append(actor)
                placed.append(actor)
                key = source[3].get("assetPath") or source[3].get("primitive") or source[3].get("actorClass")
                per_asset[key] = per_asset.get(key, 0) + 1
            if not placed:
                raise ops.OpsError("unreal.actor_spawn_failed", "Keines der Assets ließ sich als Actor setzen.")
            result["folder"] = folder
            result["actorNames"] = [actor.get_name() for actor in placed[:12]]
            if len(placed) > 12:
                result["actorNamesMore"] = f"{len(placed) - 12} weitere im Ordner {folder}."
            result["undo"] = f"Zurücknehmen: unreal.actor operation=remove folder={folder}"
    ops.mark_world_dirty(world)
    if placed:
        views.note_touched(world, context, placed)
    heights = [point["z"] for point in points]
    views.note_area(world, context, (center[0] - radius, center[1] - radius, min(heights)),
                    (center[0] + radius, center[1] + radius, max(heights) + 300.0))
    total = sum(per_asset.values())
    result.update({
        "placed": total,
        "requested": count,
        "perAsset": per_asset,
        "area": {"shape": shape, "center": {"x": round(center[0]), "y": round(center[1])}, "radius": round(radius),
                 **({"innerRadius": round(inner)} if inner else {}),
                 **({"sizeCm": {"x": round(size[0]), "y": round(size[1])}} if shape == "box" else {})},
        "groundZ": {"min": round(min(heights), 1), "max": round(max(heights), 1)},
        "minDistance": round(spacing, 1),
        "seed": seed,
        "world": world.get_path_name(),
        "actorCount": len(ops.actors_in_world(world)),
        "operationId": ops.text(arguments, "operationId"),
    })
    if snap and ground.landed:
        result["landedOn"] = dict(sorted(ground.landed.items(), key=lambda entry: -entry[1])[:8])
    if snap and ground.passed:
        result["notGround"] = passed_note(ground)
    if band["text"]:
        result["heightBand"] = band["text"]
    if any(rejected.values()):
        result["rejected"] = {key: value for key, value in rejected.items() if value}
    if covered:
        result["covered"] = {"count": sum(covered.values()), "by": dict(sorted(covered.items(), key=lambda entry: -entry[1])[:4]),
                             "note": "So viele Stellen liegen unter anderer Geometrie (Dach, Baumkrone oder im Inneren eines "
                                     "Hügels). Für die oberste Fläche center ohne z angeben."}
    if total < count:
        result["shortfall"] = (f"Nur {total} von {count} fanden Platz. "
                               + ("Der Mindestabstand ist für die Fläche zu groß: radius vergrößern oder minDistance senken. "
                                  if rejected["tooClose"] >= max(rejected["noGround"], rejected["tooSteep"]) else
                                  "Ein Teil der Fläche hat keinen geeigneten Boden (noGround, tooSteep, outsideHeight "
                                  "unter Wasser oder außerhalb minHeight/maxHeight): center und radius prüfen. "))
    result["message"] = ("Gestreut; die Karte enthält ungespeicherte Änderungen. Ansehen: unreal.view.capture mit views "
                         "(zielt ohne Angabe auf das Gesetzte).")
    return result


def _point_rotation(point, align, base_angles):
    if align:
        yaw = math.radians(point["yaw"])
        try:
            return unreal.MathLibrary.make_rot_from_zx(unreal.Vector(*point["normal"]),
                                                       unreal.Vector(math.cos(yaw), math.sin(yaw), 0.0))
        except BaseException:
            pass
    return ops.make_rotator((base_angles[0], point["yaw"], base_angles[2]))


# ---------------------------------------------------------------------------
# Entfernen
# ---------------------------------------------------------------------------


def find_component(actor, wanted):
    """Bauteil nach Name; ohne exakten Treffer auch ohne Ziffernendung oder nach Klasse.

    Epic nennt Bauteile nativer Actors oft mit Ziffer (LightComponent0); der Agent schreibt den Namen
    ohne sie oder nennt die Klasse (PointLightComponent).
    """
    components = list(actor.get_components_by_class(unreal.ActorComponent))
    key = str(wanted).strip().lower()
    for component in components:
        if component.get_name().lower() == key:
            return component
    for component in components:
        if component.get_name().lower().rstrip("0123456789").rstrip("_") == key:
            return component
    for component in components:
        if component.get_class().get_name().lower() == key:
            return component
    matches = [component for component in components if key in component.get_class().get_name().lower()]
    return matches[0] if len(matches) == 1 else None

@ops.operation("actor.set", "Ändert Ort, Drehung, Maßstab, Ordner, Beschriftung, Sichtbarkeit oder ein Feld von Actors.")
def op_actor_set(arguments, context):
    """Ändert einen Actor oder mehrere (actorNames) auf dieselbe Weise.

    position setzt den Ort, offset verschiebt relativ; rotation und scale nehmen jede Schreibweise
    (Zahl, Liste, Objekt); snapToGround stellt den Actor danach auf die Fläche unter ihm.
    """
    world = editable_world()
    names = arguments.get("actorNames")
    if isinstance(names, str):
        names = [part.strip() for part in names.split(",") if part.strip()]
    single = ops.text(arguments, "actorName") or ops.text(arguments, "name")
    wanted = list(names or []) + ([single] if single else [])
    if not wanted:
        raise ops.OpsError("unreal.actor_name_required", "actorName oder actorNames fehlt.")
    actors = [ops.find_actor(world, name) for name in wanted]
    has_position = any(key in arguments for key in ("position", "location"))
    if has_position and len(actors) > 1:
        raise ops.OpsError("unreal.actor_arguments",
                           "position gilt für genau einen Actor; mehrere verschiebt offset gemeinsam.")
    snap = ops.flag(arguments, "snapToGround", False)
    ground = Ground(world, arguments.get("onlyOn")) if snap else None
    changed, grounds, reports = [], [], []

    def note(name):
        if name not in changed:
            changed.append(name)

    for actor in actors:
        if has_position:
            place, height_given = read_position(arguments)
            current = actor.get_actor_location()
            actor.set_actor_location(unreal.Vector(place[0], place[1], place[2] if height_given else current.z),
                                     False, False)
            note("position")
        if "offset" in arguments:
            shift = ops.vector_from(arguments, "offset")
            current = actor.get_actor_location()
            actor.set_actor_location(unreal.Vector(current.x + shift[0], current.y + shift[1], current.z + shift[2]),
                                     False, False)
            note("offset")
        if "rotation" in arguments:
            actor.set_actor_rotation(ops.make_rotator(ops.angles_from(arguments, "rotation")), False)
            note("rotation")
        if "scale" in arguments:
            actor.set_actor_scale3d(ops.make_vector(ops.scale_from(arguments, "scale")))
            note("scale")
        if ops.text(arguments, "label") and len(actors) == 1:
            actor.set_actor_label(ops.text(arguments, "label"))
            note("label")
        if "folder" in arguments:
            try:
                actor.set_folder_path(ops.text(arguments, "folder").strip("/"))
                note("folder")
            except BaseException:
                pass
        if "visible" in arguments:
            if ops.set_actor_visible(actor, ops.flag(arguments, "visible", True)) is None:
                raise ops.OpsError("unreal.actor_visibility_refused", "Die Sichtbarkeit des Actors ließ sich nicht setzen.")
            note("visible")
        property_values = dict(arguments.get("properties") or {}) if isinstance(arguments.get("properties"), dict) else {}
        if ops.text(arguments, "property"):
            property_values[ops.text(arguments, "property")] = arguments.get("value")
        for property_name, property_value in property_values.items():
            target = actor
            component_path = ops.text(arguments, "componentPath")
            if component_path:
                target = find_component(actor, component_path)
                if target is None:
                    raise ops.OpsError("unreal.component_missing",
                                       f"{component_path} gibt es an diesem Actor nicht. Bauteile: "
                                       + ", ".join(item.get_name() for item in actor.get_components_by_class(unreal.ActorComponent)))
            try:
                set_property(target, property_name, property_value, world)
                note(property_name)
            except ops.OpsError:
                raise
            except BaseException as error:
                raise ops.OpsError("unreal.actor_property_rejected",
                                   f"{property_name}: {type(error).__name__}: {error}")
        if snap:
            found = settle_on_ground(actor, ground, float(ops.number(arguments, "groundOffset", 0.0)),
                                     ops.flag(arguments, "alignToGround", False), (),
                                     has_position and not read_position(arguments)[1])
            grounds.append(found if found is not None else {"missing": "keine Fläche unter dem Actor"})
            note("snapToGround")
        reports.append(ops.actor_report(actor))
    ops.mark_world_dirty(world)
    views.note_touched(world, context, actors)
    result = reports[0] if len(reports) == 1 else {"actors": [
        {"name": item["name"], "label": item.get("label", ""), "location": item["location"]} for item in reports]}
    result["changed"] = changed
    if grounds:
        result["ground"] = grounds[0] if len(grounds) == 1 else grounds
    result["operationId"] = ops.text(arguments, "operationId")
    return result


def _reference(value, world, current=None):
    """Ein Name oder Pfad als Objekt: zuerst ein Actor der Karte (Name oder Label), dann ein Asset."""
    if not isinstance(value, str) or not value.strip():
        return value
    wants_actor = current is None or isinstance(current, unreal.Actor)
    if wants_actor:
        try:
            return ops.find_actor(world, value)
        except ops.OpsError:
            if isinstance(current, unreal.Actor):
                raise
    asset = ops.load_asset(ops.resolve_asset_path(value)) if value.startswith("/") or "." in value else None
    if asset is None:
        raise ops.OpsError("unreal.reference_unknown", f"{value} ist weder ein Actor der Karte noch ein Asset.")
    return asset


def set_property(target, name, value, world):
    """Setzt eine Eigenschaft (auch Blueprint-Variablen einer Instanz) und wandelt den JSON-Wert passend um:
    Actor-Namen und Asset-Pfade werden zu Objekten, {x,y,z} zu Vektoren, {r,g,b} zu Farben, Listen elementweise."""
    try:
        current = target.get_editor_property(name)
    except BaseException as error:
        raise ops.OpsError("unreal.actor_property_unknown",
                           f"{target.get_name()} hat keine Eigenschaft {name} ({type(error).__name__}). Blueprint-Variablen "
                           "heißen wie im Blueprint; unreal.actor operation=read zeigt sie.")
    converted = value
    if isinstance(current, unreal.Vector) and value is not None:
        converted = unreal.Vector(*ops.vector_from({"v": value}, "v"))
    elif isinstance(current, unreal.Rotator) and value is not None:
        pitch, yaw, roll = ops.angles_from({"v": value}, "v")
        converted = unreal.Rotator(pitch=pitch, yaw=yaw, roll=roll)
    elif isinstance(current, unreal.EnumBase) and isinstance(value, str):
        enum_type = type(current)
        key = value.strip().upper().replace(" ", "_")
        converted = getattr(enum_type, key, None)
        if converted is None:
            options = [item for item in dir(enum_type) if item.isupper()]
            raise ops.OpsError("unreal.actor_property_rejected", f"{name}: {value} gibt es nicht. Werte: {', '.join(options[:20])}.")
    elif isinstance(current, unreal.LinearColor) and isinstance(value, (dict, list)):
        parts = value if isinstance(value, list) else [value.get("r", 0), value.get("g", 0), value.get("b", 0), value.get("a", 1)]
        converted = unreal.LinearColor(*(float(part) for part in (list(parts) + [1.0] * 4)[:4]))
    elif isinstance(current, unreal.Array) or isinstance(value, list) and (current is None or isinstance(current, (list, unreal.Array))):
        items = list(current) if current is not None else []
        sample = items[0] if items else None
        converted = [_reference(item, world, sample) if isinstance(item, str) else item for item in (value or [])]
    elif isinstance(value, str) and (current is None or isinstance(current, unreal.Object)):
        converted = _reference(value, world, current)
    try:
        target.set_editor_property(name, converted)
    except BaseException as error:
        if "cannot be edited on instances" not in str(error):
            raise
        # Blueprint-Variable ohne Instanz-Freigabe: im Blueprint freigeben, kompilieren, dann setzen.
        generated = target.get_class()
        blueprint = None
        try:
            blueprint = unreal.load_asset(generated.get_path_name().rsplit("_C", 1)[0])
        except BaseException:
            blueprint = None
        if blueprint is None or not isinstance(blueprint, unreal.Blueprint):
            raise
        unreal.BlueprintEditorLibrary.set_blueprint_variable_instance_editable(blueprint, name, True)
        unreal.BlueprintEditorLibrary.compile_blueprint(blueprint)
        unreal.EditorAssetLibrary.save_loaded_asset(blueprint)
        target.set_editor_property(name, converted)


@ops.operation("actor.remove", "Entfernt Actors: einen, eine Liste oder einen ganzen Outliner-Ordner.")
def op_actor_remove(arguments, context):
    world = editable_world()
    handler = actor_handler()
    names = arguments.get("actorNames")
    if isinstance(names, str):
        names = [part.strip() for part in names.split(",") if part.strip()]
    single = ops.text(arguments, "actorName") or ops.text(arguments, "name")
    folder = ops.text(arguments, "folder").strip().strip("/")
    foliage = ops.text(arguments, "foliageType")
    targets = [ops.find_actor(world, name) for name in (list(names or []) + ([single] if single else []))]
    if folder:
        inside = views.actors_in_folder(world, folder)
        if not inside:
            raise ops.OpsError("unreal.folder_empty", f"Im Outliner-Ordner {folder} liegt kein Actor.")
        targets += [actor for actor in inside if actor not in targets]
    if not targets and not foliage:
        raise ops.OpsError("unreal.actor_name_required",
                           "Es fehlt, was entfernt wird: actorName, actorNames oder folder (Outliner-Ordner).")
    removed, refused = [], []
    instances = None
    with unreal.ScopedEditorTransaction("Missum: Actors entfernen"):
        for actor in targets:
            names_of = ops.actor_names(actor) or ("", "", "")
            try:
                done = bool(handler.destroy_actor(actor))
            except BaseException as error:
                done = False
                refused.append(f"{names_of[0]}: {type(error).__name__}")
            if done:
                removed.append({"name": names_of[0], "label": names_of[1], "path": names_of[2]})
            elif not refused or not refused[-1].startswith(names_of[0]):
                refused.append(f"{names_of[0]}: vom Editor abgelehnt")
        if foliage:
            path = ops.resolve_asset_path(foliage)
            asset = ops.load_asset(path)
            if asset is None or not asset.get_class().get_name().startswith("FoliageType"):
                raise ops.OpsError("unreal.foliage_type_invalid", f"{path} ist kein Bewuchstyp (FoliageType).")
            unreal.InstancedFoliageActor.remove_all_instances(world, asset)
            instances = path
    if removed or instances:
        ops.mark_world_dirty(world)
    if targets and not removed:
        raise ops.OpsError("unreal.actor_remove_failed", "Kein Actor wurde entfernt: " + "; ".join(refused[:4]))
    result = {
        "removed": bool(removed or instances),
        "removedCount": len(removed),
        "actorCount": len(ops.actors_in_world(world)),
        "operationId": ops.text(arguments, "operationId"),
    }
    if len(removed) == 1:
        result["label"], result["path"] = removed[0]["label"], removed[0]["path"]
    elif removed:
        result["names"] = [entry["label"] or entry["name"] for entry in removed[:24]]
    if refused:
        result["refused"] = refused[:12]
    if instances:
        result["foliageRemoved"] = instances
        result["foliageNote"] = "Alle Instanzen dieses Bewuchstyps in der Karte wurden entfernt, auch von Hand gemalte."
    return result


# ---------------------------------------------------------------------------
# Karte lesen
# ---------------------------------------------------------------------------

@ops.operation("level.read", "Inhalt der offenen Karte: Zählung je Klasse, Ordner und Netz, dazu gefilterte Actors mit Ort und Größe.")
def op_level_read(arguments, context):
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    actors = ops.actors_in_world(world)
    limit = max(1, min(int(ops.number(arguments, "limit", READ_LIMIT_DEFAULT)), ops.MAX_ITEMS_REPORTED))
    offset = max(0, int(ops.number(arguments, "offset", 0)))
    class_filter = ops.text(arguments, "classFilter").lower()
    names = name_matcher(ops.text(arguments, "nameFilter"))
    folder = ops.text(arguments, "folder").strip().strip("/").lower()
    labelled_only = ops.flag(arguments, "labelledOnly", False)
    near, radius = None, float(ops.number(arguments, "radius", 2000.0))
    if arguments.get("near") is not None:
        near, _ = read_position({"position": arguments.get("near")})
    elif ops.text(arguments, "actorName"):
        origin, _ = ops.find_actor(world, ops.text(arguments, "actorName")).get_actor_bounds(False)
        near = (origin.x, origin.y, origin.z)

    by_class, folders, meshes, rows = {}, {}, {}, []
    for actor in actors:
        identity = ops.actor_names(actor)
        if identity is None:
            continue
        path = ops.class_path(actor)
        short = path.rpartition(".")[2]
        by_class[short] = by_class.get(short, 0) + 1
        own_folder = folder_of(actor)
        if own_folder:
            folders[own_folder] = folders.get(own_folder, 0) + 1
        mesh = mesh_of(actor) if short in ("StaticMeshActor",) or "Mesh" in short else ""
        if mesh:
            meshes[mesh] = meshes.get(mesh, 0) + 1
        user_label = bool(identity[1]) and not ops.auto_actor_label(identity[1], short)
        if class_filter and class_filter not in path.lower():
            continue
        if folder and not (own_folder.lower() == folder or own_folder.lower().startswith(folder + "/")):
            continue
        if labelled_only and not user_label:
            continue
        if names is not None and not names(identity[0], identity[1], mesh.rpartition("/")[2]):
            continue
        try:
            origin, extent = actor.get_actor_bounds(False)
        except BaseException:
            origin, extent = None, None
        distance = None
        if near is not None:
            point = origin if origin is not None else actor.get_actor_location()
            distance = math.dist(near, (point.x, point.y, point.z))
            if distance > radius + (max(extent.x, extent.y) if extent is not None else 0.0):
                continue
        rows.append((actor, identity, short, mesh, own_folder, user_label, origin, extent, distance))
    if near is not None:
        rows.sort(key=lambda row: row[8])
    else:
        rows.sort(key=lambda row: (not row[5], row[2], row[1][1] or row[1][0]))

    listed = []
    for actor, identity, short, mesh, own_folder, user_label, origin, extent, distance in rows[offset:offset + limit]:
        entry = {"name": identity[0]}
        if identity[1] and identity[1] != identity[0]:
            entry["label"] = identity[1]
        entry["class"] = short
        if mesh:
            entry["mesh"] = mesh.rpartition("/")[2]
        try:
            entry["location"] = rounded(ops.vector_dict(actor.get_actor_location()))
        except BaseException:
            pass
        if extent is not None and max(extent.x, extent.y, extent.z) > 0.0 and (mesh or mesh_bounds(actor) is not None):
            entry["sizeCm"] = {"x": int(round(extent.x * 2)), "y": int(round(extent.y * 2)), "z": int(round(extent.z * 2))}
        if own_folder:
            entry["folder"] = own_folder
        if distance is not None:
            entry["distance"] = int(round(distance))
        try:
            if actor.is_hidden_ed():
                entry["hiddenInEditor"] = True
        except BaseException:
            pass
        listed.append(entry)

    result = {
        "world": world.get_path_name(),
        "actorCount": len(actors),
        "byClass": dict(sorted(by_class.items(), key=lambda item: (-item[1], item[0]))[:30]),
        "matched": len(rows),
        "actors": listed,
        "offset": offset,
        "limit": limit,
        "truncated": offset + len(listed) < len(rows),
    }
    if folders:
        result["folders"] = dict(sorted(folders.items(), key=lambda item: item[0].lower())[:40])
    if meshes:
        result["meshes"] = [{"mesh": mesh, "count": count}
                            for mesh, count in sorted(meshes.items(), key=lambda item: (-item[1], item[0]))[:30]]
    if offset + len(listed) < len(rows):
        result["nextOffset"] = offset + len(listed)
        result["more"] = (f"{len(rows) - offset - len(listed)} weitere: offset={offset + len(listed)} oder enger filtern "
                          "(nameFilter, classFilter, folder, near mit radius).")
    content = [row[0] for row in rows if views.shows_content(row[0])]
    bounds = group_bounds(content, skip_huge=True) if content else None
    if bounds:
        result["bounds"] = bounds
    if not rows and (class_filter or names or folder or labelled_only or near is not None):
        result["hint"] = "Kein Actor passt zum Filter; byClass, folders und meshes zeigen, was die Karte enthält."
    return result
