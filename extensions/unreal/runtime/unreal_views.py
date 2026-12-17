# SPDX-License-Identifier: MIT
"""Blickwinkel und Bildbögen des Missum-Unreal-Kanals.

Dieses Modul rechnet: aus einer Vorgabe ("around", "top", "eye4", eine eigene Pose) werden Kameraorte
und Blickrichtungen, aus mehreren Bildern wird ein beschrifteter Bogen. Aufnahme, Assetvorschau und
Viewport-Steuerung nutzen es gemeinsam, damit eine Sichtprüfung in einem Schritt mehrere Blickwinkel
und Standorte zeigt statt eines einzelnen Bildes.

Die Posenrechnung kommt ohne Engine aus (reine Zahlen) und ist im Selbsttest abgedeckt.
"""

import math
import os

import unreal

import unreal_ops as ops


MAX_VIEWS = 6
EYE_HEIGHT = 170.0
DEFAULT_FOV = 90.0
DEFAULT_ASPECT = 16.0 / 9.0
SHEET_TILE_WIDTH = 960
SHEET_GAP = 6
SHEET_LABEL_HEIGHT = 34
# Ein Einzelbild einer Ansicht ist höchstens so breit; breitere Viewports werden verkleinert.
VIEW_MAX_WIDTH = 1600
# Um das Ziel bleibt Rand, damit der Bodenkontakt und die Umgebung mit im Bild sind.
FRAME_MARGIN = 1.2
# Ansichten von außen auf ein Ziel nutzen ein engeres Blickfeld als der Editor (90°): mit 90° muss die
# Kamera so weit zurück, bis die nahe Ecke passt, und das Ziel füllt dann nur ein Drittel des Bildes.
ORBIT_FOV = 50.0

# Vorgaben: Name -> Liste von (Beschriftung, Art, Blick-yaw, Blick-pitch, Abstandsfaktor).
# yaw 0 blickt nach +X, yaw 90 nach +Y. "front" zeigt die Vorderseite (+X) eines Objekts: die Kamera
# steht also auf der +X-Seite und blickt nach -X (yaw 180).
PRESETS = {
    "front": [("vorne", "orbit", 180.0, -10.0, 1.0)],
    "back": [("hinten", "orbit", 0.0, -10.0, 1.0)],
    "left": [("links", "orbit", 90.0, -10.0, 1.0)],
    "right": [("rechts", "orbit", 270.0, -10.0, 1.0)],
    "top": [("oben", "orbit", 0.0, -89.0, 1.0)],
    "iso": [("schräg vorne rechts", "orbit", 225.0, -30.0, 1.0)],
    # Die Standardprüfung: zwei gegenüberliegende Schrägsichten zeigen alle vier Seiten, die Draufsicht
    # die Anordnung, die Augenhöhe den Eindruck eines Menschen vor dem Ziel.
    "check": [("schräg vorne rechts", "orbit", 225.0, -30.0, 1.0), ("schräg hinten links", "orbit", 45.0, -30.0, 1.0),
              ("oben", "orbit", 0.0, -89.0, 1.0), ("Augenhöhe vorne", "eye", 180.0, 0.0, 1.0)],
    "overview": [("Übersicht", "orbit", 225.0, -50.0, 1.7)],
    "around": [(f"rundum {index + 1}/4", "orbit", 45.0 + 90.0 * index, -25.0, 1.0) for index in range(4)],
    "around6": [(f"rundum {index + 1}/6", "orbit", 60.0 * index, -25.0, 1.0) for index in range(6)],
    "eye": [("Augenhöhe vorne", "eye", 180.0, 0.0, 1.0)],
    "eye4": [(f"Augenhöhe {index + 1}/4", "eye", 45.0 + 90.0 * index, 0.0, 1.0) for index in range(4)],
    "inside4": [(f"von innen {index + 1}/4", "inside", 90.0 * index, 0.0, 1.0) for index in range(4)],
    "current": [("aktueller Viewport", "current", 0.0, 0.0, 1.0)],
}
PRESET_ALIASES = {
    "vorne": "front", "hinten": "back", "links": "left", "rechts": "right", "oben": "top", "draufsicht": "top",
    "isometric": "iso", "isometrisch": "iso", "perspective": "iso", "orbit": "around", "orbit4": "around",
    "rundum": "around", "orbit6": "around6", "rundum6": "around6", "übersicht": "overview", "uebersicht": "overview",
    "augenhöhe": "eye", "augenhoehe": "eye", "eyelevel": "eye", "walk": "eye4", "rundgang": "eye4",
    "inside": "inside4", "innen": "inside4", "viewport": "current", "aktuell": "current",
    "auto": "check", "prüfung": "check", "pruefung": "check", "review": "check", "default": "check",
    "standard": "check", "all": "check", "alle": "check",
}


# ---------------------------------------------------------------------------
# Posenrechnung (ohne Engine)
# ---------------------------------------------------------------------------

def forward_vector(pitch, yaw):
    """Blickrichtung einer Unreal-Drehung: yaw 0 = +X, yaw 90 = +Y, pitch > 0 blickt nach oben."""
    pitch_r, yaw_r = math.radians(pitch), math.radians(yaw)
    return (math.cos(pitch_r) * math.cos(yaw_r), math.cos(pitch_r) * math.sin(yaw_r), math.sin(pitch_r))


def look_at_angles(position, target):
    """(pitch, yaw), mit denen eine Kamera am Ort position auf target blickt."""
    dx, dy, dz = (target[0] - position[0], target[1] - position[1], target[2] - position[2])
    flat = math.hypot(dx, dy)
    if flat < 1e-6 and abs(dz) < 1e-6:
        return 0.0, 0.0
    return math.degrees(math.atan2(dz, flat)), math.degrees(math.atan2(dy, dx)) % 360.0


def view_basis(pitch, yaw):
    """(vorne, rechts, oben) einer Blickrichtung in Unreals Achsen (X vorne, Y rechts, Z oben)."""
    forward = forward_vector(pitch, yaw)
    right = (-math.sin(math.radians(yaw)), math.cos(math.radians(yaw)), 0.0)
    up = (forward[1] * right[2] - forward[2] * right[1], forward[2] * right[0] - forward[0] * right[2],
          forward[0] * right[1] - forward[1] * right[0])
    return forward, right, up


def fit_distance(minimum, maximum, pitch, yaw, horizontal_fov=DEFAULT_FOV, aspect=DEFAULT_ASPECT,
                 margin=FRAME_MARGIN):
    """Abstand von der Mitte eines Quaders, aus dem alle acht Ecken im Bild liegen.

    Genauer als eine Kugel um das Ziel: eine flache Fläche von schräg oben oder ein hoher Baum von der
    Seite füllen das Bild, statt klein in der Mitte zu stehen.
    """
    half = tuple(max((high - low) / 2.0, 0.0) for low, high in zip(minimum, maximum))
    forward, right, up = view_basis(pitch, yaw)
    tan_horizontal = math.tan(math.radians(max(5.0, min(horizontal_fov, 170.0))) / 2.0)
    tan_vertical = tan_horizontal / max(aspect, 0.1)
    needed = 1.0
    for sign_x in (-1.0, 1.0):
        for sign_y in (-1.0, 1.0):
            for sign_z in (-1.0, 1.0):
                corner = (sign_x * half[0], sign_y * half[1], sign_z * half[2])
                depth = sum(a * b for a, b in zip(corner, forward))
                across = abs(sum(a * b for a, b in zip(corner, right)))
                along = abs(sum(a * b for a, b in zip(corner, up)))
                # Die Ecke liegt depth vor der Mitte; sie braucht mindestens diesen Kameraabstand zur Mitte.
                needed = max(needed, across / tan_horizontal - depth, along / tan_vertical - depth, 10.0 - depth)
    return needed * margin


def relative_pose(position, rotation, move=None, turn=None, orbit=None, pivot=None):
    """Eine Pose aus einer anderen: erst bewegen (in Blickrichtung), dann um das Ziel kreisen, dann drehen.

    move = (vorwärts, rechts, hoch) in cm; turn und orbit = (yaw, pitch) in Grad. So steuert ein Mensch
    den Viewport: WASD fliegen, Alt+Ziehen kreisen, Rechtsziehen umsehen.
    """
    pitch, yaw = float(rotation[0]), float(rotation[1])
    position = tuple(float(value) for value in position)
    if move:
        forward, right, _ = view_basis(pitch, yaw)
        position = (position[0] + forward[0] * move[0] + right[0] * move[1],
                    position[1] + forward[1] * move[0] + right[1] * move[1],
                    position[2] + forward[2] * move[0] + move[2])
    if orbit and pivot is not None:
        distance = math.dist(position, pivot)
        if distance > 1.0:
            toward_pitch, toward_yaw = look_at_angles(position, pivot)
            pitch = max(-89.0, min(89.0, toward_pitch + orbit[1]))
            yaw = (toward_yaw + orbit[0]) % 360.0
            forward = forward_vector(pitch, yaw)
            position = (pivot[0] - forward[0] * distance, pivot[1] - forward[1] * distance,
                        pivot[2] - forward[2] * distance)
    if turn:
        yaw = (yaw + turn[0]) % 360.0
        pitch = max(-89.0, min(89.0, pitch + turn[1]))
    return position, (pitch, yaw % 360.0, 0.0)


def vertical_fov(horizontal_fov, aspect):
    return 2.0 * math.degrees(math.atan(math.tan(math.radians(horizontal_fov) / 2.0) / max(aspect, 0.1)))


def frame_distance(radius, horizontal_fov=DEFAULT_FOV, aspect=DEFAULT_ASPECT, margin=1.08):
    """Abstand, aus dem eine Kugel mit radius ganz im Bild liegt (die engere Bildachse entscheidet)."""
    narrow = min(horizontal_fov, vertical_fov(horizontal_fov, aspect))
    narrow = max(5.0, min(narrow, 170.0))
    return max(radius, 1.0) / math.sin(math.radians(narrow) / 2.0) * margin


def orbit_pose(center, radius, yaw, pitch, fov=DEFAULT_FOV, aspect=DEFAULT_ASPECT, factor=1.0, distance=None,
               box=None):
    """Kamera, die mit Blickrichtung (pitch, yaw) aus passendem Abstand auf center schaut.

    Mit box (Minimum, Maximum) wird der Abstand so gewählt, dass der Quader das Bild füllt.
    """
    if distance:
        length = float(distance)
    elif box is not None:
        length = fit_distance(box[0], box[1], pitch, yaw, fov, aspect) * factor
    else:
        length = frame_distance(radius, fov, aspect) * factor
    forward = forward_vector(pitch, yaw)
    position = (center[0] - forward[0] * length, center[1] - forward[1] * length, center[2] - forward[2] * length)
    return position, (pitch, yaw % 360.0, 0.0), length


def eye_reach(radius, fov=DEFAULT_FOV, aspect=DEFAULT_ASPECT, box=None, yaw=0.0):
    """Wie weit ein Betrachter vor der Mitte des Ziels steht.

    Ein einzelnes Objekt steht ganz im Bild (auch sein Fuß). Bei einer großen Fläche steht der Betrachter
    in ihr statt weit außerhalb: höchstens 25 m oder 80 % ihres Halbmessers vor der Mitte.
    """
    if box is None:
        return max(frame_distance(radius, fov, aspect, 1.0), 400.0)
    fit = fit_distance(box[0], box[1], 0.0, yaw, fov, aspect)
    # Halbe Ausdehnung in Blickrichtung, nicht die halbe Diagonale: mit der Diagonalen stand die Kamera
    # bei einer quadratischen Landschaft 13 % jenseits des Randes über dem Nichts.
    forward = forward_vector(0.0, yaw)
    along = 0.5 * (abs(forward[0]) * (box[1][0] - box[0][0]) + abs(forward[1]) * (box[1][1] - box[0][1]))
    return max(400.0, min(fit, max(2500.0, 0.8 * along)))


def eye_pose(center, radius, yaw, ground_z, fov=DEFAULT_FOV, aspect=DEFAULT_ASPECT, box=None):
    """Ein Mensch steht vor dem Ziel: Augenhöhe über dem Boden, Blick zur Mitte des Ziels."""
    reach = eye_reach(radius, fov, aspect, box, yaw)
    flat = forward_vector(0.0, yaw)
    position = (center[0] - flat[0] * reach, center[1] - flat[1] * reach, ground_z + EYE_HEIGHT)
    pitch, facing = look_at_angles(position, center)
    return position, (max(-35.0, min(35.0, pitch)), facing, 0.0), reach


def inside_pose(center, yaw, ground_z):
    """Standort in der Mitte des Ziels auf Augenhöhe, Blick nach außen."""
    return (center[0], center[1], ground_z + EYE_HEIGHT), (0.0, yaw % 360.0, 0.0), 0.0


def contact_offset(pivot_z, bottom_z, height):
    """Wie weit der Pivot über dem Boden liegen muss, damit das Objekt steht, und nach welcher Regel.

    Liegt der Pivot am Fuß (höchstens 15 % der Höhe über der Unterkante), gilt er als der vom Modellierer
    gewollte Standpunkt: Wurzeln und Sockel dürfen in den Boden reichen. Sonst (Pivot in der Mitte, wie bei
    den Grundformen) wird die Unterkante auf den Boden gestellt.
    """
    below = pivot_z - bottom_z
    if height <= 0.0:
        return 0.0, "pivot"
    if 0.0 <= below <= max(0.15 * height, 5.0):
        return 0.0, "pivot"
    return below, "boundsBottom"


def preset_name(value):
    key = str(value or "").strip().lower().replace(" ", "").replace("-", "").replace("_", "")
    return PRESET_ALIASES.get(key, key)


def expand_views(views):
    """Macht aus der Vorgabe des Aufrufs eine flache Liste einzelner Ansichten.

    Jede Ansicht ist ein Wörterbuch mit kind (orbit, eye, inside, current, pose) und ihren Angaben.
    Unbekannte Namen und zu viele Ansichten werden mit einer Meldung abgelehnt, die die Auswahl nennt.
    """
    if views is None or views == "" or views == []:
        return [{"kind": "current", "name": "current", "label": "aktueller Viewport"}]
    if isinstance(views, (str, dict)):
        views = [views]
    if not isinstance(views, (list, tuple)):
        raise ops.OpsError("unreal.views_invalid", "views ist eine Liste aus Vorgaben oder Posen.")
    expanded = []
    for item in views:
        if isinstance(item, str):
            # "around,top" in einem Text ist dasselbe wie zwei Einträge.
            for part in [piece for piece in item.replace(";", ",").split(",") if piece.strip()]:
                name = preset_name(part)
                if name not in PRESETS:
                    raise ops.OpsError("unreal.view_unknown",
                                       f"Unbekannte Ansicht {part.strip()}. Vorgaben: " + ", ".join(sorted(PRESETS))
                                       + "; oder eine Pose {position, rotation|lookAt} bzw. {yaw, pitch, distance}.")
                for label, kind, yaw, pitch, factor in PRESETS[name]:
                    expanded.append({"kind": kind, "name": name, "label": label, "yaw": yaw, "pitch": pitch,
                                     "factor": factor})
        elif isinstance(item, dict):
            expanded.append(_custom_view(item))
        else:
            raise ops.OpsError("unreal.views_invalid", "Eine Ansicht ist ein Vorgabename oder ein Objekt.")
    if len(expanded) > MAX_VIEWS:
        raise ops.OpsError("unreal.views_too_many",
                           f"{len(expanded)} Ansichten in einem Aufruf; höchstens {MAX_VIEWS}. "
                           "Die Ansichten auf zwei Aufrufe verteilen (z. B. erst around, dann eye4).")
    return expanded


TARGET_KEYS = ("actorName", "actorNames", "folder", "center", "radius", "selected")


def _pair(value, first, second):
    """(yaw, pitch) bzw. zwei Zahlen aus einer Zahl, einer Liste oder einem Objekt."""
    if isinstance(value, bool) or value is None:
        return None
    if isinstance(value, (int, float)):
        return float(value), 0.0
    if isinstance(value, (list, tuple)) and value:
        return float(value[0]), float(value[1]) if len(value) > 1 else 0.0
    if isinstance(value, dict):
        return float(ops.number(value, first, 0.0)), float(ops.number(value, second, 0.0))
    return None


def _move(value):
    """(vorwärts, rechts, hoch) in cm aus einer Zahl (vorwärts), einer Liste oder einem Objekt."""
    if isinstance(value, bool) or value is None:
        return None
    if isinstance(value, (int, float)):
        return float(value), 0.0, 0.0
    if isinstance(value, (list, tuple)) and value:
        padded = [float(part) for part in value[:3]] + [0.0, 0.0]
        return padded[0], padded[1], padded[2]
    if isinstance(value, dict):
        return (float(ops.number(value, "forward", 0.0)) - float(ops.number(value, "back", 0.0)),
                float(ops.number(value, "right", 0.0)) - float(ops.number(value, "left", 0.0)),
                float(ops.number(value, "up", 0.0)) - float(ops.number(value, "down", 0.0)))
    return None


def _custom_view(item):
    preset = preset_name(item.get("preset") or item.get("view") or "")
    name = ops.text(item, "name") or ops.text(item, "label")
    own_target = {key: item[key] for key in TARGET_KEYS if key in item}
    fov = ops.number(item, "fieldOfView")
    camera = ops.text(item, "cameraName") or ops.text(item, "camera")
    if camera:
        return {"kind": "camera", "name": name or camera, "label": name or f"Kamera {camera}", "camera": camera}
    if any(key in item for key in ("move", "turn", "orbit")):
        return {"kind": "relative", "name": name or "navigation", "label": name or "weiter", "fieldOfView": fov,
                "move": _move(item.get("move")), "turn": _pair(item.get("turn"), "yaw", "pitch"),
                "orbit": _pair(item.get("orbit"), "yaw", "pitch"), "target": own_target}
    has_position = "position" in item or "location" in item
    if preset and not has_position:
        if preset not in PRESETS or len(PRESETS[preset]) != 1:
            raise ops.OpsError("unreal.view_unknown",
                               f"Die Vorgabe {preset} lässt sich nicht als einzelne Ansicht anpassen; "
                               "als eigenen Listeneintrag nennen oder yaw/pitch angeben.")
        label, kind, yaw, pitch, factor = PRESETS[preset][0]
        if ops.number(item, "yaw") is not None or ops.number(item, "pitch") is not None:
            # Die Vorgabe nennt eine Seite ("vorne"); mit eigener Richtung stimmt sie nicht mehr.
            label = "Augenhöhe" if kind == "eye" else "von innen" if kind == "inside" else "eigene Sicht"
        return {"kind": kind, "name": name or preset, "label": name or label,
                "yaw": float(ops.number(item, "yaw", yaw)), "pitch": float(ops.number(item, "pitch", pitch)),
                "factor": factor, "distance": ops.number(item, "distance"), "fieldOfView": fov,
                "target": own_target}
    view = {"name": name or "pose", "label": name or "eigene Pose", "fieldOfView": fov}
    if has_position:
        view["kind"] = "pose"
        view["position"] = ops.vector_from(item, "position" if "position" in item else "location")
        if "rotation" in item:
            view["rotation"] = ops.angles_from(item, "rotation")
        elif "lookAt" in item:
            view["lookAt"] = item.get("lookAt")
        elif ops.text(item, "actorName"):
            view["lookAt"] = ops.text(item, "actorName")
        elif ops.number(item, "yaw") is not None or ops.number(item, "pitch") is not None:
            view["rotation"] = (float(ops.number(item, "pitch", 0.0)), float(ops.number(item, "yaw", 0.0)), 0.0)
        else:
            view["lookAt"] = "target"
        return view
    if ops.number(item, "yaw") is None and ops.number(item, "pitch") is None:
        if own_target:
            # Nur ein Ziel genannt: eine Schrägsicht darauf.
            label, kind, yaw, pitch, factor = PRESETS["iso"][0]
            return {"kind": kind, "name": name or "iso", "label": name or label, "yaw": yaw, "pitch": pitch,
                    "factor": factor, "distance": ops.number(item, "distance"), "fieldOfView": fov,
                    "target": own_target}
        raise ops.OpsError("unreal.view_invalid",
                           "Eine eigene Ansicht braucht position (mit rotation oder lookAt), yaw/pitch um das Ziel, "
                           "move/turn/orbit ab der vorigen Ansicht, cameraName oder ein eigenes Ziel (actorName, folder).")
    view.update({"kind": "orbit", "yaw": float(ops.number(item, "yaw", 225.0)),
                 "pitch": float(ops.number(item, "pitch", -25.0)), "factor": 1.0,
                 "distance": ops.number(item, "distance"), "target": own_target})
    return view


def describe_direction(yaw, pitch):
    """Blickrichtung in Worten, für die Bildbeschriftung und die Prüffrage."""
    if pitch <= -75.0:
        return "senkrecht von oben"
    names = ("+X", "+X+Y", "+Y", "-X+Y", "-X", "-X-Y", "-Y", "+X-Y")
    heading = names[int(((yaw % 360.0) + 22.5) // 45.0) % 8]
    tilt = "" if abs(pitch) < 5.0 else (f", {abs(pitch):.0f}° nach unten" if pitch < 0 else f", {pitch:.0f}° nach oben")
    return f"Blick nach {heading}{tilt}"


def grid_columns(count):
    """Spalten eines Bogens: 1, 2, 2, 2, 3, 3 für eine bis sechs Kacheln, darüber vier."""
    if count <= 1:
        return 1
    if count <= 4:
        return 2
    if count <= 6:
        return 3
    return 4


# ---------------------------------------------------------------------------
# Ziel einer Ansicht: worauf die Kamera schaut
# ---------------------------------------------------------------------------

# Himmel, Wolken, Nebel, Licht und Weltverwaltung haben riesige oder gar keine Ausdehnung.
SKIPPED_CLASSES = {
    "SkyAtmosphere", "VolumetricCloud", "ExponentialHeightFog", "SkyLight", "DirectionalLight",
    "PostProcessVolume", "WorldDataLayers", "WorldPartitionMiniMap", "WorldSettings", "CameraActor",
    "BP_Sky_Sphere_C", "AtmosphericFog", "LightmassImportanceVolume", "SphereReflectionCapture",
    "PlayerStart", "NavMeshBoundsVolume", "RecastNavMesh", "AbstractNavData", "GameplayDebuggerPlayerManager",
    "Ultra_Dynamic_Sky_C", "Ultra_Dynamic_Weather_C", "InstancedFoliageActor",
}
MAX_EXTENT = 500000.0  # 5 km halbe Kantenlänge


def shows_content(actor):
    """True für Actors mit sichtbarer Geometrie, die in ein Übersichtsbild gehören."""
    try:
        name = actor.get_class().get_name()
    except BaseException:
        return False
    if name in SKIPPED_CLASSES or name.endswith(("Volume", "Light")) or name.startswith("Light"):
        return False
    try:
        return bool(actor.get_components_by_class(unreal.PrimitiveComponent))
    except BaseException:
        return True


def bounds_of(actors, skip_huge=True):
    """(Minimum, Maximum, berücksichtigte Actors) der gemeinsamen Ausdehnung oder (None, None, [])."""
    minimum, maximum, used = None, None, []
    for actor in actors:
        try:
            origin, extent = actor.get_actor_bounds(False)
        except BaseException:
            continue
        if skip_huge and len(actors) > 1 and max(abs(extent.x), abs(extent.y), abs(extent.z)) > MAX_EXTENT:
            continue
        low = (origin.x - extent.x, origin.y - extent.y, origin.z - extent.z)
        high = (origin.x + extent.x, origin.y + extent.y, origin.z + extent.z)
        minimum = low if minimum is None else tuple(min(a, b) for a, b in zip(minimum, low))
        maximum = high if maximum is None else tuple(max(a, b) for a, b in zip(maximum, high))
        used.append(actor)
    return minimum, maximum, used


def actors_in_folder(world, folder):
    wanted = str(folder).strip().strip("/").lower()
    found = []
    for actor in ops.actors_in_world(world):
        try:
            path = str(actor.get_folder_path()).strip("/").lower()
        except BaseException:
            continue
        if path == wanted or path.startswith(wanted + "/"):
            found.append(actor)
    return found


def touched_actors(world, context):
    """Actors, die Missum in dieser Editor-Sitzung gesetzt oder geändert hat und die es noch gibt."""
    paths = (context or {}).get("touchedActors") or {}
    if not paths:
        return []
    wanted = set(paths.get(world.get_path_name(), ()))
    if not wanted:
        return []
    found = []
    for actor in ops.actors_in_world(world):
        try:
            if actor.get_path_name() in wanted:
                found.append(actor)
        except BaseException:
            continue
    return found


def note_touched(world, context, actors):
    """Merkt gesetzte oder geänderte Actors: sie sind das Standardziel der nächsten Aufnahme."""
    if context is None or world is None:
        return
    for key, keep in (("touchedActors", 2000), ("touchedSince", 2000)):
        paths = context.setdefault(key, {}).setdefault(world.get_path_name(), [])
        for actor in actors:
            try:
                path = actor.get_path_name()
            except BaseException:
                continue
            if path not in paths:
                paths.append(path)
        del paths[:-keep]


def note_area(world, context, minimum, maximum):
    """Merkt einen bearbeiteten Bereich ohne eigene Actors (gestreuter Bewuchs) als Aufnahmeziel."""
    if context is None or world is None:
        return
    box = (tuple(float(value) for value in minimum), tuple(float(value) for value in maximum))
    for key in ("touchedAreas", "touchedAreasSince"):
        boxes = context.setdefault(key, {}).setdefault(world.get_path_name(), [])
        boxes.append(box)
        del boxes[:-64]


def touched_areas(world, context, key="touchedAreas"):
    return list(((context or {}).get(key) or {}).get(world.get_path_name(), ()))


def actors_by_path(world, paths):
    wanted = set(paths or ())
    if not wanted:
        return []
    found = []
    for actor in ops.actors_in_world(world):
        try:
            if actor.get_path_name() in wanted:
                found.append(actor)
        except BaseException:
            continue
    return found


def mark_captured(world, context):
    """Nach einer Aufnahme gilt das bisher Geänderte als gesehen; die nächste zielt auf das danach Geänderte."""
    if context is None or world is None:
        return
    for key in ("touchedSince", "touchedAreasSince"):
        (context.get(key) or {}).pop(world.get_path_name(), None)


def find_camera(world, wanted=""):
    """Eine Kamera der Welt nach Name oder Beschriftung; ohne Angabe die einzige vorhandene."""
    cameras = []
    for actor in ops.actors_in_world(world):
        try:
            if isinstance(actor, unreal.CameraActor):
                names = ops.actor_names(actor)
                if names is not None:
                    cameras.append((actor, names))
        except BaseException:
            continue
    wanted = (wanted or "").strip()
    listing = ops.describe_actors([actor for actor, _ in cameras], 12) or "keine"
    if not wanted:
        if len(cameras) == 1:
            return cameras[0][0]
        raise ops.OpsError("unreal.camera_name_required",
                           f"cameraName fehlt. Kameras der Karte: {listing}.")
    matches = ops.match_actors(cameras, wanted)
    if len(matches) == 1:
        return matches[0]
    if matches:
        raise ops.OpsError("unreal.camera_ambiguous",
                           f"{len(matches)} Kameras entsprechen {wanted}: {ops.describe_actors(matches)}.")
    raise ops.OpsError("unreal.camera_missing",
                       f"Die Kamera {wanted} wurde nicht gefunden. Kameras der Karte: {listing}. "
                       "unreal.camera operation=create legt eine an; für einen Blick ohne Kamera-Actor genügt "
                       "unreal.view.capture mit views.")


def camera_fov(camera):
    try:
        component = camera.get_component_by_class(unreal.CameraComponent)
        return float(component.field_of_view)
    except BaseException:
        return DEFAULT_FOV


def resolve_target(world, arguments, context=None):
    """Worauf Ansichten zielen: benannte Actors, ein Outliner-Ordner, ein Bereich, die Auswahl,
    sonst das in dieser Sitzung Geänderte und zuletzt der sichtbare Inhalt der Karte.

    Liefert {kind, center, radius, minimum, maximum, actorCount, description}.
    """
    arguments = arguments or {}
    names = arguments.get("actorNames")
    if isinstance(names, str):
        names = [part.strip() for part in names.split(",") if part.strip()]
    single = ops.text(arguments, "actorName")
    kind, actors, description = "", [], ""
    if "center" in arguments and arguments.get("center") not in (None, ""):
        center = ops.vector_from(arguments, "center")
        radius = float(ops.number(arguments, "radius", 1000.0))
        return {"kind": "area", "center": center, "radius": max(radius, 10.0),
                "minimum": tuple(value - radius for value in center),
                "maximum": tuple(value + radius for value in center), "actorCount": 0,
                "description": f"Bereich um ({center[0]:.0f}, {center[1]:.0f}, {center[2]:.0f}), Radius {radius:.0f} cm"}
    if names or single:
        actors = [ops.find_actor(world, name) for name in (list(names or []) + ([single] if single else []))]
        kind = "actors"
        description = "Actors " + ops.describe_actors(actors, 4)
    elif ops.text(arguments, "folder"):
        actors = actors_in_folder(world, ops.text(arguments, "folder"))
        if not actors:
            raise ops.OpsError("unreal.folder_empty",
                               f"Im Outliner-Ordner {ops.text(arguments, 'folder')} liegt kein Actor.")
        kind, description = "folder", f"Outliner-Ordner {ops.text(arguments, 'folder')} ({len(actors)} Actors)"
    elif ops.flag(arguments, "selected", False):
        try:
            actors = list(ops.actor_subsystem().get_selected_level_actors())
        except BaseException:
            actors = []
        kind, description = "selection", f"Auswahl ({len(actors)} Actors)"
    boxes = []
    scope = ops.text(arguments, "scope").lower()
    if kind == "selection" and not actors:
        raise ops.OpsError("unreal.selection_empty", "Im Editor ist kein Actor ausgewählt.")
    if not actors and scope not in ("scene", "map", "level", "karte", "all"):
        # Zuerst das seit der letzten Aufnahme Geänderte (das noch Ungeprüfte), sonst alles aus dieser Sitzung.
        world_path = world.get_path_name()
        recent = actors_by_path(world, ((context or {}).get("touchedSince") or {}).get(world_path))
        recent_boxes = touched_areas(world, context, "touchedAreasSince")
        if (recent or recent_boxes) and scope not in ("session", "sitzung"):
            actors, boxes, since = recent, recent_boxes, "seit der letzten Aufnahme"
        else:
            actors, boxes, since = touched_actors(world, context), touched_areas(world, context), "in dieser Sitzung"
        if actors or boxes:
            kind = "changed"
            description = (f"das {since} Gesetzte oder Geänderte ("
                           + ", ".join(part for part in (f"{len(actors)} Actors" if actors else "",
                                                         f"{len(boxes)} gestreute Flächen" if boxes else "") if part) + ")")
    if not actors and not boxes:
        actors = [actor for actor in ops.actors_in_world(world) if shows_content(actor)]
        kind, description = "scene", f"sichtbarer Inhalt der Karte ({len(actors)} Actors)"
    minimum, maximum, used = bounds_of(actors)
    for low, high in boxes:
        minimum = low if minimum is None else tuple(min(a, b) for a, b in zip(minimum, low))
        maximum = high if maximum is None else tuple(max(a, b) for a, b in zip(maximum, high))
    if minimum is None:
        raise ops.OpsError("unreal.frame_empty", "Das Ziel der Ansicht hat keine Ausdehnung.")
    center = tuple((low + high) / 2.0 for low, high in zip(minimum, maximum))
    radius = 0.5 * math.sqrt(sum((high - low) ** 2 for low, high in zip(minimum, maximum)))
    return {"kind": kind, "center": center, "radius": max(radius, 25.0), "minimum": minimum, "maximum": maximum,
            "actorCount": len(used), "description": description, "actors": used}


# Eine Ansicht von außen nützt nichts, wenn die Kamera in einer Baumkrone oder hinter einer Wand steht.
# Reihenfolge der Ausweichrichtungen: erst seitlich, dann steiler von oben.
DODGE_STEPS = ((45.0, None), (-45.0, None), (90.0, None), (-90.0, None), (135.0, None), (-135.0, None),
               (180.0, None), (0.0, -55.0), (90.0, -55.0), (180.0, -55.0), (-90.0, -55.0), (0.0, -80.0))


def sight_blockers(world, position, aim):
    """Was zwischen Kamera und Ziel steht: {Name: Anzahl der verdeckten Sichtlinien} (leer = freie Sicht)."""
    center, radius = aim["center"], aim["radius"]
    forward = tuple(c - p for c, p in zip(center, position))
    length = math.sqrt(sum(value * value for value in forward)) or 1.0
    forward = tuple(value / length for value in forward)
    right = (-forward[1], forward[0], 0.0)
    norm = math.hypot(right[0], right[1]) or 1.0
    right = (right[0] / norm, right[1] / norm, 0.0) if norm > 1e-6 else (0.0, 1.0, 0.0)
    up = (forward[1] * right[2] - forward[2] * right[1], forward[2] * right[0] - forward[0] * right[2],
          forward[0] * right[1] - forward[1] * right[0])
    reach = 0.4 * radius
    blockers = {}
    for side, rise in ((0.0, 0.0), (reach, 0.0), (-reach, 0.0), (0.0, reach), (0.0, -reach)):
        # Die Sichtlinie endet im Ziel, nicht unter seinem Boden: sonst gälte der Boden als Verdeckung.
        point = tuple(min(max(center[i] + right[i] * side + up[i] * rise,
                              center[i] - 0.8 * (center[i] - aim["minimum"][i])),
                          center[i] + 0.8 * (aim["maximum"][i] - center[i])) for i in range(3))
        try:
            hit = hit_fields(unreal.SystemLibrary.line_trace_single(
                world, unreal.Vector(*position), unreal.Vector(*point), unreal.TraceTypeQuery.TRACE_TYPE_QUERY1,
                True, list(aim.get("actors") or []), unreal.DrawDebugTrace.NONE, True))
        except BaseException:
            return {}
        # Treffer im Ziel selbst (sein Boden, sein Nachbar) verdecken es nicht.
        if hit is None or math.dist(hit["point"], center) <= radius:
            continue
        names = ops.actor_names(hit["actor"]) if hit.get("actor") is not None else None
        label = (names[1] or names[0]) if names else "Geometrie"
        blockers[label] = blockers.get(label, 0) + 1
    return blockers


def clear_orbit(world, aim, yaw, pitch, pose_for):
    """Sucht um das Ziel eine Richtung mit freier Sicht. Liefert (yaw, pitch, Hinweis).

    pose_for(yaw, pitch) rechnet die Kameraposition. Bleibt jede Richtung verdeckt, gilt die freieste.
    """
    if not aim.get("actors"):
        return yaw, pitch, ""
    blocked = sight_blockers(world, pose_for(yaw, pitch), aim)
    if not blocked:
        return yaw, pitch, ""
    names = ", ".join(sorted(blocked, key=lambda name: -blocked[name])[:2])
    best = (sum(blocked.values()), yaw, pitch)
    for turn, tilt in DODGE_STEPS:
        candidate = ((yaw + turn) % 360.0, pitch if tilt is None else min(pitch, tilt))
        count = sum(sight_blockers(world, pose_for(*candidate), aim).values())
        if count == 0:
            return candidate[0], candidate[1], f"ausgewichen, weil {names} die Sicht verdeckte"
        if count < best[0]:
            best = (count, candidate[0], candidate[1])
    if (best[1], best[2]) != (yaw, pitch):
        return best[1], best[2], f"ausgewichen, {names} verdeckt die Sicht weiter teilweise"
    return yaw, pitch, f"Sicht teilweise verdeckt durch {names}"


def ground_height(world, x, y, top, bottom, ignored=()):
    """Höhe der ersten Fläche unter (x, y) zwischen top und bottom oder None, wenn dort nichts ist."""
    try:
        hit = unreal.SystemLibrary.line_trace_single(
            world, unreal.Vector(x, y, top), unreal.Vector(x, y, bottom),
            unreal.TraceTypeQuery.TRACE_TYPE_QUERY1, True, list(ignored), unreal.DrawDebugTrace.NONE, True)
    except BaseException:
        return None
    return hit_fields(hit)


def hit_fields(hit):
    """Aus einem HitResult: {z, point, normal, actor} oder None ohne Treffer."""
    if hit is None:
        return None
    try:
        fields = hit.to_tuple()
    except BaseException:
        return None
    if len(fields) < 10 or not fields[0]:
        return None
    point, normal, actor = fields[5], fields[7], fields[9]
    return {"z": float(point.z), "point": (float(point.x), float(point.y), float(point.z)),
            "normal": (float(normal.x), float(normal.y), float(normal.z)), "actor": actor}


# Was selbst auf dem Boden steht, trägt nichts: ein Strahl von oben trifft zuerst die Baumkrone, und
# ohne diese Regel läge der gestreute Felsen in 14 m Höhe im Geäst und der Betrachter stünde auf dem Wipfel.
VEGETATION_WORDS = ("tree", "bush", "shrub", "plant", "foliage", "grass", "fern", "flower", "leaf", "leaves",
                    "vegetation", "ivy", "palm", "bamboo", "baum", "busch", "strauch", "pflanze", "gras", "farn",
                    "blume", "hecke")
SLENDER_RATIO = 1.5


def stands_on_ground(actor):
    """Steht dieser Actor selbst auf dem Boden (Pflanze, Mast, Stamm), statt etwas zu tragen?"""
    names = ops.actor_names(actor) or ("", "", "")
    try:
        class_name = actor.get_class().get_name()
    except BaseException:
        class_name = ""
    mesh_name = ""
    try:
        component = actor.get_component_by_class(unreal.StaticMeshComponent)
        mesh = component.get_editor_property("static_mesh") if component is not None else None
        mesh_name = mesh.get_name() if mesh is not None else ""
    except BaseException:
        pass
    # Nur der Name des Netzes zählt, nicht sein Ordner: ein Felsen aus "BroadleafForest" ist kein Blatt.
    described = " ".join((names[1] or "", mesh_name, class_name)).lower()
    if "foliage" in class_name.lower() or any(word in described for word in VEGETATION_WORDS):
        return True
    if "landscape" in class_name.lower():
        return False
    try:
        _, extent = actor.get_actor_bounds(False)
        return extent.z > SLENDER_RATIO * max(extent.x, extent.y, 1.0)
    except BaseException:
        return False


def floor_height(world, x, y, top, bottom, ignored=()):
    """Wie ground_height, aber durch Kronen, Büsche und Masten hindurch bis zu dem, was trägt."""
    skip = list(ignored)
    for _ in range(8):
        hit = ground_height(world, x, y, top, bottom, skip)
        if hit is None or hit.get("actor") is None or not stands_on_ground(hit["actor"]):
            return hit
        skip.append(hit["actor"])
    return None


def _ground_under(world, target):
    """Bodenhöhe unter der Mitte des Ziels: erste Fläche von oberhalb der Ausdehnung nach unten."""
    center = target["center"]
    hit = floor_height(world, center[0], center[1], target["maximum"][2] + 5000.0, target["minimum"][2] - 100000.0)
    # Trifft der Strahl das Ziel selbst (ein Fels), liegt der Boden an dessen Unterkante.
    if hit is None or hit["z"] > target["minimum"][2] + 0.5 * (target["maximum"][2] - target["minimum"][2]):
        return target["minimum"][2]
    return hit["z"]


def build_poses(world, views, target, fov=DEFAULT_FOV, aspect=DEFAULT_ASPECT, current=None, context=None):
    """Rechnet jede Ansicht zu {name, label, position, rotation, fieldOfView, distance, direction} aus.

    target ist das gemeinsame Ziel; eine Ansicht mit eigenem Ziel (actorName, folder, center) nutzt ihres.
    current ist die Pose des Viewports (Ort, Drehung); relative Ansichten bauen auf der vorigen auf.
    """
    grounds = {}
    poses = []
    previous = current
    for index, view in enumerate(views):
        kind = view["kind"]
        view_fov = float(view.get("fieldOfView") or (ORBIT_FOV if view.get("kind") == "orbit" else fov))
        aim = target
        if view.get("target"):
            aim = resolve_target(world, view["target"], context)
        if aim is None and kind in ("orbit", "eye", "inside"):
            raise ops.OpsError("unreal.frame_empty", "Für diese Ansicht fehlt ein Ziel (actorName, folder, center).")
        center = aim["center"] if aim is not None else None
        box = (aim["minimum"], aim["maximum"]) if aim is not None else None
        note = ""
        if kind in ("eye", "inside"):
            key = id(aim)
            if key not in grounds:
                grounds[key] = _ground_under(world, aim)
            ground = grounds[key]
        if kind == "current":
            if current is None:
                raise ops.OpsError("unreal.viewport_unreadable", "Die Pose des Editor-Viewports ist nicht lesbar.")
            position, rotation = current[0], current[1]
            distance = math.dist(position, center) if center is not None else 0.0
        elif kind == "relative":
            if previous is None:
                raise ops.OpsError("unreal.viewport_unreadable", "Die Pose des Editor-Viewports ist nicht lesbar.")
            position, rotation = relative_pose(previous[0], previous[1], view.get("move"), view.get("turn"),
                                               view.get("orbit"), center)
            distance = math.dist(position, center) if center is not None else 0.0
        elif kind == "camera":
            camera = find_camera(world, view.get("camera"))
            place, facing = camera.get_actor_location(), camera.get_actor_rotation()
            position, rotation = (place.x, place.y, place.z), (facing.pitch, facing.yaw, facing.roll)
            view_fov = float(view.get("fieldOfView") or camera_fov(camera))
            distance = math.dist(position, center) if center is not None else 0.0
        elif kind == "orbit":
            def placed(yaw, pitch, view=view, aim=aim, view_fov=view_fov, box=box):
                return orbit_pose(aim["center"], aim["radius"], yaw, pitch, view_fov, aspect,
                                  view.get("factor", 1.0), view.get("distance"), box)

            yaw, pitch, dodged = clear_orbit(world, aim, view["yaw"], view["pitch"],
                                             lambda yaw, pitch: placed(yaw, pitch)[0])
            if dodged:
                view = dict(view, yaw=yaw, pitch=pitch, label="Ausweichsicht")
                note = dodged
            position, rotation, distance = placed(view["yaw"], view["pitch"])
            if view["pitch"] <= -75.0 and not dodged:
                edges = {0: ("+X", "+Y"), 90: ("+Y", "-X"), 180: ("-X", "-Y"), 270: ("-Y", "+X")}
                top, right = edges.get(int(round(view["yaw"] % 360.0 / 90.0)) % 4 * 90, ("", ""))
                if top:
                    note = f"Bildoben = {top}, rechts = {right}"
        elif kind == "eye":
            position, rotation, distance = eye_pose(center, aim["radius"], view["yaw"], ground, view_fov, aspect, box)
            standing = floor_height(world, position[0], position[1], position[2] + 5000.0, position[2] - 100000.0)
            if standing is not None:
                position = (position[0], position[1], standing["z"] + EYE_HEIGHT)
                pitch, yaw = look_at_angles(position, center)
                rotation = (max(-35.0, min(35.0, pitch)), yaw, 0.0)
            note = "170 cm über dem Boden"
        elif kind == "inside":
            position, rotation, distance = inside_pose(center, view["yaw"], ground)
            note = "Standort in der Mitte des Ziels"
        else:
            position = view["position"]
            if "rotation" in view:
                rotation = view["rotation"]
            else:
                look = view.get("lookAt")
                if isinstance(look, (dict, list, tuple)) or (isinstance(look, str) and "," in look):
                    point = ops.vector_from({"lookAt": look}, "lookAt")
                elif isinstance(look, str) and look and look != "target":
                    origin, _ = ops.find_actor(world, look).get_actor_bounds(False)
                    point = (origin.x, origin.y, origin.z)
                elif center is not None:
                    point = center
                else:
                    raise ops.OpsError("unreal.view_invalid", "Die Pose braucht rotation oder lookAt.")
                pitch, yaw = look_at_angles(position, point)
                rotation = (pitch, yaw, 0.0)
            distance = math.dist(position, center) if center is not None else 0.0
        previous = (tuple(position), tuple(rotation))
        label = view.get("label") or kind
        if view.get("target") and aim is not None:
            label += " · " + aim["description"]
        poses.append({
            "index": index + 1,
            "name": view.get("name") or kind,
            "kind": kind,
            "label": label,
            "position": {"x": round(position[0], 1), "y": round(position[1], 1), "z": round(position[2], 1)},
            "rotation": {"pitch": round(rotation[0], 2), "yaw": round(rotation[1] % 360.0, 2),
                         "roll": round(rotation[2] if len(rotation) > 2 else 0.0, 2)},
            "fieldOfView": view_fov,
            "distance": round(distance, 1),
            "direction": describe_direction(rotation[1], rotation[0]),
            "note": note,
        })
    return poses


# ---------------------------------------------------------------------------
# Was eine Pose zeigt: Actors im Blickfeld, ohne Verdeckungsprüfung
# ---------------------------------------------------------------------------

def screen_side(horizontal, vertical):
    column = "links" if horizontal < -0.33 else "rechts" if horizontal > 0.33 else "Mitte"
    row = "oben" if vertical > 0.33 else "unten" if vertical < -0.33 else ""
    return (row + " " + column).strip()


def project_point(position, rotation, fov, aspect, point):
    """Lage eines Weltpunkts im Bild: (horizontal, vertikal) je -1…1 und Entfernung; None hinter der Kamera."""
    pitch, yaw = rotation[0], rotation[1]
    forward = forward_vector(pitch, yaw)
    right = (-math.sin(math.radians(yaw)), math.cos(math.radians(yaw)), 0.0)
    # Vorne × Rechts zeigt in Unreals Achsen (X vorne, Y rechts, Z oben) nach oben.
    up = (forward[1] * right[2] - forward[2] * right[1], forward[2] * right[0] - forward[0] * right[2],
          forward[0] * right[1] - forward[1] * right[0])
    delta = (point[0] - position[0], point[1] - position[1], point[2] - position[2])
    depth = sum(a * b for a, b in zip(delta, forward))
    if depth <= 1.0:
        return None
    half_width = math.tan(math.radians(fov) / 2.0) * depth
    half_height = half_width / max(aspect, 0.1)
    return (sum(a * b for a, b in zip(delta, right)) / half_width,
            sum(a * b for a, b in zip(delta, up)) / half_height, depth)


def visible_actors(world, pose, aspect=DEFAULT_ASPECT, limit=10, candidates=None):
    """Benannte Actors im Blickfeld einer Pose, die größten zuerst: Name, Bildlage, Entfernung."""
    position = (pose["position"]["x"], pose["position"]["y"], pose["position"]["z"])
    rotation = (pose["rotation"]["pitch"], pose["rotation"]["yaw"])
    fov = float(pose.get("fieldOfView") or DEFAULT_FOV)
    seen = []
    for actor in (candidates if candidates is not None else ops.actors_in_world(world)):
        try:
            if not shows_content(actor):
                continue
            origin, extent = actor.get_actor_bounds(False)
            size = max(extent.x, extent.y, extent.z)
            if size <= 0.0 or size > MAX_EXTENT:
                continue
            projected = project_point(position, rotation, fov, aspect, (origin.x, origin.y, origin.z))
            if projected is None or abs(projected[0]) > 1.05 or abs(projected[1]) > 1.05:
                continue
            share = size / (math.tan(math.radians(fov) / 2.0) * projected[2])
            if share < 0.01:
                continue
            seen.append((share, actor, projected))
        except BaseException:
            continue
    seen.sort(key=lambda item: -item[0])
    listed = []
    for share, actor, projected in seen[:limit]:
        names = ops.actor_names(actor)
        if names is None:
            continue
        listed.append({"actor": names[1] or names[0], "at": screen_side(projected[0], projected[1]),
                       "distance": round(projected[2]), "imageShare": round(min(share, 1.0), 2)})
    return listed, len(seen)


# ---------------------------------------------------------------------------
# Bildbogen: mehrere Bilder nebeneinander, beschriftet, ohne Zusatzbibliothek
# ---------------------------------------------------------------------------

def png_size(path):
    """(Breite, Höhe) einer PNG-Datei aus ihrem Kopf oder None."""
    try:
        with open(path, "rb") as stream:
            head = stream.read(24)
    except OSError:
        return None
    if len(head) < 24 or head[:8] != b"\x89PNG\r\n\x1a\n":
        return None
    return int.from_bytes(head[16:20], "big"), int.from_bytes(head[20:24], "big")


def sheet_layout(count, tile_width, tile_height, columns=None, label_height=SHEET_LABEL_HEIGHT, gap=SHEET_GAP):
    """Maße eines Bogens und die linke obere Ecke jeder Kachel."""
    columns = columns or grid_columns(count)
    rows = int(math.ceil(count / float(columns)))
    width = columns * tile_width + (columns + 1) * gap
    height = rows * (tile_height + label_height) + (rows + 1) * gap
    cells = [(gap + (index % columns) * (tile_width + gap),
              gap + (index // columns) * (tile_height + label_height + gap)) for index in range(count)]
    return width, height, cells


def write_target(world, target, output_path, quality=90):
    """Schreibt ein Render-Target als .jpg oder .png an genau diesen Pfad."""
    directory, filename = os.path.split(output_path)
    os.makedirs(directory, exist_ok=True)
    writer = getattr(unreal, "ImageWriteBlueprintLibrary", None)
    if writer is not None:
        try:
            options = unreal.ImageWriteOptions()
            jpeg = output_path.lower().endswith((".jpg", ".jpeg"))
            options.set_editor_property("format", unreal.DesiredImageFormat.JPG if jpeg else unreal.DesiredImageFormat.PNG)
            options.set_editor_property("compression_quality", int(quality) if jpeg else 0)
            options.set_editor_property("overwrite_file", True)
            options.set_editor_property("async_", False)
            writer.export_to_disk(target, output_path, options)
            if os.path.isfile(output_path) and os.path.getsize(output_path) > 8:
                return
        except BaseException:
            pass
    if not output_path.lower().endswith(".png"):
        raise RuntimeError("Dieser Editor schreibt Bildbögen nur als PNG.")
    stem = os.path.splitext(filename)[0]
    unreal.RenderingLibrary.export_render_target(world, target, directory, stem)
    # Die Engine schreibt je nach Version mit oder ohne Endung; am Ende liegt die Datei am Zielpfad.
    for candidate in (os.path.join(directory, stem), os.path.join(directory, stem + ".png")):
        if os.path.isfile(candidate) and os.path.getsize(candidate) > 8:
            if os.path.normcase(candidate) != os.path.normcase(output_path):
                os.replace(candidate, output_path)
            return
    raise RuntimeError("Der Bildbogen wurde nicht geschrieben.")


def _fit_text(text, width, scale):
    # Roboto braucht bei Maßstab 1 rund 7,4 Pixel je Zeichen; längere Texte enden mit "…".
    room = max(8, int((width - 14) / (7.4 * scale)))
    return text if len(text) <= room else text[:room - 1] + "…"


def compose_sheet(world, tiles, output_path, tile_width, tile_height, columns=None, label_scale=1.3,
                  two_lines=False):
    """Setzt Bilder zu einem beschrifteten Bogen zusammen und schreibt ihn als JPEG oder PNG.

    tiles: [{"file": Pfad eines Bildes, "label": "1 vorne", "note": "…"}]. Mit two_lines steht note in
    einer zweiten Zeile, sonst hinter label. Die Engine zeichnet selbst (Canvas auf ein Render-Target),
    es braucht keine Bildbibliothek im Editor-Python. Liefert (Breite, Höhe).
    """
    library = unreal.RenderingLibrary
    label_height = SHEET_LABEL_HEIGHT + (int(20 * label_scale) if two_lines else 0)
    width, height, cells = sheet_layout(len(tiles), tile_width, tile_height, columns, label_height)
    background = unreal.LinearColor(0.05, 0.05, 0.06, 1.0)
    # sRGB-Ziel: ein lineares RGBA8-Ziel gäbe die Bilder zu dunkel wieder.
    target = library.create_render_target2d(world, width, height, unreal.TextureRenderTargetFormat.RTF_RGBA8_SRGB,
                                            background, False)
    library.clear_render_target2d(world, target, background)
    font = unreal.load_asset("/Engine/EngineFonts/Roboto")
    white = unreal.load_asset("/Engine/EngineResources/WhiteSquareTexture")
    canvas, _, draw_context = library.begin_draw_canvas_to_render_target(world, target)

    def write(text, left, top):
        canvas.draw_text(font, _fit_text(text, tile_width, label_scale), unreal.Vector2D(left + 8, top),
                         unreal.Vector2D(label_scale, label_scale), unreal.LinearColor(1, 1, 1, 1), 0.0,
                         unreal.LinearColor(0, 0, 0, 1), unreal.Vector2D(1, 1), False, False, False,
                         unreal.LinearColor(0, 0, 0, 1))

    try:
        for tile, (left, top) in zip(tiles, cells):
            texture = library.import_file_as_texture2d(world, tile["file"]) if tile.get("file") else None
            if texture is not None:
                # Seitenverhältnis halten: breite Werbebilder nicht zu Eiern quetschen.
                draw_left, draw_top, draw_width, draw_height = left, top, tile_width, tile_height
                try:
                    source_width, source_height = texture.blueprint_get_size_x(), texture.blueprint_get_size_y()
                    if source_width > 0 and source_height > 0:
                        fit = min(tile_width / source_width, tile_height / source_height)
                        draw_width, draw_height = source_width * fit, source_height * fit
                        draw_left = left + (tile_width - draw_width) / 2
                        draw_top = top + (tile_height - draw_height) / 2
                except BaseException:
                    pass
                canvas.draw_texture(texture, unreal.Vector2D(draw_left, draw_top), unreal.Vector2D(draw_width, draw_height),
                                    unreal.Vector2D(0, 0), unreal.Vector2D(1, 1), unreal.LinearColor(1, 1, 1, 1),
                                    unreal.BlendMode.BLEND_OPAQUE, 0.0, unreal.Vector2D(0.5, 0.5))
            if white is not None:
                canvas.draw_texture(white, unreal.Vector2D(left, top + tile_height),
                                    unreal.Vector2D(tile_width, label_height), unreal.Vector2D(0, 0),
                                    unreal.Vector2D(1, 1), unreal.LinearColor(0.02, 0.02, 0.03, 1.0),
                                    unreal.BlendMode.BLEND_OPAQUE, 0.0, unreal.Vector2D(0.5, 0.5))
            label, note = str(tile.get("label") or ""), str(tile.get("note") or "")
            if font is None:
                continue
            if two_lines:
                if label:
                    write(label, left, top + tile_height + 5)
                if note:
                    write(note, left, top + tile_height + 5 + int(20 * label_scale))
            elif label or note:
                write(label + ("   " + note if note else ""), left, top + tile_height + 6)
    finally:
        library.end_draw_canvas_to_render_target(world, draw_context)
    write_target(world, target, output_path)
    return width, height
