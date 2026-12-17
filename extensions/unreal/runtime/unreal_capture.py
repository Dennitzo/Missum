# SPDX-License-Identifier: MIT
"""Szenenwerkzeuge des Missum-Unreal-Kanals: Aufnahme, Schauspieler, Kamera, Licht und Himmel.

Das Modul trägt sich in das Register von `unreal_ops` ein und wird von `unreal_bootstrap`
nach dem Kern geladen. Alle Aufrufe geschehen auf dem Spielthread.

Aufnahmen sind Aufträge über mehrere Bildwiederholungen. Der erste Aufruf stößt die Erzeugung
an und meldet `pending`; der Pump prüft jede Runde das Ergebnis, und `operation.status` liefert
die fertige Antwort. Der Editor-Thread wird dabei nie blockiert.

Die Aufnahme nutzt den von der Engine freigegebenen Konsolenweg `HighResShot` auf den aktiven
Editor-Viewport. Für eine Kameraaufnahme wird der Viewport zuerst an die Kamera gelegt und nach
der Aufnahme wiederhergestellt. Jede Antwort trägt ihren Aufnahmezweig; steht der Editorweg
nicht zur Verfügung, sagt die Antwort es ausdrücklich, damit ein Rückfall auf die
Fensteraufnahme nie als Editoraufnahme ausgegeben wird.
"""

import math
import os
import shutil
import time
import uuid

import unreal

import unreal_ops as ops
import unreal_views as views


CAPTURE_TIMEOUT_SECONDS = 120.0
STABLE_SECONDS = 2.0
# HighResShot silently does nothing in some editor configurations; try the next route after this.
FALLBACK_AFTER_SECONDS = 12.0
LIGHT_KINDS = {
    "directional": "DirectionalLight",
    "point": "PointLight",
    "spot": "SpotLight",
    "rect": "RectLight",
    "sky": "SkyLight",
}

_size_cache = {}


def _now():
    return time.monotonic()


# ---------------------------------------------------------------------------
# Viewportzugriff
# ---------------------------------------------------------------------------

_viewport_cache = {"key": None, "label": "", "tried": []}

# Die Engine adressiert Viewports über einen Namen; der Schlüssel des aktiven Fensters ist
# nicht dokumentiert. Suchen statt raten: der erste Schlüssel, der eine Antwort gibt, wird benutzt.
VIEWPORT_KEY_CANDIDATES = ("", "Editor", "Perspective", "ActiveEditorViewport", "None")


def viewport_key():
    if _viewport_cache["key"] is not None:
        return _viewport_cache["key"]
    handler = ops.level_subsystem()
    if handler is None:
        return None
    for candidate in VIEWPORT_KEY_CANDIDATES:
        try:
            key = unreal.Name(candidate) if candidate else unreal.Name._create()
        except BaseException:
            try:
                key = unreal.Name(candidate)
            except BaseException:
                continue
        try:
            info = handler.get_level_viewport_camera_info(key)
        except BaseException as error:
            _viewport_cache["tried"].append(f"{candidate or '<leer>'}: {type(error).__name__}")
            continue
        if info is None:
            _viewport_cache["tried"].append(f"{candidate or '<leer>'}: keine Antwort")
            continue
        _viewport_cache["key"] = key
        _viewport_cache["label"] = candidate or "<leer>"
        return key
    return None


def viewport_camera_info():
    """Ort und Blickrichtung des aktiven Editor-Viewports, so gut die Engine sie preisgibt."""
    handler = ops.level_subsystem()
    key = viewport_key()
    if handler is None or key is None:
        return None
    try:
        result = handler.get_level_viewport_camera_info(key)
        if isinstance(result, tuple) and len(result) >= 2:
            return result[0], result[1]
    except BaseException:
        return None
    return None


def viewport_fov(default=90.0):
    handler = ops.level_subsystem()
    key = viewport_key()
    if handler is None or key is None:
        return default
    try:
        value = handler.get_level_viewport_fov(key)
        return float(value) if value is not None else default
    except BaseException:
        return default


def set_viewport_camera_info(location, rotation):
    """Legt den aktiven Editor-Viewport fest. Die Engine akzeptiert je Version verschiedene Formen."""
    handler = ops.level_subsystem()
    key = viewport_key()
    if handler is None or location is None or rotation is None:
        return False, ("kein LevelEditorSubsystem, kein vorgabewert oder kein erreichbarer Viewport-Schlüssel "
                       f"(versucht: {', '.join(_viewport_cache['tried'])})")
    try:
        ops.call_any(handler, "set_level_viewport_camera_info",
                     [(location, rotation, key), (location, rotation)])
        return True, ""
    except ops.OpsError as error:
        return False, error.message


def camera_field_of_view(component):
    """Sichtfeld einer Kamerabauteils, über alle verfügbaren Zugriffsformen."""
    if component is None:
        return 90.0
    for attempt in (lambda: float(component.field_of_view),
                    lambda: float(component.get_field_of_view()),
                    lambda: float(component.get_editor_property("field_of_view"))):
        try:
            value = attempt()
            return float(value)
        except BaseException:
            continue
    return 90.0


# ---------------------------------------------------------------------------
# Viewport: Pose, Größe, Darstellung
# ---------------------------------------------------------------------------

VIEW_MODES = {
    "lit": "VMI_LIT", "unlit": "VMI_UNLIT", "wireframe": "VMI_BRUSH_WIREFRAME", "detaillighting": "VMI_LIT_DETAIL_LIGHTING",
    "lightingonly": "VMI_LIGHTING_ONLY", "reflections": "VMI_REFLECTION_OVERRIDE", "lightcomplexity": "VMI_LIGHT_COMPLEXITY",
    "shadercomplexity": "VMI_SHADER_COMPLEXITY", "collision": "VMI_COLLISION_VISIBILITY",
    "playercollision": "VMI_COLLISION_PAWN", "lod": "VMI_LOD_COLORATION", "pathtracing": "VMI_PATH_TRACING",
}
VIEW_MODE_ALIASES = {
    "beleuchtet": "lit", "unbeleuchtet": "unlit", "draht": "wireframe", "drahtgitter": "wireframe",
    "lighting": "lightingonly", "nurlicht": "lightingonly", "kollision": "collision", "default": "lit",
}


def _toolsets():
    try:
        import unreal_toolsets as toolsets
        return toolsets
    except BaseException:
        return None


def _editor_tool(tool, payload=None):
    toolsets = _toolsets()
    if toolsets is None:
        return False, None
    try:
        return toolsets.editor_tool(tool, payload)
    except BaseException:
        return False, None


def viewport_pose():
    """((x, y, z), (pitch, yaw, roll)) des aktiven Level-Viewports oder None."""
    available, value = _editor_tool("GetCameraTransform")
    if available and isinstance(value, dict):
        try:
            place, facing = value.get("location") or value["translation"], value["rotation"]
            return ((float(place["x"]), float(place["y"]), float(place["z"])),
                    (float(facing["pitch"]), float(facing["yaw"]), float(facing.get("roll", 0.0))))
        except (KeyError, TypeError, ValueError):
            pass
    info = viewport_camera_info()
    if info is None:
        return None
    return ((info[0].x, info[0].y, info[0].z), (info[1].pitch, info[1].yaw, info[1].roll))


def set_viewport_pose(position, rotation):
    """Legt den aktiven Level-Viewport auf eine Pose; (True, "") oder (False, Grund)."""
    toolsets = _toolsets()
    if toolsets is not None:
        try:
            available, _ = toolsets.editor_tool("SetCameraTransform", toolsets.camera_transform_payload(position, rotation))
            if available:
                return True, ""
        except BaseException as error:
            return False, f"{type(error).__name__}: {error}"
    return set_viewport_camera_info(ops.make_vector(position), ops.make_rotator(rotation))


def _active_key():
    handler = ops.level_subsystem()
    try:
        return handler.get_active_viewport_config_key()
    except BaseException:
        return viewport_key()


def viewport_size():
    """(Breite, Höhe) des Level-Viewports in Pixeln oder None."""
    try:
        size = unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_level_viewport_size()
        if size is not None and size.x > 0 and size.y > 0:
            return int(size.x), int(size.y)
    except BaseException:
        pass
    return None


def viewport_aspect():
    size = viewport_size()
    return size[0] / float(size[1]) if size else views.DEFAULT_ASPECT


def active_fov(default=90.0):
    handler = ops.level_subsystem()
    try:
        value = handler.get_level_viewport_fov(_active_key())
        return float(value) if value else default
    except BaseException:
        return viewport_fov(default)


def set_active_fov(value):
    try:
        ops.level_subsystem().set_level_viewport_fov(float(value), _active_key())
        return True
    except BaseException:
        return False


def game_view():
    try:
        return bool(ops.level_subsystem().editor_get_game_view(_active_key()))
    except BaseException:
        return None


def set_game_view(enabled):
    try:
        ops.level_subsystem().editor_set_game_view(bool(enabled), _active_key())
        return True
    except BaseException:
        return False


def view_mode_name(index=None):
    try:
        index = index if index is not None else unreal.AutomationLibrary.get_editor_active_viewport_view_mode()
        text = str(index).rpartition(".")[2].split(":")[0].strip("<> ")
    except BaseException:
        return ""
    for name, constant in VIEW_MODES.items():
        if constant == text:
            return name
    return text.replace("VMI_", "").lower()


def resolve_view_mode(value):
    """Der Engine-Wert einer Darstellung (lit, unlit, wireframe …) mit seinem Namen."""
    key = str(value or "").strip().lower().replace(" ", "").replace("_", "").replace("-", "")
    key = VIEW_MODE_ALIASES.get(key, key)
    constant = VIEW_MODES.get(key)
    index = getattr(unreal.ViewModeIndex, constant, None) if constant else None
    if index is None:
        raise ops.OpsError("unreal.view_mode_unknown",
                           f"Unbekannte Darstellung {value}. Möglich: " + ", ".join(sorted(VIEW_MODES)) + ".")
    return index, key


def set_view_mode(index):
    try:
        unreal.AutomationLibrary.set_editor_viewport_view_mode(index)
        return True
    except BaseException:
        return False


def invalidate_viewports():
    try:
        ops.level_subsystem().editor_invalidate_viewports()
    except BaseException:
        pass


# ---------------------------------------------------------------------------
# Aufnahme
# ---------------------------------------------------------------------------

def _screenshot_directories():
    found = []
    for call_name in ("screen_shot_dir", "project_saved_dir"):
        try:
            value = getattr(unreal.Paths, call_name)()
            if value:
                found.append(os.path.normpath(str(value)))
        except BaseException:
            continue
    return list(dict.fromkeys(found))


def _snapshot_pngs(directories):
    known = {}
    for directory in directories:
        if not os.path.isdir(directory):
            continue
        for current, subdirectories, filenames in os.walk(directory):
            if len(current.split(os.sep)) - len(directory.split(os.sep)) > 4:
                continue
            for filename in filenames:
                if not filename.lower().endswith(".png"):
                    continue
                full = os.path.join(current, filename)
                try:
                    known[full] = os.stat(full).st_size
                except OSError:
                    pass
    return known


def _newer_png(directories, known, since_wall, token=""):
    """Neueste Aufnahme dieses Auftrags. Mit token zählt nur eine Datei, deren Name ihn trägt:
    HighResShot schreibt oft erst Sekunden später, und eine verspätete Datei eines früheren
    Auftrags oder ein eigener HighResShot des Agenten darf nie als diese Aufnahme gelten."""
    best = None
    for path, size in _snapshot_pngs(directories).items():
        if path in known:
            continue
        if token and token not in os.path.basename(path):
            continue
        try:
            modified = os.stat(path).st_mtime
        except OSError:
            continue
        if modified < since_wall - 5:
            continue
        if best is None or modified > best[1]:
            best = (path, modified, size)
    return best


def _size_stable(path):
    try:
        size = os.stat(path).st_size
    except OSError:
        return False
    if size <= 8:
        return False
    state = _size_cache.setdefault(path, {"size": size, "seen": _now()})
    if state["size"] != size:
        state["size"] = size
        state["seen"] = _now()
        return False
    return _now() - state["seen"] >= STABLE_SECONDS


def _fail(record, code, message):
    record.update({"state": "failed", "errorCode": code, "errorMessage": message})


def _complete(record, output_path, route):
    try:
        info = os.stat(output_path)
    except OSError:
        _fail(record, "unreal.capture_missing", "Die Aufnahme wurde nicht als Datei geschrieben.")
        return
    record.update({
        "state": "completed",
        "path": output_path,
        "bytes": int(info.st_size),
        "renderMode": route,
        "captureRoute": route,
    })


def _public(record):
    return {key: value for key, value in record.items()
            if not key.startswith("_") and key not in ("startedAt", "startedWall")}


def _shows_text(shows):
    """Actors im Blickfeld als kurze Zeilen: Name (Bildlage, Entfernung)."""
    return [f"{item['actor']} ({item['at']}, {item['distance'] / 100.0:.0f} m)" for item in shows or []]


def _output_path(arguments, context):
    root = ops.capture_root(context)
    if not root:
        raise ops.OpsError("unreal.capture_root_missing",
                           "Das Missum-Aufnahmeverzeichnis wurde dem Editor nicht mitgeteilt.")
    output_path = ops.text(arguments, "outputPath")
    if not output_path or not os.path.isabs(output_path):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel fehlt oder ist kein absoluter Pfad.")
    output_path = os.path.normpath(output_path)
    if not output_path.lower().endswith(".png"):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel muss auf .png enden.")
    real_root = os.path.realpath(root).lower()
    real_target = os.path.realpath(output_path).lower()
    if not real_target.startswith(real_root + os.sep):
        raise ops.OpsError("unreal.capture_path",
                           f"Das Bildziel liegt nicht im Aufnahmeordner des Projekts ({root}).")
    os.makedirs(root, exist_ok=True)
    if os.path.exists(output_path):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel existiert bereits.")
    return output_path


SOURCE_ALIASES = {"": "viewport", "view": "viewport", "level": "viewport", "scene": "viewport", "kamera": "camera",
                  "window": "editor", "ui": "editor", "fenster": "editor", "screen": "editor", "screenshot": "editor"}
TARGET_ARGUMENTS = ("actorName", "actorNames", "folder", "center", "selected", "scope")
# So viele Bilder rendert der Viewport an einer neuen Pose, bevor aufgenommen wird: zeitliche Glättung,
# Lumen und nachgeladene Texturen brauchen nach einem Kamerasprung einige Bilder.
WARM_FRAMES = 8
WARM_SECONDS = 0.2


@ops.operation("view.capture", "Nimmt die Szene aus einer oder mehreren Ansichten auf, eine Kamera oder das Editorfenster.")
def op_view_capture(arguments, context):
    operation_id = ops.text(arguments, "operationId")
    if not operation_id:
        raise ops.OpsError("unreal.operation_id_required", "Eine Aufnahme braucht eine operationId.")
    output_path = _output_path(arguments, context)
    source = ops.text(arguments, "source", "viewport").strip().lower()
    source = SOURCE_ALIASES.get(source, source)
    if source not in ("viewport", "camera", "editor"):
        raise ops.OpsError("unreal.capture_source", "source ist viewport (Standard), camera oder editor.")
    world = ops.current_world()
    record = {
        "state": "pending",
        "operationId": operation_id,
        "projectPath": context.get("projectPath", ""),
        "instanceId": context.get("instanceId", ""),
        "world": world.get_path_name() if world is not None else "",
        "source": source,
        "cameraRequest": ops.text(arguments, "cameraName"),
        "path": output_path,
        "startedAt": _now(),
        "startedWall": time.time(),
        "attempts": [],
        "_restore": None,
    }
    if source == "editor":
        return _editor_capture(record, output_path, context)
    if ops.in_play_session():
        raise ops.OpsError("unreal.pie_running",
                           "Die Spielvorschau läuft; der Editor hat währenddessen keine aufnehmbare Editorwelt. "
                           "Beende die Vorschau (unreal.python: LevelEditorSubsystem.editor_request_end_play()) "
                           "oder nimm das Editorfenster mit source=editor auf.")
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")

    wanted = arguments.get("views", arguments.get("view"))
    targeted = any(arguments.get(key) not in (None, "", [], False) for key in TARGET_ARGUMENTS)
    if source == "camera" or (record["cameraRequest"] and wanted in (None, "", [])):
        record["source"] = source = "camera"
        expanded = views.expand_views([{"cameraName": record["cameraRequest"] or "?"}])
        if not record["cameraRequest"]:
            expanded[0]["camera"] = ""
    elif wanted in (None, "", []):
        # Ohne Vorgabe: was geändert oder genannt wurde, aus vier Blickwinkeln; sonst der Viewport, wie er steht.
        changed = bool(views.touched_actors(world, context) or views.touched_areas(world, context))
        expanded = views.expand_views("check" if (targeted or changed) else None)
        record["viewsDefault"] = "check" if (targeted or changed) else "current"
    else:
        expanded = views.expand_views(wanted)
    needs_target = targeted or any(view["kind"] in ("orbit", "eye", "inside") and not view.get("target")
                                   or view["kind"] == "relative" and view.get("orbit") and not view.get("target")
                                   or view["kind"] == "pose" and view.get("lookAt") == "target"
                                   for view in expanded)
    target = None
    try:
        target = views.resolve_target(world, arguments, context)
    except ops.OpsError:
        if needs_target:
            raise
    current = viewport_pose()
    aspect = viewport_aspect()
    fov = active_fov()
    # Ein hochkant oder sehr schmal angedockter Viewport gäbe hochkant Bilder, in denen eine Landschaft oder
    # Szene nur ein Viertel füllt. Dann ohne Viewport über SceneCapture im Breitformat aufnehmen.
    portrait_viewport = None
    if aspect < 1.1 and source != "camera" and not ops.text(arguments, "viewMode"):
        portrait_viewport = viewport_size()
        aspect = views.DEFAULT_ASPECT
    poses = views.build_poses(world, expanded, target, fov, aspect, current, context)
    content = [actor for actor in ops.actors_in_world(world) if views.shows_content(actor)][:4000]
    for pose in poses:
        pose["shows"], pose["showsCount"] = views.visible_actors(world, pose, aspect, 8, content)
    record["views"] = poses
    record["_marksCaptured"] = bool(target is not None and target["kind"] == "changed" and needs_target)
    if target is not None and needs_target:
        record["target"] = {"kind": target["kind"], "description": target["description"],
                            "center": {"x": round(target["center"][0], 1), "y": round(target["center"][1], 1),
                                       "z": round(target["center"][2], 1)},
                            "radius": round(target["radius"], 1)}
    if source == "camera":
        pose = poses[0]
        record["cameraName"] = views.find_camera(world, expanded[0].get("camera")).get_path_name()
        record["position"], record["rotation"], record["fieldOfView"] = pose["position"], pose["rotation"], pose["fieldOfView"]
    context.setdefault("operations", {})[operation_id] = record

    view_mode = None
    if ops.text(arguments, "viewMode"):
        view_mode = resolve_view_mode(ops.text(arguments, "viewMode"))
    job = {
        "index": 0, "frames": 0, "since": 0.0, "moved": False, "files": [],
        "annotate": ops.flag(arguments, "annotate", False),
        "keepView": ops.flag(arguments, "keepView", False),
        "gameView": ops.flag(arguments, "gameView", True),
        "viewMode": view_mode,
        "aspect": aspect, "viewportFov": fov,
        "restorePose": current, "restoreGame": None, "restoreMode": None, "fovChanged": False,
        "width": int(ops.number(arguments, "width", 1920)), "height": int(ops.number(arguments, "height", 1080)),
    }
    if portrait_viewport:
        record["attempts"].append(f"Viewport {portrait_viewport[0]}x{portrait_viewport[1]} hochkant: SceneCapture 16:9")
        return _scene_capture_views(record, world, job, context)
    toolsets = _toolsets()
    ready = False
    try:
        ready = (toolsets is not None and toolsets.viewport_capture_route() is not None
                 and toolsets.editor_tool("GetCameraTransform")[0])
    except BaseException:
        ready = False
    if not ready:
        record["attempts"].append("Epics Viewport-Aufnahme nicht geladen")
        if len(poses) == 1:
            return _legacy_capture(record, arguments, world, poses[0], current)
        return _scene_capture_views(record, world, job, context)
    record["_job"] = job
    record["route"] = "editorToolsetCapture"
    _begin_job(record)
    _advance_job(record, context)
    if record.get("state") == "pending":
        return {"state": "pending", "operationId": operation_id, "route": record["route"], "views": len(poses)}
    return _public(record)


def _editor_capture(record, output_path, context):
    """Das ganze Editorfenster mit Menüs, Outliner, Details und allen offenen Asset-Editoren."""
    toolsets = _toolsets()
    raw = None
    try:
        raw = toolsets.capture_editor_image() if toolsets is not None else None
    except BaseException as error:
        raise ops.OpsError("unreal.capture_failed", f"Das Editorfenster ließ sich nicht aufnehmen: {error}")
    if raw is None:
        raise ops.OpsError("unreal.capture_route_unavailable",
                           "source=editor braucht das EditorToolset (UE 5.8+). Ersatz: image.input operation=windows "
                           "und capture mit der Fensterkennung des Editors.")
    with open(output_path, "wb") as stream:
        stream.write(raw)
    size = views.png_size(output_path) or (0, 0)
    record.update({"layout": "editor", "width": size[0], "height": size[1], "views": [],
                   "images": [{"index": 1, "label": "Editorfenster", "path": output_path}],
                   "sightPrompt": "Bildschirmfoto des gesamten Unreal-Editors: Menüs, Werkzeugleiste, Viewport, "
                                  "Outliner, Details und offene Asset-Editoren. Ränder ohne Fenster sind schwarz."})
    record["attempts"].append("EditorAppToolset.CaptureEditorImage")
    context.setdefault("operations", {})[record["operationId"]] = record
    _complete(record, output_path, "editorWindowCapture")
    return _public(record)


def _begin_job(record):
    """Stellt den Viewport für die Aufnahmen ein; _end_job macht jede dieser Änderungen rückgängig."""
    job = record["_job"]
    if job["gameView"]:
        before = game_view()
        if before is False and set_game_view(True):
            job["restoreGame"] = False
    if job["viewMode"] is not None:
        try:
            before = unreal.AutomationLibrary.get_editor_active_viewport_view_mode()
        except BaseException:
            before = None
        if set_view_mode(job["viewMode"][0]):
            job["restoreMode"] = before
            record["viewMode"] = job["viewMode"][1]


def _end_job(record):
    job = record.get("_job")
    if not job or job.get("ended"):
        return
    job["ended"] = True
    if job["restoreGame"] is not None:
        set_game_view(job["restoreGame"])
    if job["restoreMode"] is not None:
        set_view_mode(job["restoreMode"])
    if job["fovChanged"]:
        set_active_fov(job["viewportFov"])
    if job["moved"] and not job["keepView"] and job["restorePose"] is not None:
        set_viewport_pose(job["restorePose"][0], job["restorePose"][1])
    if job["moved"] and job["keepView"]:
        record["viewportMoved"] = True
    invalidate_viewports()


def _pose_tuple(pose):
    return ((pose["position"]["x"], pose["position"]["y"], pose["position"]["z"]),
            (pose["rotation"]["pitch"], pose["rotation"]["yaw"], pose["rotation"]["roll"]))


def _advance_job(record, context):
    """Eine Runde eines Aufnahmeauftrags: Viewport an die nächste Pose legen, einige Bilder rendern lassen,
    aufnehmen. Liegen alle Ansichten vor, werden sie beschriftet und zum Bogen gesetzt."""
    job = record["_job"]
    poses = record["views"]
    ops.stay_awake(context, 2.0)
    try:
        while job["index"] < len(poses):
            pose = poses[job["index"]]
            position, rotation = _pose_tuple(pose)
            in_place = pose["kind"] == "current" and not job["moved"]
            if job["frames"] == 0 and not in_place:
                moved, reason = set_viewport_pose(position, rotation)
                if not moved:
                    raise ops.OpsError("unreal.capture_viewport_uncontrolled",
                                       "Der Editor-Viewport ließ sich nicht an die Ansicht legen: " + reason)
                job["moved"] = True
                if abs(pose["fieldOfView"] - job["viewportFov"]) > 0.5 or job["fovChanged"]:
                    job["fovChanged"] = set_active_fov(pose["fieldOfView"]) or job["fovChanged"]
                job["frames"], job["since"] = 1, _now()
                invalidate_viewports()
                return
            if not in_place and (job["frames"] < WARM_FRAMES or _now() - job["since"] < WARM_SECONDS):
                job["frames"] += 1
                invalidate_viewports()
                return
            toolsets = _toolsets()
            transform = None if in_place else {
                "location": pose["position"], "rotation": pose["rotation"], "scale": {"x": 1.0, "y": 1.0, "z": 1.0}}
            captured = toolsets.capture_viewport(transform, job["annotate"])
            if captured is None:
                raise ops.OpsError("unreal.capture_failed", "Epics Viewport-Aufnahme lieferte kein Bild.")
            raw, meta = captured
            stem = os.path.splitext(record["path"])[0]
            raw_path = f"{stem}-raw{job['index'] + 1}.png"
            with open(raw_path, "wb") as stream:
                stream.write(raw)
            job["files"].append(raw_path)
            used = (meta or {}).get("cameraFOV")
            if in_place and isinstance((meta or {}).get("cameraLocation"), dict):
                pose["position"] = {key: round(float(value), 1) for key, value in meta["cameraLocation"].items()}
            try:
                if used is not None and abs(float(used) - float(pose["fieldOfView"])) > 0.5:
                    pose["capturedFieldOfView"] = float(used)
            except (TypeError, ValueError):
                pass
            job["index"] += 1
            job["frames"] = 0
        _end_job(record)
        _finish_views(record, context)
    except ops.OpsError as error:
        _end_job(record)
        _discard(job["files"])
        _fail(record, error.code, error.message)
    except BaseException as error:
        _end_job(record)
        _discard(job["files"])
        _fail(record, "unreal.capture_failed", f"{type(error).__name__}: {error}"[:600])


def _discard(paths):
    for path in paths:
        try:
            os.remove(path)
        except OSError:
            pass


def _caption(pose):
    text = f"{pose['index']} {pose['label']} · {pose['direction']}"
    return text + (f" · {pose['note']}" if pose.get("note") else "")


def _finish_views(record, context, route="editorToolsetCapture"):
    """Aus den Rohbildern der Ansichten werden die Ergebnisbilder: eines allein bleibt, wie es ist;
    mehrere bekommen ihre Beschriftung ins Bild und stehen zusätzlich gemeinsam auf einem Bogen."""
    job = record.get("_job") or {}
    files = job.get("files") or []
    poses = record["views"]
    world = ops.current_world()
    stem = os.path.splitext(record["path"])[0]
    size = views.png_size(files[0]) or (1920, 1080)
    if len(files) == 1:
        os.replace(files[0], record["path"])
        poses[0]["path"] = record["path"]
        record.update({"layout": "single", "width": size[0], "height": size[1]})
    else:
        try:
            width = min(size[0], views.VIEW_MAX_WIDTH)
            height = int(round(width * size[1] / float(size[0])))
            for pose, raw_path in zip(poses, files):
                pose["path"] = f"{stem}-{pose['index']}.jpg"
                views.compose_sheet(world, [{"file": raw_path, "label": _caption(pose)}], pose["path"],
                                    width, height, 1, 1.3)
            tile = views.SHEET_TILE_WIDTH if len(files) <= 4 else 800
            sheet = stem + ".jpg"
            sheet_size = views.compose_sheet(
                world, [{"file": raw_path, "label": _caption(pose)} for pose, raw_path in zip(poses, files)],
                sheet, tile, int(round(tile * size[1] / float(size[0]))), None, 1.1)
        finally:
            _discard(files)
        record.update({"layout": f"sheet {views.grid_columns(len(files))} Spalten", "path": sheet,
                       "width": sheet_size[0], "height": sheet_size[1]})
    record["images"] = [{"index": pose["index"], "label": pose["label"], "path": pose["path"]} for pose in poses]
    record["sightPrompt"] = _sight_prompt(record, world)
    for pose in poses:
        pose["shows"] = _shows_text(pose.get("shows"))
    if job.get("annotate"):
        record["annotated"] = True
        # Epics Beschriftungen liegen genau auf den Actors und verdecken kleine Objekte.
        record["annotationNote"] = ("Raster und Namen dienen der Orientierung und können kleine Objekte verdecken; "
                                    "das Aussehen mit einer Aufnahme ohne annotate prüfen.")
    for pose in poses:
        if pose.get("capturedFieldOfView"):
            record["fieldOfViewNote"] = (f"Aufgenommen mit dem Viewport-Blickwinkel {pose['capturedFieldOfView']:g}° statt "
                                         f"{pose['fieldOfView']:g}°: Position und Richtung stimmen, der Bildausschnitt weicht ab.")
    if record.get("viewsDefault") == "current":
        record["viewsHint"] = ("Aufgenommen wurde der Viewport, wie er steht. Mit views (check, around, top, eye4, overview, "
                               "inside4 oder eigenen Posen) und einem Ziel (actorName, actorNames, folder, center+radius) "
                               "zeigt ein Aufruf mehrere Blickwinkel.")
    record["attempts"].append(".".join(_toolsets().viewport_capture_route() or ("Epic", "Viewport-Aufnahme")).rpartition("Toolset.")[2] if route == "editorToolsetCapture" else route)
    if record.pop("_marksCaptured", False) and world is not None:
        views.mark_captured(world, context)
    _complete(record, record["path"], route)


def _sight_prompt(record, world):
    """Was das Bild zeigt, in Worten: die Grundlage der Sichtprüfung durch ein Bildmodell."""
    poses = record["views"]
    target = record.get("target") or {}
    package = record.get("world", "").split(".")[0]
    lines = [f"Aufnahme aus dem Unreal-Editor, Karte {package}."
             + (f" Ziel: {target['description']}." if target.get("description") else "")]
    if len(poses) > 1:
        lines.append(f"{len(poses)} Ansichten derselben Szene, jede unten im Bild beschriftet:")
    for pose in poses:
        place = pose["position"]
        line = (f"{pose['index']} {pose['label']}: {pose['direction']}, Kamera bei "
                f"({place['x']:.0f}, {place['y']:.0f}, {place['z']:.0f})")
        if pose.get("note"):
            line += f", {pose['note']}"
        if pose.get("shows"):
            line += ". Im Blickfeld: " + ", ".join(f"{item['actor']} ({item['at']})" for item in pose["shows"][:6])
            if pose.get("showsCount", 0) > 6:
                line += f" und {pose['showsCount'] - 6} weitere"
        lines.append(line + ".")
    lines.append("Achsen: X vorne, Y rechts, Z oben; 100 Einheiten sind 1 m. Die Liste im Blickfeld prüft keine Verdeckung.")
    return "\n".join(lines)


def _scene_capture_views(record, world, job, context):
    """Ohne EditorToolset: jede Ansicht über ein SceneCapture2D, ohne den Viewport zu bewegen."""
    record["_job"] = job
    stem = os.path.splitext(record["path"])[0]
    width = max(320, min(job["width"], views.VIEW_MAX_WIDTH))
    height = int(round(width / max(job["aspect"], 0.1)))
    try:
        for pose in record["views"]:
            position, rotation = _pose_tuple(pose)
            path = _scene_capture(world, ops.make_vector(position), ops.make_rotator(rotation), pose["fieldOfView"],
                                  width, height, os.path.dirname(record["path"]),
                                  f"{os.path.basename(stem)}-raw{pose['index']}")
            job["files"].append(path)
        record["route"] = "sceneCapture"
        _finish_views(record, context, "sceneCapture")
    except BaseException as error:
        _discard(job["files"])
        _fail(record, "unreal.capture_failed",
              f"Keine Editoraufnahme möglich ({type(error).__name__}: {error}). "
              "Als Rückfall steht die Fensteraufnahme über image.input offen.")
    return _public(record)


def _legacy_capture(record, arguments, world, pose, current):
    """Editoren ohne EditorToolset: HighResShot auf den Viewport, danach die übrigen Rückfallwege."""
    operation_id = record["operationId"]
    record["route"] = "highResShot"
    record["token"] = "MissumShot_" + uuid.uuid4().hex[:16]
    record["_pose"] = pose
    if pose["kind"] != "current":
        if current is not None:
            record["_restore"] = current
        position, rotation = _pose_tuple(pose)
        moved, reason = set_viewport_pose(position, rotation)
        if not moved:
            _fail(record, "unreal.capture_viewport_uncontrolled",
                  "Der Editor-Viewport ließ sich nicht auf die Ansicht legen: " + reason + ". "
                  "Als Rückfall steht die Fensteraufnahme über image.input offen.")
            return {"state": "failed", "operationId": operation_id,
                    "errorCode": "unreal.capture_viewport_uncontrolled",
                    "errorMessage": record.get("errorMessage", ""), "route": "viewportMove"}
    directories = _screenshot_directories()
    record["directories"] = directories
    record["_known"] = _snapshot_pngs(directories)
    width = int(ops.number(arguments, "width", 1920))
    height = int(ops.number(arguments, "height", 1080))
    record["width"], record["height"] = width, height
    command = f"HighResShot {width}x{height} filename={record['token']}"
    try:
        unreal.SystemLibrary.execute_console_command(world, command)
        record["attempts"].append(f"{command} gesendet")
    except BaseException as error:
        _fail(record, "unreal.capture_route_unavailable",
              f"Der Editorweg HighResShot steht nicht zur Verfügung ({error}). "
              "Nutze die Fensteraufnahme über image.input mit der Fensterkennung des Editors.")
        _restore_viewport(record)
        return {"state": "failed", "operationId": operation_id, "route": record["route"]}
    return {"state": "pending", "operationId": operation_id, "route": record["route"]}


def _restore_viewport(record):
    restore = record.pop("_restore", None)
    if restore is None:
        return
    set_viewport_pose(restore[0], restore[1])


def _complete_legacy(record, output_path, route):
    size = views.png_size(output_path) or (record.get("width", 0), record.get("height", 0))
    pose = record.get("_pose")
    if pose is not None:
        pose["path"] = output_path
        record["images"] = [{"index": 1, "label": pose["label"], "path": output_path}]
        record["sightPrompt"] = _sight_prompt(record, ops.current_world())
        pose["shows"] = _shows_text(pose.get("shows"))
    record.update({"layout": "single", "width": size[0], "height": size[1]})
    _complete(record, output_path, route)


def advance_captures(context):
    """Rückt laufende Aufträge weiter; wird vom Pump in jeder Runde gerufen."""
    for record in list((context.get("operations") or {}).values()):
        if record.get("state") != "pending":
            continue
        if record.get("_job") is not None:
            _advance_job(record, context)
            continue
        if "token" not in record:
            continue
        output_path = record.get("path", "")
        found = _newer_png(record.get("directories", []), record.get("_known") or {},
                           record.get("startedWall", 0), record.get("token", ""))
        if found is not None and _size_stable(found[0]):
            try:
                os.makedirs(os.path.dirname(output_path), exist_ok=True)
                shutil.copyfile(found[0], output_path)
            except OSError as error:
                _fail(record, "unreal.capture_copy_failed", str(error))
            record["engineFile"] = found[0] if found else ""
            _restore_viewport(record)
            _complete_legacy(record, output_path, record.get("route", "highResShot"))
            continue
        if _try_next_route(record):
            continue
        if _now() - record.get("startedAt", 0) > CAPTURE_TIMEOUT_SECONDS:
            _restore_viewport(record)
            _fail(record, "unreal.capture_timeout",
                  f"Die Editoraufnahme kam innerhalb von {int(CAPTURE_TIMEOUT_SECONDS)} Sekunden nicht an "
                  f"(Suchordner: {', '.join(record.get('directories', []))}). "
                  "Als Rückfall steht die Fensteraufnahme über image.input offen.")


def _try_next_route(record):
    """Wechselt nach FALLBACK_AFTER_SECONDS ohne Datei auf den nächsten Aufnahmeweg."""
    started = record.get("routeStartedAt", record.get("startedAt", 0))
    if _now() - started < FALLBACK_AFTER_SECONDS:
        return False
    route = record.get("route", "highResShot")
    world = ops.current_world()
    width = int(record.get("width", 1920))
    height = int(record.get("height", 1080))
    if route == "highResShot":
        record["route"] = "automationScreenshot"
        record["routeStartedAt"] = _now()
        try:
            name = record.get("token") or ("MissumCapture_" + uuid.uuid4().hex[:16])
            unreal.AutomationLibrary.take_high_res_screenshot(width, height, name)
            record["attempts"].append("AutomationLibrary.take_high_res_screenshot gesendet")
        except BaseException as error:
            record["attempts"].append(f"AutomationLibrary nicht verfügbar ({error})")
            record["routeStartedAt"] = started - FALLBACK_AFTER_SECONDS
        return True
    if route == "automationScreenshot":
        record["route"] = "sceneCapture"
        record["routeStartedAt"] = _now()
        try:
            pose = record.get("_pose")
            position, rotation = _pose_tuple(pose) if pose is not None else viewport_pose()
            path = _scene_capture(world, ops.make_vector(position), ops.make_rotator(rotation),
                                  (pose or {}).get("fieldOfView"), width, height, os.path.dirname(record["path"]),
                                  "missum-scene-" + record.get("operationId", "x")[:12])
            if os.path.normcase(path) != os.path.normcase(record["path"]):
                os.replace(path, record["path"])
            _restore_viewport(record)
            _complete_legacy(record, record["path"], "sceneCapture")
        except BaseException as error:
            record["attempts"].append(f"SceneCapture2D fehlgeschlagen ({type(error).__name__}: {error})")
            # Der letzte Weg ist gescheitert: sofort melden statt bis zur Zeitgrenze zu warten.
            _restore_viewport(record)
            _fail(record, "unreal.capture_failed",
                  "Keine Editoraufnahme möglich (" + "; ".join(record["attempts"]) + "). "
                  "Als Rückfall steht die Fensteraufnahme über image.input offen.")
        return True
    return False


def _scene_capture(world, location, rotation, field_of_view, width, height, directory, name):
    """Rendert eine Pose über ein SceneCapture2D in eine PNG-Datei und gibt deren Pfad zurück."""
    target = unreal.RenderingLibrary.create_render_target2d(
        world, width, height, unreal.TextureRenderTargetFormat.RTF_RGBA8)
    # Der Hilfs-Actor ist flüchtig (transient) und darf die Karte nicht als geändert zurücklassen:
    # das löste später Unreals Speicherabfrage aus.
    package_name = world.get_outermost().get_name()
    dirty_before = package_name in ops.dirty_package_names()
    handler = ops.actor_subsystem()
    actor, _ = ops.call_any(handler, "spawn_actor_from_class",
                            [(unreal.SceneCapture2D, location, rotation, True), (unreal.SceneCapture2D, location, rotation)])
    try:
        component = actor.get_component_by_class(unreal.SceneCaptureComponent2D)
        component.set_editor_property("texture_target", target)
        component.set_editor_property("capture_source", unreal.SceneCaptureSource.SCS_FINAL_COLOR_LDR)
        if field_of_view:
            component.set_editor_property("fov_angle", float(field_of_view))
        # Eine einzelne Aufnahme hat keine Vorgeschichte: Lumen-Spiegelungen und Belichtung zeigten dann flache
        # Böden als Spiegel mit kopfstehenden Bäumen. Zustand behalten und zweimal vorlaufen lassen.
        try:
            component.set_editor_property("always_persist_rendering_state", True)
        except Exception:
            pass
        for _ in range(2):
            component.capture_scene()
        component.capture_scene()
        path = os.path.join(directory, name + ".png")
        views.write_target(world, target, path)
        return path
    finally:
        actor.destroy_actor()
        # A saved map that was clean before goes back to clean: its content is unchanged again.
        if not dirty_before and package_name in ops.dirty_package_names() and not package_name.startswith("/Temp/"):
            try:
                handler = ops.level_subsystem()
                if handler is not None:
                    handler.save_current_level()
            except Exception:
                pass


# ---------------------------------------------------------------------------
# Schauspieler: nachlesen, ändern, entfernen, prüfen
# ---------------------------------------------------------------------------

@ops.operation("actor.verify", "Prüft Lage, Ausdehnung, Materialfelder und Blickfeldzugehörigkeit.")
def op_actor_verify(arguments, context):
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    actor = ops.find_actor(world, ops.text(arguments, "actorName") or ops.text(arguments, "name"))
    result = ops.actor_report(actor)
    result["world"] = world.get_path_name()

    fields = []
    try:
        for component in actor.get_components_by_class(unreal.PrimitiveComponent):
            info = {"component": component.get_name(), "classPath": ops.class_path(component)}
            try:
                info["materials"] = [
                    {"slot": index, "material": item.get_path_name() if item is not None else None}
                    for index, item in enumerate(component.get_materials() or [])
                ]
            except BaseException:
                pass
            try:
                info["slotNames"] = [str(item) for item in component.get_material_slot_names()]
            except BaseException:
                pass
            fields.append(info)
    except BaseException:
        pass
    result["materialFields"] = fields

    reference_label = ops.text(arguments, "referenceActor")
    origin, extent = actor.get_actor_bounds(False)
    if reference_label:
        reference = ops.find_actor(world, reference_label)
        distance = reference.get_actor_location().distance_to(origin)
        result["distanceToReference"] = float(distance)
    if "referencePosition" in arguments:
        point = ops.make_vector(ops.vector_from(arguments, "referencePosition"))
        result["distanceToReferencePosition"] = float(point.distance_to(origin))

    camera_position, camera_rotation, camera_fov, view_source = None, None, 90.0, ""
    wanted_camera = ops.text(arguments, "cameraName")
    if wanted_camera:
        camera = _find_camera(world, wanted_camera)
        camera_position = camera.get_actor_location()
        camera_rotation = camera.get_actor_rotation()
        component = _camera_component(camera)
        camera_fov = camera_field_of_view(component)
        view_source = wanted_camera
    else:
        info = viewport_camera_info()
        if info is not None:
            camera_position, camera_rotation = info
            camera_fov = viewport_fov(camera_fov)
            view_source = f"editor-viewport ({_viewport_cache['label']})"
    if camera_position is not None:
        # Vektorlänge wird selbst berechnet: length ist hier eine Methode, keine Zahl.
        delta = (origin.x - camera_position.x, origin.y - camera_position.y,
                 origin.z - camera_position.z)
        distance = math.sqrt(delta[0] ** 2 + delta[1] ** 2 + delta[2] ** 2)
        forward = camera_rotation.get_forward_vector()
        cosine = 0.0
        if distance > 0:
            cosine = (delta[0] * forward.x + delta[1] * forward.y + delta[2] * forward.z) / distance
        angle = math.degrees(math.acos(max(-1.0, min(1.0, cosine))))
        half = camera_fov / 2.0
        result["camera"] = {
            "source": view_source,
            "position": ops.vector_dict(camera_position),
            "rotation": {"pitch": float(camera_rotation.pitch), "yaw": float(camera_rotation.yaw),
                         "roll": float(camera_rotation.roll)},
            "fieldOfView": camera_fov,
        }
        result["distanceToCamera"] = distance
        result["angleToCameraView"] = angle
        result["inView"] = bool(angle <= half and (not result.get("maxDistance")
                                                   or distance <= float(result.get("maxDistance"))))
    if "expectLocation" in arguments:
        # Wie place und set: die Actor-Position (Pivot). Früher zählte die Mitte der Begrenzung; bei
        # einem importierten Mesh mit Pivot unten (E2E-Lauf 5) lag sie 50 cm daneben.
        expected = ops.vector_from(arguments, "expectLocation")
        tolerance = float(ops.number(arguments, "tolerance", 5.0))
        pivot = actor.get_actor_location()
        delta = math.sqrt(sum((a - b) ** 2 for a, b in zip((pivot.x, pivot.y, pivot.z), expected)))
        center_delta = math.sqrt(sum((a - b) ** 2 for a, b in zip((origin.x, origin.y, origin.z), expected)))
        result["locationDelta"] = delta
        result["locationMatches"] = bool(delta <= tolerance)
        result["boundsCenterDelta"] = center_delta
        result["boundsCenterMatches"] = bool(center_delta <= tolerance)
    if "expectExtent" in arguments:
        expected = ops.vector_from(arguments, "expectExtent")
        deltas = [abs(a - b) for a, b in zip((extent.x, extent.y, extent.z), expected)]
        result["extentDelta"] = max(deltas)
    result["operationId"] = ops.text(arguments, "operationId")
    return result


def _find_camera(world, wanted):
    return views.find_camera(world, wanted)


def _camera_component(camera):
    try:
        component = camera.get_component_by_class(unreal.CameraComponent)
        if component is not None:
            return component
    except BaseException:
        pass
    return ops.attribute(camera, "camera_component")


# ---------------------------------------------------------------------------
# Kamera
# ---------------------------------------------------------------------------

@ops.operation("camera.create", "Erzeugt eine Kamera in der offenen Welt, optional mit Sichtfeld.")
def op_camera_create(arguments, context):
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    name = ops.text(arguments, "cameraName")
    if not name:
        raise ops.OpsError("unreal.camera_arguments", "Ein Kameraname fehlt.")
    for actor in ops.actors_in_world(world):
        try:
            if name in (actor.get_name(), actor.get_actor_label()):
                raise ops.OpsError("unreal.camera_exists", "Eine Kamera mit diesem Namen existiert bereits.")
        except BaseException:
            continue
    position = ops.make_vector(ops.vector_from(arguments, "position"))
    rotation = ops.make_rotator(ops.angles_from(arguments, "rotation"))
    handler = ops.actor_subsystem()
    if handler is None:
        raise ops.OpsError("unreal.actor_subsystem_missing", "Der Editor stellt kein EditorActorSubsystem zur Verfügung.")
    # World.spawn_actor gibt es über Python nicht; erzeugt wird über dasselbe System wie bei Grundformen.
    created, form = ops.call_any(handler, "spawn_actor_from_class", [(unreal.CameraActor, position, rotation)])
    if created is None:
        raise ops.OpsError("unreal.camera_failed", "Die Kamera konnte nicht erstellt werden.")
    created.set_actor_label(name)
    component = _camera_component(created)
    fov = ops.number(arguments, "fieldOfView")
    if component is not None and fov is not None:
        try:
            component.field_of_view = float(fov)
        except BaseException:
            pass
    if component is not None and ops.number(arguments, "aperture") is not None:
        settings = ops.attribute(component, "post_process_settings")
        if settings is not None:
            try:
                settings.set_editor_property("camera_aperture", float(ops.number(arguments, "aperture")))
            except BaseException:
                pass
    ops.mark_world_dirty(world)
    result = ops.actor_report(created)
    result["fieldOfView"] = camera_field_of_view(component)
    result["worldDirty"] = True
    result["operationId"] = ops.text(arguments, "operationId")
    result["message"] = "Kamera erstellt; die Karte enthält ungespeicherte Änderungen."
    return result


@ops.operation("camera.set", "Setzt Ort, Drehung, Sichtfeld, Blende und Schärfewerte einer Kamera.")
def op_camera_set(arguments, context):
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    camera = _find_camera(world, ops.text(arguments, "cameraName"))
    changed = []
    if "position" in arguments:
        camera.set_actor_location(ops.make_vector(ops.vector_from(arguments, "position")), False, False)
        changed.append("position")
    if "rotation" in arguments:
        camera.set_actor_rotation(ops.make_rotator(ops.angles_from(arguments, "rotation")), False)
        changed.append("rotation")
    component = _camera_component(camera)
    if component is None:
        raise ops.OpsError("unreal.camera_component_missing", "Die Kamera hat keine Bauteilzugabe.")
    for property_name, argument_name in (("field_of_view", "fieldOfView"),
                                         ("near_clip_plane", "nearClip"),
                                         ("far_clip_plane", "farClip"),
                                         ("aspect_ratio", "aspectRatio")):
        value = ops.number(arguments, argument_name)
        if value is not None and ops.set_if_present(component, property_name, float(value)):
            changed.append(argument_name)
    settings = ops.attribute(component, "post_process_settings")
    if settings is not None:
        for property_name, argument_name in (("camera_aperture", "aperture"),
                                             ("focus_distance", "focusDistance"),
                                             ("depth_of_field_blur_radius", "blurRadius"),
                                             ("motion_blur_amount", "motionBlur")):
            value = ops.number(arguments, argument_name)
            if value is not None and ops.set_if_present(settings, property_name, float(value)):
                changed.append(argument_name)
    ops.mark_world_dirty(world)
    result = ops.actor_report(camera)
    result["changed"] = changed
    result["fieldOfView"] = camera_field_of_view(component)
    result["operationId"] = ops.text(arguments, "operationId")
    return result


@ops.operation("camera.frame", "Richtet eine Kamera oder den Viewport auf Actors, einen Ordner, einen Bereich oder die Karte.")
def op_camera_frame(arguments, context):
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    # Ohne cameraName wird der Editor-Viewport selbst ausgerichtet; der Agent wollte im Livetest
    # genau das ("Karte ins Bild rücken") und bekam nur camera_name_required.
    camera = _find_camera(world, ops.text(arguments, "cameraName")) if ops.text(arguments, "cameraName") else None
    target = views.resolve_target(world, arguments, context)
    fov = camera_field_of_view(_camera_component(camera)) if camera is not None else active_fov()
    aspect = viewport_aspect()
    pitch = float(ops.number(arguments, "pitch", -25.0))
    yaw = float(ops.number(arguments, "yaw", 225.0))
    position, angles, distance = views.orbit_pose(target["center"], target["radius"], yaw, pitch, fov, aspect, 1.0,
                                                  ops.number(arguments, "distance"),
                                                  (target["minimum"], target["maximum"]))
    if camera is None:
        moved, reason = set_viewport_pose(position, angles)
        if not moved:
            raise ops.OpsError("unreal.viewport_uncontrolled", "Der Editor-Viewport ließ sich nicht ausrichten: " + reason)
        invalidate_viewports()
        result = {"target": "editorViewport", "position": ops.vector_dict(ops.make_vector(position)),
                  "rotation": ops.rotation_dict(ops.make_rotator(angles))}
    else:
        camera.set_actor_location(ops.make_vector(position), False, False)
        camera.set_actor_rotation(ops.make_rotator(angles), False)
        ops.mark_world_dirty(world)
        result = ops.actor_report(camera)
    result["frame"] = {
        "center": {"x": target["center"][0], "y": target["center"][1], "z": target["center"][2]},
        "radius": target["radius"],
        "distance": distance,
        "fieldOfView": fov,
        "actorCount": target["actorCount"],
        "aimedAt": target["description"],
    }
    result["operationId"] = ops.text(arguments, "operationId")
    return result


NAVIGATION_KEYS = ("position", "location", "rotation", "lookAt", "move", "turn", "orbit", "preset", "yaw", "pitch",
                   "distance")


@ops.operation("camera.view", "Liest oder steuert den Editor-Viewport: Ort, Blick, Bewegen, Kreisen, Darstellung.")
def op_camera_view(arguments, context):
    """Der Viewport wie von Hand: hinfliegen, umsehen, um ein Ziel kreisen, Darstellung wechseln.

    Ohne Angaben meldet der Aufruf nur, wo der Viewport steht und was er zeigt. Der Viewport gehört
    nicht zur Karte: nichts hieran ändert die Karte oder verlangt eine Sichtprüfung.
    """
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    current = viewport_pose()
    if current is None:
        raise ops.OpsError("unreal.viewport_unreadable", "Die Pose des Editor-Viewports ist nicht lesbar.")
    changed = []
    aspect = viewport_aspect()
    if ops.number(arguments, "fieldOfView") is not None and set_active_fov(ops.number(arguments, "fieldOfView")):
        changed.append("fieldOfView")
    fov = active_fov()
    targeted = any(arguments.get(key) not in (None, "", [], False) for key in TARGET_ARGUMENTS)
    navigates = targeted or any(key in arguments for key in NAVIGATION_KEYS)
    target = None
    if navigates:
        try:
            target = views.resolve_target(world, arguments, context)
        except ops.OpsError:
            if targeted or "orbit" in arguments:
                raise
        entry = {key: arguments[key] for key in NAVIGATION_KEYS if key in arguments}
        if targeted and not entry:
            entry = {"preset": "iso"}
        view = views.expand_views([entry])[0]
        # Der Viewport behält sein Blickfeld; die Pose wird dafür berechnet, nicht für das der Aufnahmen.
        view.setdefault("fieldOfView", fov)
        pose = views.build_poses(world, [view], target, fov, aspect, current, context)[0]
        position, rotation = _pose_tuple(pose)
        moved, reason = set_viewport_pose(position, rotation)
        if not moved:
            raise ops.OpsError("unreal.viewport_uncontrolled", "Der Editor-Viewport ließ sich nicht bewegen: " + reason)
        changed.append("pose")
    if ops.text(arguments, "viewMode"):
        index, name = resolve_view_mode(ops.text(arguments, "viewMode"))
        if set_view_mode(index):
            changed.append("viewMode")
    if "gameView" in arguments and set_game_view(ops.flag(arguments, "gameView", False)):
        changed.append("gameView")
    if changed:
        invalidate_viewports()
    now = viewport_pose() or current
    pose = {"position": {"x": round(now[0][0], 1), "y": round(now[0][1], 1), "z": round(now[0][2], 1)},
            "rotation": {"pitch": round(now[1][0], 2), "yaw": round(now[1][1] % 360.0, 2), "roll": round(now[1][2], 2)},
            "fieldOfView": active_fov()}
    shows, total = views.visible_actors(world, pose, aspect, 12)
    size = viewport_size()
    result = {
        "target": "editorViewport",
        "position": pose["position"], "rotation": pose["rotation"], "fieldOfView": pose["fieldOfView"],
        "direction": views.describe_direction(pose["rotation"]["yaw"], pose["rotation"]["pitch"]),
        "viewMode": view_mode_name(), "gameView": game_view(),
        "size": {"width": size[0], "height": size[1]} if size else None,
        "changed": changed,
        "shows": _shows_text(shows), "showsCount": total,
        "showsNote": "Actors im Blickfeld, die größten zuerst; Verdeckung ist nicht geprüft.",
        "nextStep": "unreal.view.capture mit views=current nimmt genau diese Ansicht auf.",
    }
    if target is not None and navigates:
        result["aimedAt"] = target["description"]
    result["operationId"] = ops.text(arguments, "operationId")
    return result


# Der Pump in unreal_bootstrap ruft pro Runde genau diese Weiterführung auf.
ops.TICK_HANDLERS["advance"] = advance_captures
