# SPDX-License-Identifier: MIT
"""Operationsregister des Missum-Kanals für den Unreal Editor.

Der Kanal in `unreal_bootstrap.py` ruft ausschließlich `handle` und `tick` aus diesem
Modul auf, und zwar nur aus dem über `unreal.register_ticker_callback` angemeldeten
Pump heraus. Damit geschehen alle Editorzugriffe auf dem Spielthread; es gibt keinen
zweiten Thread, der Unreal-Objekte berührt.

Jede Operation gibt ein Wörterbuch zurück oder löst `OpsError` aus. Der Kanal übersetzt
`OpsError` in die Antwort `{ok: false, error: {code, message}}`, die der Missum-Adapter
bereits versteht. Die Form der Antworten entspricht dem Vertrag, den das frühere
eigene C++-Editor-Plugin geliefert hat.
"""

import hashlib
import json
import os
import re
import time

import unreal


PROTOCOL = 1
RUNTIME_VERSION = "0.7.1"
CHANNEL = "python"

# Obergrenzen, damit eine einzelne Antwort nie unbegrenzt groß wird.
MAX_ACTORS_REPORTED = 512
MAX_ITEMS_REPORTED = 400
# Bis zu dieser Größe nennt der Status jeden Actor; darüber eine Zusammenfassung. Eine Karte mit
# hunderten namenlosen StaticMeshActor füllte sonst jede Statusantwort mit 20 KB ohne Aussage.
STATUS_ACTOR_LIST = 60

# Änderungen brauchen eine Vorgangskennung und werdenquittiert, damit ein wiederholter
# Aufruf derselben Kennung nicht noch einmal schreibt.
MUTATING_COMMANDS = (
    "blueprint.", "camera.", "view.capture", "level.", "asset.", "material.", "actor.",
    "light.", "sky.", "class.", "python.", "toolset.", "landscape.", "pcg.", "project.", "ui.", "editor.",
)
# camera.frame moves the camera and therefore counts as a change.
READONLY_COMMANDS = ("read", "status", "list", "probe", "search", "verify", "describe", "types", "docs",
                     "overview", "preview", "view", "snapshot", "look", "plugins", "graphs", "nodes", "skills")

OPERATIONS = {}
CAPABILITY_LIMITS = {}
# Während das Spiel im Editor (PIE) läuft, sind nur Ansehen und Bedienen erlaubt. Eine Änderung an Assets
# legt sonst Spielobjekte in den Undo-Puffer, und das Spielende bricht den Editor mit
# "Old GameInstance not cleaned up by GC" ab.
PLAY_SAFE_COMMANDS = ("editor.", "ui.preview", "view.", "camera.")
# Epics Toolsets, die das laufende Spiel bedienen, ansehen oder messen (ab UE 5.9); alle anderen ändern Assets.
PLAY_SAFE_TOOLSETS = {
    "inputtoolset", "widgetexecutorsubsystem", "widgetfindersubsystem", "scenecapturetoolset", "slateinspectortoolset",
    "umgdebuggersubsystem", "editorapptoolset", "consolesubsystem", "logsubsystem", "cheatstoolset",
    "rewinddebuggertoolset", "rewinddebuggervlogtoolset", "csvprofilertoolset", "memorytoolset", "statstoolset",
    "gpuprofilertoolset", "abilitysysteminspectortoolset",
}


def play_safe(command, arguments):
    if command.startswith(PLAY_SAFE_COMMANDS):
        return True
    if command == "toolset.call":
        return str((arguments or {}).get("toolset") or "").rpartition(".")[2].strip().lower() in PLAY_SAFE_TOOLSETS
    return False


def playing_world():
    try:
        return unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_game_world()
    except BaseException:
        return None


class OpsError(Exception):
    """Fachliche Ablehnung eines Auftrags; wird zu einer Fehlerantwort mit Code."""

    def __init__(self, code, message):
        super().__init__(message)
        self.code = code
        self.message = message


def operation(name, description=""):
    """Registriert eine Operation unter dem Kommandonamen des Adaptervertrags."""

    def decorator(function):
        OPERATIONS[name] = function
        function.operation_description = description
        return function

    return decorator


def limit(name, message):
    """Hält eine Fähigkeitsgrenze fest, die der Status offen ausweist."""
    CAPABILITY_LIMITS[name] = message


def handle(command, arguments, context):
    """Führt ein Kommando aus und erzwingt die Vorgangskennung für Änderungen."""
    if not isinstance(command, str) or not command:
        raise OpsError("unreal.command_missing", "Es fehlt ein Kommandoname.")
    function = OPERATIONS.get(command)
    if function is None:
        if command in KNOWN_UNIMPLEMENTED:
            raise OpsError("unreal.capability_unavailable", KNOWN_UNIMPLEMENTED[command])
        raise OpsError("unreal.command_unknown",
                       f"Dieser Unreal-Kanal kennt das Kommando {command} nicht. "
                       f"Verfügbare Kommandos: {', '.join(sorted(OPERATIONS))}.")
    stay_awake(context, 1.5)
    if is_mutating(command) and not play_safe(command, arguments) and playing_world() is not None:
        raise OpsError("unreal.play_running",
                       "Das Spiel läuft gerade im Editor (PIE). Während des Spiels sind nur Ansehen und Bedienen "
                       "erlaubt (unreal.ui operation=preview mit press, moveTo und observe; operation=act; view.capture; "
                       "unreal.toolset call für InputToolset, WidgetExecutorSubsystem, WidgetFinderSubsystem, "
                       "SceneCaptureToolset, Konsole und Log). Erst "
                       "beenden: unreal.ui operation=preview stop=true, dann die Änderung wiederholen.")
    if is_mutating(command):
        operation_id = text(arguments, "operationId")
        if not operation_id:
            raise OpsError("unreal.operation_id_required",
                           "Änderungen benötigen eine operationId.")
        fingerprint = command + ":" + json.dumps(arguments, sort_keys=True, ensure_ascii=False, default=str)
        digest = hashlib.sha256(fingerprint.encode("utf-8")).hexdigest()
        ledger = context.setdefault("ledger", {})
        if operation_id in ledger:
            previous = ledger[operation_id]
            if previous["digest"] != digest:
                raise OpsError("unreal.operation_conflict",
                               "operationId wurde bereits mit anderen Argumenten verwendet.")
            return previous["result"]
        result = function(arguments, context)
        if len(ledger) >= 4096:
            ledger.pop(next(iter(ledger)), None)
        ledger[operation_id] = {"digest": digest, "result": result}
        return result
    return function(arguments, context)


def tick(context):
    """Rückt laufende Mehrbild-Aufträge weiter; wird in jeder Pump-Runde gerufen.

    Jeder Handler läuft für sich: ein Fehler in einem (etwa einer Aufnahme) hält die anderen
    (etwa ein asynchrones Toolset-Ergebnis) nicht auf.
    """
    failure = None
    for handler in list(TICK_HANDLERS.values()):
        try:
            handler(context)
        except BaseException as error:  # noqa: BLE001 - der Pump meldet den ersten Fehler
            failure = failure or error
    if failure is not None:
        raise failure


TICK_HANDLERS = {}

# Im Hintergrund drosselt der Editor sich auf etwa drei Bilder je Sekunde ("Weniger CPU im Hintergrund").
# Missum arbeitet fast immer mit einem Editor im Hintergrund: jede Antwort wartete dann bis zu 330 ms und
# eine Aufnahme aus mehreren Blickwinkeln viele Sekunden. Solange Aufträge laufen, wird die Drossel
# ausgesetzt und danach wieder so gesetzt, wie der Nutzer sie hatte. Gespeichert wird nichts.
PERFORMANCE_SETTINGS = "/Script/UnrealEd.Default__EditorPerformanceSettings"
THROTTLE_PROPERTY = "bThrottleCPUWhenNotForeground"


def _performance_settings():
    try:
        return unreal.find_object(None, PERFORMANCE_SETTINGS)
    except BaseException:
        return None


def stay_awake(context, seconds=1.5):
    """Hält den Editor für die nächsten Sekunden auf voller Bildrate, auch wenn er im Hintergrund liegt."""
    if context is None:
        return
    state = context.setdefault("awake", {"until": 0.0, "restore": False})
    state["until"] = max(state["until"], time.monotonic() + float(seconds))
    if state["restore"]:
        return
    settings = _performance_settings()
    if settings is None:
        return
    try:
        if bool(settings.get_editor_property(THROTTLE_PROPERTY)):
            settings.set_editor_property(THROTTLE_PROPERTY, False)
            state["restore"] = True
    except BaseException:
        pass


def _rest_when_idle(context):
    state = (context or {}).get("awake")
    if not state or not state["restore"] or time.monotonic() < state["until"]:
        return
    if any(record.get("state") == "pending" for record in (context.get("operations") or {}).values()):
        return
    settings = _performance_settings()
    try:
        if settings is not None:
            settings.set_editor_property(THROTTLE_PROPERTY, True)
    except BaseException:
        pass
    state["restore"] = False


TICK_HANDLERS["awake"] = _rest_when_idle


def is_mutating(command):
    if not command.startswith(MUTATING_COMMANDS):
        return False
    tail = command.split(".")[-1]
    return not any(marker in tail for marker in READONLY_COMMANDS)


# ---------------------------------------------------------------------------
# Argument- und Objektzugriffe
# ---------------------------------------------------------------------------

def text(arguments, name, default=""):
    if not isinstance(arguments, dict):
        return default
    value = arguments.get(name)
    if isinstance(value, str):
        return value
    if value is None:
        return default
    return str(value)


def number(arguments, name, default=None):
    if not isinstance(arguments, dict):
        return default
    value = arguments.get(name)
    if isinstance(value, bool):
        return default
    if isinstance(value, (int, float)):
        return float(value)
    if isinstance(value, str):
        try:
            return float(value)
        except ValueError:
            return default
    return default


def flag(arguments, name, default=False):
    if not isinstance(arguments, dict):
        return default
    value = arguments.get(name)
    if isinstance(value, bool):
        return value
    if isinstance(value, str):
        return value.strip().lower() in ("1", "true", "ja", "on")
    if value is None:
        return default
    return bool(value)


def mapping(arguments, name):
    if not isinstance(arguments, dict):
        return {}
    value = arguments.get(name)
    return value if isinstance(value, dict) else {}


def attribute(obj, snake_name, *fallback_names):
    """Liest eine Editor-Eigenschaft, zuerst über Reflection, dann als Attribut."""
    for name in (snake_name,) + fallback_names:
        try:
            return obj.get_editor_property(name)
        except BaseException:
            pass
        try:
            return getattr(obj, name)
        except BaseException:
            pass
    return None


def capture_root(context):
    """Ablage der Aufnahmen: <Projektordner der Sitzung>/Captures/Unreal, nie ein temporärer Ordner.

    Dieselbe Regel nutzen UnrealApplicationLauncher.CaptureDirectory und der Unreal-Adapter. Nur ohne
    Projektordner (Kanalprüfung von Hand) gilt MISSUM_UNREAL_CAPTURE_ROOT.
    """
    workspace = (context or {}).get("workspace") or ""
    if workspace:
        return os.path.join(os.path.normpath(workspace), "Captures", "Unreal")
    return (context or {}).get("captureRoot") or ""


def enum_name(value):
    """Epics Python-Enums als Namen ("BS_UP_TO_DATE"), nicht als "<BlueprintStatus.BS_UP_TO_DATE: 3>"."""
    name = getattr(value, "name", None)
    return name if isinstance(name, str) and name else str(value)


def call(obj, name, *arguments, **keyword):
    try:
        return getattr(obj, name)(*arguments, **keyword)
    except BaseException as error:
        raise OpsError("unreal.engine_call_failed",
                       f"{type(error).__name__} beim Aufruf von {name}: {error}")


def vector_dict(value):
    if value is None:
        return {}
    return {"x": float(value.x), "y": float(value.y), "z": float(value.z)}


def rotation_dict(value):
    if value is None:
        return {}
    return {"pitch": float(value.pitch), "yaw": float(value.yaw), "roll": float(value.roll)}


def scale_dict(value):
    if value is None:
        return {}
    return {"x": float(value.x), "y": float(value.y), "z": float(value.z)}


def class_path(obj):
    try:
        return obj.get_class().get_path_name()
    except BaseException:
        return ""


# ---------------------------------------------------------------------------
# Editorzugänge
# ---------------------------------------------------------------------------

def subsystem(class_name):
    try:
        return unreal.get_editor_subsystem(getattr(unreal, class_name))
    except BaseException:
        return None


def actor_subsystem():
    return subsystem("EditorActorSubsystem")


def level_subsystem():
    return subsystem("LevelEditorSubsystem")


def asset_subsystem():
    return subsystem("EditorAssetSubsystem")


def current_world():
    """Die gerade im Editor geöffnete Welt, über das Schauspiellersystem ermittelt."""
    handler = actor_subsystem()
    if handler is not None:
        try:
            world = handler.get_world()
            if world is not None:
                return world
        except BaseException:
            pass
    level_handler = level_subsystem()
    if level_handler is not None:
        try:
            return level_handler.get_current_level().get_world()
        except BaseException:
            pass
    return None


def actors_in_world(world=None):
    world = world if world is not None else current_world()
    if world is None:
        return []
    handler = actor_subsystem()
    if handler is not None:
        try:
            return list(handler.get_all_level_actors())
        except BaseException:
            pass
    try:
        return list(world.get_levels()[0].get_actors())
    except BaseException:
        return []


def valid_asset_path(path):
    """True für einen Paketpfad im Projektinhalt, so wie neue Assets ihn brauchen (/Game/Ordner/Name)."""
    return isinstance(path, str) and path.startswith("/Game/") and ".." not in path \
        and "\\" not in path and "//" not in path


# Andere Werkzeugteile nennen dasselbe Asset materialPath oder blueprintPath (material assign); im
# E2E-Lauf 5 schickte das Modell materialPath an material edit und wurde abgewiesen.
ASSET_PATH_ALIASES = ("materialPath", "blueprintPath", "meshPath")
ASSET_FILE_SUFFIXES = (".uasset", ".umap")
_QUOTED_REFERENCE = re.compile(r"^[A-Za-z0-9_./]*'([^']+)'$")
_DRIVE_PATH = re.compile(r"^[A-Za-z]:/")
_PLUGIN_CONTENT = re.compile(r"/plugins/(?:.*/)?([^/]+)/content/", re.IGNORECASE)


def normalize_asset_reference(value):
    """Liest eine Assetangabe so, wie Modelle und Menschen sie schreiben.

    Liefert ("path", "/Game/Ordner/Name") oder ("name", "SM_Fels") für einen bloßen Namen. Angenommen
    werden Paketpfad, Objektpfad (/Game/A/B.B), Verweistext (StaticMesh'/Game/A/B.B'), Pfade ohne
    führenden Schrägstrich (Game/A/B, Content/A/B.uasset), Rückstriche und Dateipfade auf der Platte
    (…/Content/A/B.uasset, auch aus einem Plugin). Abgelehnt wird nur, was aus dem Inhalt hinausführt.
    """
    raw = str(value or "").strip().strip('"').strip()
    quoted = _QUOTED_REFERENCE.match(raw)
    if quoted:
        raw = quoted.group(1).strip()
    raw = raw.replace("\\", "/")
    drive = bool(_DRIVE_PATH.match(raw))
    while "//" in raw:
        raw = raw.replace("//", "/")
    if not raw:
        raise OpsError("unreal.invalid_asset", "Es fehlt eine Assetangabe.")
    if ".." in raw.split("/"):
        raise OpsError("unreal.invalid_asset", "Assetangaben dürfen kein .. enthalten.")
    for suffix in ASSET_FILE_SUFFIXES:
        if raw.lower().endswith(suffix):
            raw = raw[:-len(suffix)]
            break
    lowered = raw.lower()
    marker = lowered.rfind("/content/")
    if drive or (marker > 0 and not raw.startswith("/")):
        # Ein Dateipfad: alles hinter Content/ ist der Paketpfad, in einem Plugin unter dessen Namen.
        if marker < 0:
            raise OpsError("unreal.invalid_asset",
                           f"{value} liegt in keinem Content-Ordner. Assets heißen /Game/Ordner/Name.")
        plugin = _PLUGIN_CONTENT.search(raw[:marker + len("/content/")])
        raw = ("/" + plugin.group(1) if plugin else "/Game") + "/" + raw[marker + len("/content/"):]
    elif not raw.startswith("/"):
        head, _, rest = raw.partition("/")
        if head.lower() in ("game", "content") and rest:
            raw = "/Game/" + rest
        elif "/" in raw:
            raw = "/Game/" + raw
        else:
            return "name", raw.split(".", 1)[0]
    raw = raw.rstrip("/")
    folder, _, leaf = raw.rpartition("/")
    name, dot, tail = leaf.partition(".")
    # "/Game/A/B.B" und "/Game/A/BP_X.BP_X_C" nennen das Paket /Game/A/B; anderes (Unterobjekte) bleibt.
    if dot and tail in (name, name + "_C", "Default__" + name + "_C"):
        raw = folder + "/" + name
    if raw.count("/") < 2:
        raise OpsError("unreal.invalid_asset", f"{value} nennt nur einen Ordner; es fehlt der Assetname.")
    return "path", raw


def _asset_registry():
    try:
        return unreal.AssetRegistryHelpers.get_asset_registry()
    except BaseException:
        return None


_NAME_INDEX = {"builtAt": 0.0, "names": None}
NAME_INDEX_SECONDS = 20.0


def forget_asset_names():
    """Nach Import, Anlegen oder Löschen: der Namensindex wird beim nächsten Zugriff neu gelesen."""
    _NAME_INDEX["names"] = None


def asset_names():
    """Name (klein) -> [(Paketpfad, Klasse)] aller Assets im Projektinhalt; kurz gepuffert."""
    if _NAME_INDEX["names"] is not None and time.monotonic() - _NAME_INDEX["builtAt"] < NAME_INDEX_SECONDS:
        return _NAME_INDEX["names"]
    names = {}
    registry = _asset_registry()
    if registry is not None:
        try:
            found = registry.get_assets_by_path("/Game", True)
        except BaseException:
            found = []
        for data in found or []:
            try:
                package = str(data.package_name)
                if "/__External" in package:
                    continue
                names.setdefault(str(data.asset_name).lower(), []).append(
                    (package, str(data.asset_class_path.asset_name)))
            except BaseException:
                continue
    _NAME_INDEX["names"] = names
    _NAME_INDEX["builtAt"] = time.monotonic()
    return names


def similar_asset_names(name, limit=6, classes=None):
    """Vorhandene Pakete mit ähnlichem Namen, für eine Fehlermeldung, die weiterhilft."""
    wanted = name.lower()
    names = asset_names()
    if classes:
        names = {key: [item for item in items if item[1] in classes] for key, items in names.items()}
        names = {key: items for key, items in names.items() if items}
    hits = [key for key in names if wanted in key or key in wanted]
    if len(hits) < limit:
        import difflib
        hits += [key for key in difflib.get_close_matches(wanted, list(names), n=limit, cutoff=0.6) if key not in hits]
    hits.sort(key=lambda key: (not key.startswith(wanted), abs(len(key) - len(wanted)), key))
    return [names[key][0][0] for key in hits[:limit]]


# Klassen, die sich als Actor in die Karte setzen lassen; sie entscheiden bei gleichem Namen.
PLACEABLE_ASSET_CLASSES = ("StaticMesh", "Blueprint", "SkeletalMesh", "NiagaraSystem", "ParticleSystem",
                           "SoundWave", "SoundCue", "FoliageType_InstancedStaticMesh", "FoliageType_Actor")
MAP_ASSET_CLASSES = ("World",)


def resolve_asset_path(value, project_only=False, prefer=None, only=None, what="Asset"):
    """Der Paketpfad eines vorhandenen Assets, aus jeder Schreibweise und auch aus dem bloßen Namen.

    project_only gilt für Änderungen: Engine- und Plugin-Inhalte werden gelesen und verwendet, aber nie
    verändert. prefer nennt Klassen, die bei mehreren gleichnamigen Assets gewinnen; only lässt bei der
    Namenssuche nur diese Klassen zu (Karten für level open).
    """
    kind, reference = normalize_asset_reference(value)
    if kind == "path" and asset_exists(reference):
        path = reference
    else:
        name = reference.rpartition("/")[2].split(".", 1)[0]
        matches = asset_names().get(name.lower(), [])
        if only:
            matches = [item for item in matches if item[1] in only]
        if len(matches) > 1 and kind == "path":
            # Derselbe Name in mehreren Ordnern: der genannte Ordner entscheidet, soweit er passt.
            folder = reference.rpartition("/")[0].rpartition("/")[2].lower()
            closer = [item for item in matches if item[0].rpartition("/")[0].lower().endswith("/" + folder)]
            matches = closer if len(closer) == 1 else matches
        if len(matches) > 1 and prefer:
            preferred = [item for item in matches if item[1] in prefer]
            matches = preferred if len(preferred) == 1 else matches
        if len(matches) == 1:
            path = matches[0][0]
        elif matches:
            raise OpsError("unreal.asset_ambiguous",
                           f"{len(matches)} Assets heißen {name}: "
                           + ", ".join(f"{item[0]} ({item[1]})" for item in matches[:8])
                           + ". Den vollständigen Pfad angeben.")
        else:
            near = similar_asset_names(name, classes=only)
            raise OpsError("unreal.asset_missing",
                           f"{what} {value} gibt es im Projekt nicht."
                           + (" Ähnlich: " + ", ".join(near) + "." if near else "")
                           + " unreal.asset operation=search findet Assets nach Namen.")
    if project_only and not path.startswith("/Game/"):
        raise OpsError("unreal.asset_read_only",
                       f"{path} gehört zur Engine oder zu einem Plugin und wird nicht verändert. "
                       "Eine Kopie unter /Game/ anlegen (EditorAssetLibrary.duplicate_asset) und diese ändern.")
    return path


def require_asset_path(arguments, name="assetPath", project_only=False, prefer=None):
    """Assetpfad aus den Argumenten: jede Schreibweise, auch nur der Name, aufgelöst auf ein vorhandenes Asset."""
    path = text(arguments, name)
    if not path and name == "assetPath":
        path = next((text(arguments, alias) for alias in ASSET_PATH_ALIASES if text(arguments, alias)), "")
    if not path:
        raise OpsError("unreal.invalid_asset", f"{name} fehlt (zum Beispiel /Game/Ordner/Name oder nur der Assetname).")
    return resolve_asset_path(path, project_only, prefer)


def new_asset_target(value, default_folder):
    """Ordner und Name für ein neu anzulegendes Asset aus einer Angabe in beliebiger Schreibweise.

    Neues entsteht immer im Projektinhalt: "/Game/A/B", "A/B", "Content/A/B" und "B" (im Standardordner)
    sind gleichwertig; Engine- und Plugin-Ordner werden abgelehnt.
    """
    kind, reference = normalize_asset_reference(value)
    if kind == "name":
        return default_folder, reference
    if not reference.startswith("/Game/"):
        raise OpsError("unreal.invalid_asset_path",
                       f"Neue Assets entstehen im Projektinhalt unter /Game/, nicht unter {reference}.")
    folder, _, name = reference.rpartition("/")
    return folder, name


def load_asset(path):
    try:
        return unreal.load_asset(path)
    except BaseException:
        return None


def content_directory():
    try:
        return os.path.abspath(str(unreal.Paths.project_content_dir()))
    except BaseException:
        return ""


def package_file(asset_path, extension=".umap"):
    """Wandelt einen /Game/-Pfad in den zugehörigen Dateipfad auf der Platte um.

    `/Game/Maps/Main` liegt im Inhaltverzeichnis des Projekts unter
    `Maps/Main<Erweiterung>`. Andere Mount-Punkte werden abgelehnt, weil Missum
    ausschließlich innerhalb des Projektinhalts arbeitet.
    """
    if not asset_path.startswith("/Game/"):
        raise OpsError("unreal.invalid_asset", "Nur /Game/-Pfade lassen sich in Dateipfade umrechnen.")
    root = content_directory()
    if not root:
        raise OpsError("unreal.content_directory_unknown", "Das Inhaltverzeichnis des Projekts ist nicht bestimmbar.")
    relative = asset_path[len("/Game/"):].replace("/", os.sep)
    return os.path.normpath(os.path.join(root, relative + extension))


def file_digest(path):
    try:
        with open(path, "rb") as stream:
            return hashlib.md5(stream.read()).hexdigest()
    except OSError:
        return ""


# ---------------------------------------------------------------------------
# Kernoperationen des Kanals
# ---------------------------------------------------------------------------

@operation("status", "Verbindung, Welt, Schauspieler, Kameras und Fähigkeiten.")
def op_status(arguments, context):
    world = current_world()
    actors = actors_in_world(world)
    reported = []
    cameras = []
    by_class = {}
    named = {}
    for actor in actors:
        try:
            name = actor.get_name()
            path = class_path(actor)
        except BaseException:
            continue
        reported.append({"name": name, "classPath": path})
        short = path.rpartition(".")[2]
        by_class[short] = by_class.get(short, 0) + 1
        try:
            label = actor.get_actor_label()
            if label and not auto_actor_label(label, short) and (label in named or len(named) < 40):
                named[label] = named.get(label, 0) + 1
        except BaseException:
            pass
        try:
            if isinstance(actor, unreal.CameraActor):
                component = attribute(actor, "camera_component")
                cameras.append({
                    "name": name,
                    "label": actor.get_actor_label() if hasattr(actor, "get_actor_label") else name,
                    "path": actor.get_path_name(),
                    "position": vector_dict(actor.get_actor_location()),
                    "rotation": rotation_dict(actor.get_actor_rotation()),
                    "fieldOfView": float(component.field_of_view) if component is not None else 90.0,
                })
        except BaseException:
            continue
    # Kleine Welten vollständig; große als Zählung je Klasse und mit den benannten Actors.
    listed = reported if len(reported) <= STATUS_ACTOR_LIST else []
    return {
        "instanceId": context["instanceId"],
        "processId": context["processId"],
        "projectPath": context["projectPath"],
        "engineVersion": context["engineVersion"],
        "world": world.get_path_name() if world is not None else "",
        # Läuft das Spiel im Editor, sind Änderungen gesperrt; ein quit-Button beendet es.
        "playing": playing_world() is not None,
        "worldActors": listed,
        "actorCount": len(actors),
        "actorsTruncated": len(listed) < len(actors),
        "actorsByClass": dict(sorted(by_class.items(), key=lambda item: (-item[1], item[0]))[:24]),
        "namedActors": [label if count == 1 else f"{label} x{count}" for label, count in named.items()],
        "actorsNote": "" if listed or not actors else (
            "Große Welt: Zählung je Klasse statt Liste. Einzelheiten mit unreal.level operation=read "
            "(nameFilter, classFilter, folder)."),
        "cameras": cameras[:24],
        "capabilities": sorted(OPERATIONS),
        "channel": {
            "type": CHANNEL,
            "protocol": PROTOCOL,
            "runtimeVersion": RUNTIME_VERSION,
            "pump": context.get("pump", ""),
            "transport": "loopback-tcp",
        },
        "capabilityLimits": dict(CAPABILITY_LIMITS),
        "editorFeatures": editor_features(),
        "python": context.get("python", ""),
    }


def editor_features():
    """Was diese Engine über Python zusätzlich freigibt: Knoten und Pins, Epics Toolsets, DSL."""
    features = {}
    try:
        import unreal_graph
        features["blueprintGraph"] = unreal_graph.available()
        features["graphDsl"] = unreal_graph.dsl_available()
        features["graphDslDialect"] = unreal_graph.dsl_dialect()
    except BaseException as error:
        features["blueprintGraph"] = False
        features["graphNote"] = f"{type(error).__name__}: {error}"[:200]
    try:
        import unreal_toolsets
        features["toolsets"] = unreal_toolsets.availability()
    except BaseException as error:
        features["toolsets"] = {"available": False, "reason": f"{type(error).__name__}: {error}"[:200]}
    return features


@operation("channel.probe", "Meldet die über Python tatsächlich erreichbaren Editorzugänge.")
def op_probe(arguments, context):
    found = {}
    for class_name in (
        "LevelEditorSubsystem", "EditorActorSubsystem", "EditorAssetSubsystem",
        "BlueprintEditorLibrary", "AssetToolsHelpers", "AssetImportTask", "BlueprintFactory",
        "MaterialEditingLibrary", "MaterialInstanceConstant", "MaterialFactoryNew",
        "CameraActor", "DirectionalLight", "SkyLight", "ExponentialHeightFog",
        "PostProcessVolume", "StaticMesh", "Texture2D", "DataAsset", "UserDefinedStruct",
        "SceneCaptureComponent2D", "WorldPartitionSubsystem", "BlueprintGraphEditor", "SubobjectDataSubsystem",
        "ToolsetRegistry", "InternationalizationLibrary",
    ):
        found[class_name] = hasattr(unreal, class_name)
    return {
        "classes": found,
        "channel": {"type": CHANNEL, "protocol": PROTOCOL, "runtimeVersion": RUNTIME_VERSION,
                    "pump": context.get("pump", "")},
        "operations": sorted(OPERATIONS),
        "capabilityLimits": dict(CAPABILITY_LIMITS),
        "editorFeatures": editor_features(),
    }


@operation("operation.status", "Stand eines Auftrags, insbesondere einer laufenden Aufnahme.")
def op_operation_status(arguments, context):
    operation_id = text(arguments, "operationId")
    store = context.setdefault("operations", {})
    if operation_id in store:
        record = store[operation_id]
        # Interne Helferfelder (Objektverweise, Zeitpunkte) bleiben aus der Antwort heraus.
        return {key: value for key, value in record.items() if not key.startswith("_")}
    raise OpsError("unreal.operation_missing", "Auftrag wurde in dieser Editor-Sitzung nicht gefunden.")


# ---------------------------------------------------------------------------
# Karten: aufzählen, erzeugen, öffnen, speichern, lesen
# ---------------------------------------------------------------------------

MAP_EXTENSION = ".umap"
DEFAULT_MAP_FOLDER = "/Game/Maps"
DEFAULT_TEMPLATE = "/Engine/Maps/Templates/Template_Default"
EXTERNAL_ACTORS_DIRECTORY = "_ExternalActors_"


def call_any(obj, name, variants, error_code="unreal.signature_unknown"):
    """Probiert mehrere Aufrufformen durch, weil sich Signaturen je Engineversion ändern.

    Ein TypeError gilt als Formproblem und wird mit der nächsten Form versucht. Jede andere
    Ausnahme ist eine echte Antwort der Engine und wird nicht wiederholt.
    """
    failures = []
    for attempt in variants:
        try:
            return getattr(obj, name)(*attempt), attempt
        except TypeError as error:
            failures.append(f"{attempt}: {error}")
        except BaseException as error:
            raise OpsError(error_code, f"{type(error).__name__} bei {name}: {error}")
    raise OpsError(error_code,
                   f"{name} wurde in keiner bekannten Form akzeptiert. previously: " + " | ".join(failures))


def map_folder_for(asset_folder):
    """Begrenzt Kartenerzeugung auf /Game/ und normalisiert den Ordner."""
    folder = (asset_folder or DEFAULT_MAP_FOLDER).strip().rstrip("/")
    # "/Game", "Game" und "Game/Maps" nennen schon den Inhaltsstamm; früher wurde daraus "/Game/Game…"
    # und asset.list des Stamms blieb im E2E-Lauf leer.
    bare = folder.lstrip("/")
    if bare == "Game" or bare.startswith("Game/"):
        folder = "/" + bare
    elif not folder.startswith("/Game/"):
        folder = "/Game/" + bare
    if ".." in folder or "\\" in folder:
        raise OpsError("unreal.invalid_asset_path", "Kartenordner müssen unter /Game/ liegen.")
    return folder.rstrip("/") or "/Game"


def split_asset_path(asset_path):
    """`/Game/Maps/Main` -> Ordner `/Game/Maps`, Name `Main`."""
    trimmed = asset_path.rstrip("/")
    if trimmed.count("/") < 2:
        raise OpsError("unreal.invalid_asset_path", "Eine Kartenangabe braucht Ordner und Name.")
    folder, _, name = trimmed.rpartition("/")
    return folder, name


def list_map_files(limit=MAX_ITEMS_REPORTED):
    """Alle .umap-Dateien im Projektinhalt, mit Dateigröße und Änderungszeit."""
    root = content_directory()
    found = []
    if not root or not os.path.isdir(root):
        return found
    for directory, subdirectories, filenames in os.walk(root):
        subdirectories[:] = [item for item in subdirectories
                             if not item.startswith(".") and item != EXTERNAL_ACTORS_DIRECTORY]
        for filename in filenames:
            if not filename.lower().endswith(MAP_EXTENSION):
                continue
            full = os.path.join(directory, filename)
            try:
                info = os.stat(full)
            except OSError:
                continue
            relative = os.path.relpath(full, root)
            asset = "/Game/" + relative.replace(os.sep, "/")[: -len(MAP_EXTENSION)]
            folder = os.path.dirname(full)
            found.append({
                "assetPath": asset,
                "name": os.path.splitext(filename)[0],
                "file": os.path.normpath(full),
                "bytes": int(info.st_size),
                "modifiedUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(info.st_mtime)),
                "worldPartition": os.path.isdir(os.path.join(os.path.dirname(folder),
                                                             EXTERNAL_ACTORS_DIRECTORY,
                                                             os.path.basename(folder)))
                or os.path.isdir(os.path.join(folder, EXTERNAL_ACTORS_DIRECTORY)),
            })
            if len(found) >= limit:
                return found
    found.sort(key=lambda entry: entry["assetPath"])
    return found


def map_file_exists(asset_path):
    try:
        return os.path.isfile(package_file(asset_path))
    except OpsError:
        return False


def project_uses_world_partition():
    """Erkennt Welt-Partition dateibasiert am Vorkommen von _ExternalActors_-Ordnern."""
    root = content_directory()
    if not root or not os.path.isdir(root):
        return False
    for directory, subdirectories, _ in os.walk(root):
        if EXTERNAL_ACTORS_DIRECTORY in subdirectories:
            return True
        depth = os.path.relpath(directory, root).count(os.sep)
        if depth >= 3:
            subdirectories[:] = []
    return False


@operation("level.list", "Karten im Projekt: Assetpfad, Größe, Änderungszeit, Welt-Partition.")
def op_level_list(arguments, context):
    limit = int(number(arguments, "limit", MAX_ITEMS_REPORTED))
    entries = list_map_files(limit=max(1, min(limit, MAX_ITEMS_REPORTED)))
    current = current_world()
    return {
        "levels": entries,
        "count": len(entries),
        "openLevel": current.get_path_name() if current is not None else "",
        "contentDirectory": content_directory(),
    }


@operation("level.create", "Erzeugt eine neue Karte unter /Game/ mit optionaler Vorlage.")
def op_level_create(arguments, context):
    # Ein vollständiger assetPath ("/Game/Maps/Funktionstest") nennt Ordner und Namen zugleich und geht vor;
    # früher wurde er übergangen und levelName legte im E2E-Lauf 5 eine zweite, falsch benannte Karte an.
    explicit = text(arguments, "assetPath")
    explicit_folder = ""
    if explicit:
        # Jede Schreibweise: /Game/Maps/Test, Maps/Test, Content/Maps/Test.umap; nur "Test" landet in folder.
        explicit_folder, name = new_asset_target(explicit, "")
    else:
        name = text(arguments, "levelName") or text(arguments, "name")
    if not name:
        raise OpsError("unreal.level_name_required", "Ein Kartenname fehlt.")
    if not (name[0].isalpha() or name[0] == "_"):
        raise OpsError("unreal.level_name_invalid", "Der Kartenname muss mit einem Buchstaben beginnen.")
    if any(character not in "._-" and not character.isalnum() for character in name):
        raise OpsError("unreal.level_name_invalid",
                       "Der Kartenname darf nur Buchstaben, Ziffern, Unterstriche, Punkte und Bindestriche enthalten.")
    folder = explicit_folder or map_folder_for(text(arguments, "folder", DEFAULT_MAP_FOLDER))
    asset_path = f"{folder}/{name}"
    handler = level_subsystem()
    if handler is None:
        raise OpsError("unreal.level_subsystem_missing", "Der Editor stellt kein LevelEditorSubsystem zur Verfügung.")
    if map_file_exists(asset_path) and not flag(arguments, "overwrite", False):
        raise OpsError("unreal.level_exists", f"Die Karte {asset_path} existiert bereits.")

    # In UE 5.8 expects new_level the full asset path, then a flag for world partition;
    # new_level_from_template takes asset path and template path. Both save the new map itself.
    partitioned = flag(arguments, "worldPartition", project_uses_world_partition())
    settled = settle_unsaved_changes(arguments)
    template = text(arguments, "template")
    # Vorlagen auch als Wort: empty/blank/none = leere Karte, basic/default = Boden mit Licht und Himmel,
    # openworld/timeofday = Epics Vorlagen. Ein Wort als Pfad schlug früher ohne Hinweis fehl.
    alias = template.strip().lower().replace("-", "").replace("_", "").replace(" ", "")
    if alias in ("empty", "blank", "none", "leer"):
        template = ""
    elif alias in ("basic", "default", "standard", "templatedefault"):
        template = "/Engine/Maps/Templates/Template_Default"
    elif alias in ("openworld", "worldpartition"):
        template = "/Engine/Maps/Templates/OpenWorld"
    elif alias in ("timeofday", "sky", "himmel"):
        template = "/Engine/Maps/Templates/TimeOfDay_Default"
    if template:
        created, used = call_any(handler, "new_level_from_template", [(asset_path, template)])
    else:
        created, used = call_any(handler, "new_level", [(asset_path, partitioned), (asset_path,)])
    if not created:
        raise OpsError("unreal.level_create_failed",
                       f"Die Karte {asset_path} konnte nicht erstellt werden (Form {used}).")

    saved, save_form = True, "nicht gespeichert"
    if flag(arguments, "save", True):
        saved, save_form = _save_current(handler)
    forget_asset_names()
    file_path = package_file(asset_path)
    report = {
        "unsavedChanges": settled,
        "assetPath": asset_path,
        "file": os.path.normpath(file_path),
        "existsOnDisk": os.path.isfile(file_path),
        "bytes": os.path.getsize(file_path) if os.path.isfile(file_path) else 0,
        "saved": bool(saved),
        "saveForm": save_form,
        "createForm": str(used),
        "template": template or "leere Standardkarte",
        "worldPartition": bool(partitioned),
        "world": (current_world().get_path_name() if current_world() is not None else ""),
        "operationId": text(arguments, "operationId"),
    }
    if not template:
        # Ohne Vorlage fehlen Himmel und Sonne; Aufnahmen zeigen dann nur, was eigene Lichter beleuchten.
        report["lightingNote"] = ("Die Karte ist leer und unbeleuchtet. Für sichtbare Aufnahmen unreal.light operation=sky "
                                  "setzen oder template /Engine/Maps/Templates/Template_Default verwenden.")
    return report


def _save_current(handler):
    """Speichert die aktuelle Karte. In UE 5.8 nimmt save_current_level keine Argumente."""
    return call_any(handler, "save_current_level", [()])


@operation("level.open", "Wechselt die Editorwelt auf eine vorhandene Karte.")
def op_level_open(arguments, context):
    wanted = text(arguments, "assetPath") or text(arguments, "levelName") or text(arguments, "name")
    if not wanted:
        raise OpsError("unreal.invalid_asset", "assetPath fehlt (zum Beispiel /Game/Maps/Main oder nur Main). "
                                                "unreal.level operation=list nennt die Karten.")
    # Der Editor erwartet den langen Paketnamen ohne Endung; der Name allein genügt, wenn er eindeutig ist.
    asset_path = resolve_asset_path(wanted, only=MAP_ASSET_CLASSES, what="Die Karte")
    handler = level_subsystem()
    if handler is None:
        raise OpsError("unreal.level_subsystem_missing", "Der Editor stellt kein LevelEditorSubsystem zur Verfügung.")
    settled = settle_unsaved_changes(arguments)
    loaded, used = call_any(handler, "load_level", [(asset_path,)])
    if not loaded:
        raise OpsError("unreal.level_open_failed", f"Die Karte {asset_path} konnte nicht geöffnet werden (Form {used}).")
    world = current_world()
    reported = world.get_path_name() if world is not None else ""
    return {
        "assetPath": asset_path,
        "unsavedChanges": settled,
        "opened": bool(loaded),
        "world": reported,
        "matches": reported.startswith(asset_path),
        "openForm": str(used),
        "actorCount": len(actors_in_world(world)),
        "operationId": text(arguments, "operationId"),
    }


@operation("level.save", "Speichert die aktuelle Karte, optional benannt, und prüft die Datei.")
def op_level_save(arguments, context):
    handler = level_subsystem()
    if handler is None:
        raise OpsError("unreal.level_subsystem_missing", "Der Editor stellt kein LevelEditorSubsystem zur Verfügung.")
    world = current_world()
    if world is None:
        raise OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    before = world.get_path_name()
    asset_path = text(arguments, "assetPath")
    dirty = _world_dirty(world)
    saved, used = _save_current(handler)
    current_package = before.rpartition(".")[0] or before
    requested_package = asset_path.split(".")[0].rstrip("/")
    # Ein assetPath, der die offene Karte selbst nennt, ist kein Umbenennen; nur ein anderer
    # Name bekommt den Hinweis, und berichtet wird immer die tatsächlich gespeicherte Datei.
    renamed = bool(requested_package) and requested_package.lower() != current_package.lower()
    save_as_note = "" if not renamed else (
        f"Diese Engineversion stellt über Python kein Speichern unter einer neuen Kartenkennung "
        f"zur Verfügung; gespeichert wurde unter der bestehenden ({current_package}), nicht unter "
        f"{requested_package}. Für eine neue Karte unreal.level create mit diesem Namen verwenden.")
    if not saved:
        return {
            "saved": False,
            "world": before,
            "assetPath": asset_path,
            "saveForm": str(used),
            "dirtyBefore": dirty,
            "error": {"code": "unreal.level_save_failed",
                      "message": "Der Editor hat das Speichern abgelehnt."},
        }
    target = current_package
    file_path = ""
    try:
        file_path = package_file(target)
    except OpsError:
        file_path = ""
    return {
        "saved": True,
        "world": before,
        "assetPath": target,
        "file": os.path.normpath(file_path) if file_path else "",
        "existsOnDisk": bool(file_path) and os.path.isfile(file_path),
        "bytes": os.path.getsize(file_path) if file_path and os.path.isfile(file_path) else 0,
        "saveForm": str(used),
        "dirtyBefore": dirty,
        "saveAsNote": save_as_note,
        "requestedAssetPath": requested_package if renamed else "",
        "allDirtyLevelsSaved": _save_all_dirty(handler),
        "operationId": text(arguments, "operationId"),
    }


def dirty_package_names():
    """Namen aller ungespeicherten Karten- und Inhaltspakete (Package kennt kein is_dirty in Python)."""
    names = set()
    for getter in ("get_dirty_map_packages", "get_dirty_content_packages"):
        try:
            names.update(package.get_name() for package in getattr(unreal.EditorLoadingAndSavingUtils, getter)())
        except Exception:
            pass
    return names


def settle_unsaved_changes(arguments):
    """Speichert ungespeicherte Änderungen ohne Dialog, bevor die Editorwelt wechselt.

    Sonst öffnet Unreal den modalen Dialog "Inhalt speichern" und blockiert den Python-Kanal,
    bis jemand klickt. Benannte Karten und Inhalte werden gespeichert; eine unbenannte Karte
    unter /Temp wird unter /Game/Maps/Missum_Unbenannt_<Zeit> gesichert. Nichts geht verloren.
    """
    report = {"saved": False, "savedAs": "", "dirtyBefore": sorted(dirty_package_names())[:50]}
    if not report["dirtyBefore"]:
        return report
    try:
        report["saved"] = bool(unreal.EditorLoadingAndSavingUtils.save_dirty_packages(True, True))
    except Exception as error:
        report["saveError"] = str(error)
    world = current_world()
    if world is not None:
        package_name = world.get_outermost().get_name()
        if package_name.startswith("/Temp/") and package_name in dirty_package_names():
            target = DEFAULT_MAP_FOLDER.rstrip("/") + "/Missum_Unbenannt_" + time.strftime("%Y%m%d_%H%M%S")
            try:
                if unreal.EditorLoadingAndSavingUtils.save_map(world, target):
                    report["savedAs"] = target
            except Exception as error:
                report["saveAsError"] = str(error)
    report["dirtyAfter"] = sorted(dirty_package_names())[:50]
    return report


def _save_all_dirty(handler):
    try:
        value, _ = call_any(handler, "save_all_dirty_levels", [()])
        return bool(value)
    except OpsError:
        return None


def _world_dirty(world):
    """Schmutzstatus so genau wie möglich; die Engine gibt ihn nicht überall frei."""
    try:
        package = world.get_outermost()
        if package is not None and hasattr(package, "is_dirty"):
            return bool(package.is_dirty())
    except BaseException:
        pass
    return "nicht bestimmbar"


# ---------------------------------------------------------------------------
# Assetkatalog, Assetdiagnose und Import, auch aus Blender
# ---------------------------------------------------------------------------

IMPORT_EXTENSIONS = (".fbx", ".obj", ".gltf", ".glb", ".usda", ".abc")


def set_if_present(obj, name, value):
    """Setzt eine Eigenschaft nur, wenn diese Engineversion sie kennt; meldet das Ergebnis."""
    try:
        obj.set_editor_property(name, value)
        return True
    except BaseException:
        try:
            setattr(obj, name, value)
            return True
        except BaseException:
            return False


def set_actor_visible(actor, visible):
    """Sichtbarkeit eines Actors; set_is_hidden_ed gibt es in UE 5.8 nicht (E2E-Lauf: light.set visible).

    Zuerst die Wurzelkomponente samt Kindern (gespeichert, wirkt auf Bild und Licht), sonst das
    vorübergehende Ausblenden im Editor. Liefert den genutzten Weg oder None.
    """
    root = None
    try:
        root = actor.get_editor_property("root_component")
    except BaseException:
        root = attribute(actor, "root_component")
    if root is not None:
        try:
            root.set_visibility(bool(visible), True)
            return "root_component.set_visibility"
        except BaseException:
            pass
    for name in ("set_is_temporarily_hidden_in_editor", "set_is_hidden_ed"):
        method = getattr(actor, name, None)
        if method is None:
            continue
        try:
            method(not visible)
            return name
        except BaseException:
            continue
    return None


def top_level_path(value):
    """TopLevelAssetPath als "/Script/Engine.World" statt "<Struct 'TopLevelAssetPath' (0x…)…>"."""
    package = getattr(value, "package_name", None)
    asset = getattr(value, "asset_name", None)
    if package is not None and asset is not None:
        return f"{package}.{asset}" if str(asset) else str(package)
    return str(value)


def asset_disk_file(path):
    """Datei eines Assets (.uasset oder .umap), auch für "/Game/Maps/Main.Main"; None, wenn sie fehlt."""
    package = path.split(".", 1)[0]
    for extension in (".uasset", ".umap"):
        try:
            candidate = package_file(package, extension)
        except OpsError:
            return None
        if os.path.isfile(candidate):
            return candidate
    return None


def asset_data_fields(path):
    try:
        data = unreal.EditorAssetLibrary.find_asset_data(path)
        if data is None or not data.is_valid():
            return {}
        return {
            "assetClassPath": top_level_path(data.asset_class_path),
            "assetName": str(data.asset_name),
            "packagePath": str(data.package_path),
        }
    except BaseException:
        return {}


def write_ini_values(path, section, values):
    """Setzt Schlüssel eines ini-Abschnitts und schreibt atomar ohne Bytezeichenmarkierung zurück."""
    lines = []
    if os.path.isfile(path):
        with open(path, "r", encoding="utf-8-sig", errors="replace") as stream:
            lines = stream.read().splitlines()
    start = -1
    for index, line in enumerate(lines):
        if line.strip().lower() == f"[{section.lower()}]":
            start = index
            break
    if start < 0:
        lines.append(f"[{section}]")
        start = len(lines) - 1
    end = start + 1
    while end < len(lines) and not lines[end].lstrip().startswith("["):
        end += 1
    for key, value in values.items():
        replacement = f"{key}={value}"
        replaced = False
        for index in range(start + 1, end):
            if lines[index].lstrip().lower().startswith(f"{key.lower()}="):
                lines[index] = replacement
                replaced = True
                break
        if not replaced:
            lines.insert(start + 1, replacement)
            end += 1
    temporary = path + ".missum.tmp"
    with open(temporary, "w", encoding="utf-8", newline="\r\n") as stream:
        stream.write("\n".join(lines) + "\n")
    os.replace(temporary, path)
    try:
        with open(path, "r", encoding="utf-8-sig", errors="replace") as stream:
            content = stream.read()
    except OSError:
        return False
    return all(f"{key}={value}" in content for key, value in values.items())


def save_asset(asset_path, asset_object=None):
    """Speichert ein Asset.

    Nach einer Kompilierung kann die Engine die Pfadabfrage auf ein nicht mehr
    registriertes Objekt führen; `EditorAssetLibrary.save_asset` stürzt dann im Kern ab
    (Assertion Object->IsValidLowLevel()). Deshalb wird zuerst das bereits bekannte Objekt
    gespeichert, und nur wenn gar keine Referenz vorliegt, weicht die Funktion auf den Pfad aus.
    """
    if asset_object is not None:
        try:
            return bool(unreal.EditorAssetLibrary.save_loaded_asset(asset_object))
        except BaseException:
            pass
    try:
        return bool(unreal.EditorAssetLibrary.save_asset(asset_path))
    except BaseException:
        return False


def asset_exists(asset_path):
    try:
        return bool(unreal.EditorAssetLibrary.does_asset_exist(asset_path))
    except BaseException:
        return map_file_exists(asset_path)


def require_new_asset_path(arguments, default_folder):
    """Gewährt Ordner, Name und Zielkennung für ein neu zu erzeugendes Asset."""
    folder = map_folder_for(text(arguments, "folder", default_folder))
    name = text(arguments, "assetName")
    if not name:
        given = text(arguments, "assetPath")
        if given:
            folder, name = new_asset_target(given, folder)
    if not name:
        raise OpsError("unreal.asset_name_required", "Ein Assetname fehlt (assetName oder assetPath).")
    if not (name[0].isalpha() or name[0] == "_"):
        raise OpsError("unreal.asset_name_invalid", "Der Assetname muss mit einem Buchstaben beginnen.")
    forget_asset_names()
    return folder, name, f"{folder}/{name}"


def slot_value(entry, name):
    try:
        return entry.get_editor_property(name)
    except BaseException:
        try:
            return getattr(entry, name)
        except BaseException:
            return None


def soft_path_text(value):
    """Liest aus einer Weichreferenz die Assetkennung, nicht die Structurdarstellung."""
    if value is None:
        return ""
    try:
        path_name = value.get_path_name()
        if path_name:
            return str(path_name)
    except BaseException:
        pass
    for name in ("asset_path", "assetPath"):
        try:
            path = getattr(value, name)
            if path:
                return str(path)
        except BaseException:
            pass
    try:
        text = str(value)
    except BaseException:
        return ""
    if text in ("None", "") or "{" in text:
        return ""
    return text


def static_mesh_report(mesh):
    """Materialfelder eines Netzes: zuerst die gespeicherten Weichreferenzen, dann die Abfrage."""
    slots = []
    try:
        section_count = int(mesh.get_num_sections(0))
    except BaseException:
        section_count = 0
    slots_struct = []
    for property_name in ("material_slots", "static_materials"):
        try:
            listed = list(mesh.get_editor_property(property_name))
        except BaseException:
            continue
        if listed:
            slots_struct = listed
            break
    for index in range(max(section_count, len(slots_struct))):
        entry = {"slot": index}
        if index < len(slots_struct):
            slot_entry = slots_struct[index]
            name = slot_value(slot_entry, "material_slot_name")
            if name:
                entry["name"] = name
            material = soft_path_text(slot_value(slot_entry, "material_interface"))
            if material:
                entry["material"] = material
        if not entry.get("material"):
            for attempt in ((0, index), (index,)):
                try:
                    material = mesh.get_material(*attempt)
                    if material is not None:
                        entry["material"] = material.get_path_name()
                        break
                except BaseException:
                    continue
        slots.append(entry)
    numbers = {}
    for name, call in (
        ("lodCount", lambda: mesh.get_num_lods()),
        ("triangleCount", lambda: mesh.get_num_triangles(0)),
        ("sectionCount", lambda: mesh.get_num_sections(0)),
        ("naniteTriangles", lambda: mesh.get_num_nanite_triangles()),
        ("naniteVertices", lambda: mesh.get_num_nanite_vertices()),
    ):
        value = safe_number(call)
        if value is not None:
            numbers[name] = value
    bounds = None
    try:
        bounds = mesh.get_bounds()
    except BaseException:
        pass
    return {
        "materialSlots": slots,
        "numbers": numbers,
        "bounds": {
            "origin": vector_dict(attribute(bounds, "origin")),
            "boxExtent": vector_dict(attribute(bounds, "box_extent")),
        } if bounds is not None else {},
    }


def safe_number(function):
    try:
        return int(function())
    except BaseException:
        return None


def component_report(component):
    report = {"name": component.get_name(), "classPath": class_path(component)}
    try:
        materials = component.get_materials()
        report["materials"] = [
            {"slot": index, "material": item.get_path_name() if item is not None else None}
            for index, item in enumerate(materials)
        ]
    except BaseException:
        pass
    try:
        report["slotNames"] = [str(item) for item in component.get_material_slot_names()]
    except BaseException:
        pass
    try:
        report["numMaterials"] = int(component.get_num_materials())
    except BaseException:
        pass
    return report


@operation("asset.import", "Importiert ein Netz aus dem Missum-Arbeitsverzeichnis nach /Game/.")
def op_asset_import(arguments, context):
    source = text(arguments, "filePath")
    if not source:
        raise OpsError("unreal.import_file_required", "Eine Importdatei fehlt.")
    source = os.path.normpath(source)
    if not os.path.isfile(source):
        raise OpsError("unreal.import_file_missing", f"Die Importdatei existiert nicht: {source}")
    extension = os.path.splitext(source)[1].lower()
    if extension not in IMPORT_EXTENSIONS:
        raise OpsError("unreal.import_extension_unsupported",
                       "Unterstützte Formate: " + ", ".join(IMPORT_EXTENSIONS) + ".")
    workspace = context.get("workspace") or ""
    if workspace:
        try:
            inside = os.path.commonpath([os.path.realpath(source), os.path.realpath(workspace)]) == os.path.realpath(workspace)
        except ValueError:
            inside = False
        if not inside:
            raise OpsError("unreal.import_outside_workspace",
                           "Importdateien müssen innerhalb des Missum-Arbeitsverzeichnisses liegen.")
    folder = map_folder_for(text(arguments, "folder", "/Game/SourceAssets/Blender"))
    name = text(arguments, "assetName") or os.path.splitext(os.path.basename(source))[0]
    if not name or not (name[0].isalpha() or name[0] == "_"):
        raise OpsError("unreal.asset_name_invalid", "Der Assetname muss mit einem Buchstaben beginnen.")
    target = f"{folder}/{name}"

    task = unreal.AssetImportTask()
    set_if_present(task, "filename", source.replace("\\", "/"))
    set_if_present(task, "destination_path", folder)
    set_if_present(task, "destination_name", name)
    set_if_present(task, "automated", True)
    set_if_present(task, "replace_existing", flag(arguments, "replace", False))
    set_if_present(task, "save", flag(arguments, "save", True))
    set_if_present(task, "show_dialog", False)

    options_name = ""
    if extension == ".fbx" and hasattr(unreal, "FbxImportUI"):
        options = unreal.FbxImportUI()
        wanted = {
            "import_mesh": flag(arguments, "importMesh", True),
            "import_materials": flag(arguments, "importMaterials", True),
            "import_textures": flag(arguments, "importTextures", True),
            "import_skeletal_mesh": flag(arguments, "importSkeletal", False),
            "merge_vertices": flag(arguments, "mergeVertices", False),
            "build_nanite": flag(arguments, "nanite", True),
            "auto_compute_tangents": True,
            "vertex_color_import_option": flag(arguments, "vertexColors", True),
        }
        applied = [key for key, value in wanted.items() if set_if_present(options, key, value)]
        set_if_present(task, "options", options)
        options_name = "FbxImportUI(" + ", ".join(applied) + ")"

    tools = unreal.AssetToolsHelpers.get_asset_tools()
    tools.import_asset_tasks([task])
    forget_asset_names()

    imported = []
    try:
        imported = [str(item) for item in task.get_editor_property("imported_object_paths")]
    except BaseException:
        pass
    try:
        result = task.get_editor_property("result")
        log_lines = [str(line) for line in (result.get_editor_property("log") or [])][-12:]
        errors = [str(line) for line in (result.get_editor_property("errors") or [])][-12:]
    except BaseException:
        log_lines, errors = [], []

    created = []
    for path in imported:
        asset = load_asset(path)
        entry = {"assetPath": path, "classPath": class_path(asset) if asset is not None else ""}
        # Importpfade tragen den Objektnamen ("/Game/Import/Kiste.Kiste"); die Datei heißt Kiste.uasset.
        file_path = asset_disk_file(path)
        entry["bytes"] = os.path.getsize(file_path) if file_path else 0
        entry["existsOnDisk"] = bool(file_path)
        created.append(entry)
    if not imported:
        raise OpsError("unreal.import_failed",
                       "Der Import hat kein Asset erzeugt. " + " | ".join(errors or log_lines or ["keine Meldung"]))
    return {
        "source": source,
        "extension": extension,
        "targetFolder": folder,
        "assetName": name,
        "importOptions": options_name or "Automatik ohne Formatdialog",
        "importedAssets": created,
        "importedCount": len(created),
        "errors": errors,
        "log": log_lines,
        "operationId": text(arguments, "operationId"),
    }


# ---------------------------------------------------------------------------
# Zusammenfassungen für Material und Blueprint; von Diagnose und Werkzeugen geteilt
# ---------------------------------------------------------------------------

def _names(function, *call_arguments):
    try:
        return [str(item) for item in function(*call_arguments) or []]
    except BaseException:
        return []


MATERIAL_INPUTS = (("baseColor", "MP_BASE_COLOR"), ("metallic", "MP_METALLIC"), ("specular", "MP_SPECULAR"),
                   ("roughness", "MP_ROUGHNESS"), ("emissive", "MP_EMISSIVE_COLOR"), ("opacity", "MP_OPACITY"),
                   ("normal", "MP_NORMAL"))


def material_connections(material):
    """Welcher Ausdruck an den Haupteingängen eines Materials hängt (Parametername, Knotenname oder None)."""
    if not isinstance(material, getattr(unreal, "Material", ())):
        return {}
    library = unreal.MaterialEditingLibrary
    connections = {}
    for key, property_name in MATERIAL_INPUTS:
        prop = getattr(unreal.MaterialProperty, property_name, None)
        if prop is None:
            continue
        try:
            node = library.get_material_property_input_node(material, prop)
        except BaseException:
            continue
        connections[key] = (str(attribute(node, "parameter_name") or "") or node.get_name()) if node else None
    return connections


def material_summary(material):
    """Parameter, Ausdrucksknoten und Flags eines Materials, so weit die Engine sie freigibt."""
    summary = {}
    for name in ("blend_mode", "shading_model", "two_sided", "domain", "editor_only",
                 "used_in_editor", "nansite_enabled", "used_with_translucency"):
        value = attribute(material, name)
        if value is not None and not callable(value):
            # Wahrheitswerte bleiben Wahrheitswerte, Enums als Name (BLEND_OPAQUE statt "<BlendMode…: 0>").
            summary[name] = value if isinstance(value, bool) else enum_name(value)
    library = unreal.MaterialEditingLibrary
    summary["scalarParameters"] = _names(library.get_scalar_parameter_names, material)
    summary["vectorParameters"] = _names(library.get_vector_parameter_names, material)
    summary["textureParameters"] = _names(library.get_texture_parameter_names, material)
    summary["staticSwitchParameters"] = _names(library.get_static_switch_parameter_names, material)
    values = {}
    for parameter in summary["scalarParameters"]:
        try:
            values[parameter] = float(library.get_material_default_scalar_parameter_value(material, parameter))
        except BaseException:
            pass
    for parameter in summary["vectorParameters"]:
        try:
            color = library.get_material_default_vector_parameter_value(material, parameter)
            # LinearColor hat r, g, b, a; vector_dict (x, y, z) scheiterte still, BaseColor fehlte.
            values[parameter] = {key: round(float(getattr(color, key)), 4) for key in "rgba"}
        except BaseException:
            pass
    if values:
        summary["defaultValues"] = values
    connections = material_connections(material)
    if connections:
        summary["connections"] = connections
        unwired = [key for key, node in connections.items() if node is None]
        wired_parameters = {node for node in connections.values() if node}
        loose = [name for name in summary["scalarParameters"] + summary["vectorParameters"]
                 if name not in wired_parameters]
        if loose and len(unwired) == len(connections):
            summary["wiringNote"] = ("Keine Materialeigenschaft ist verdrahtet; die Parameter "
                                     + ", ".join(loose) + " wirken nicht. material edit mit den Werten "
                                     "(z. B. baseColor) verdrahtet sie neu.")
    count = safe_number(lambda: library.get_num_material_expressions(material))
    if count is not None:
        summary["expressionCount"] = count
    expressions = []
    try:
        for expression in library.get_material_expressions(material) or []:
            expressions.append({
                "classPath": class_path(expression),
                "name": str(attribute(expression, "desc") or expression.get_name()),
            })
            if len(expressions) >= MAX_ITEMS_REPORTED:
                break
    except BaseException:
        pass
    if expressions:
        summary["expressions"] = expressions[:MAX_ITEMS_REPORTED]
    return summary


def blueprint_summary(blueprint):
    """Variablen, Graphen und Bauteile eines Blueprints; Elternklasse über die Bibliothek."""
    report = {}
    library = unreal.BlueprintEditorLibrary
    # Die Engine listet auch die geerbten Eigenschaften der Elternklasse. Die Antwort würde
    # sonst von hunderten Einträgen gefüllt; gehalten werden nur die eigenen Variablen.
    everything = _names(library.list_member_variable_names, blueprint)
    own = _names(library.list_member_variable_names, blueprint, False)
    if not own:
        own = [item for item in everything if not item.startswith("/Script/")]
    report["variableNames"] = own[:MAX_ITEMS_REPORTED]
    report["inheritedVariableCount"] = max(0, len(everything) - len(own))
    report["graphNames"] = _names(library.list_graph_names, blueprint)
    parent = None
    try:
        parent = library.get_blueprint_parent_class(blueprint)
    except BaseException:
        pass
    report["parentClassPath"] = parent.get_path_name() if parent is not None else ""
    status = attribute(blueprint, "status")
    if status is not None and not callable(status):
        report["compileStatus"] = enum_name(status)
    components, note = _blueprint_components(blueprint)
    if note:
        report["componentNote"] = note
    report["components"] = components[:MAX_ITEMS_REPORTED]
    return report


def _blueprint_components(blueprint):
    """Components incl. inherited ones (Character: capsule, mesh, movement).

    UE 5 exposes them through SubobjectDataSubsystem; simple_construction_script is protected
    in Python and only answered "Exception" in a live run.
    """
    errors = []
    subsystem_class = getattr(unreal, "SubobjectDataSubsystem", None)
    library = getattr(unreal, "SubobjectDataBlueprintFunctionLibrary", None)
    if subsystem_class is not None and library is not None:
        try:
            subsystem = unreal.get_engine_subsystem(subsystem_class)
            handles = subsystem.k2_gather_subobject_data_for_blueprint(blueprint) or []
            components = []
            seen = set()
            for handle in handles:
                data = library.get_data(handle)
                target = library.get_object(data)
                if target is None or not isinstance(target, unreal.ActorComponent):
                    continue
                entry = {"name": str(library.get_variable_name(data)), "classPath": class_path(target)}
                # The subsystem lists a component once per template and instance; report it once.
                key = (entry["name"], entry["classPath"])
                if key in seen:
                    continue
                seen.add(key)
                try:
                    entry["inherited"] = bool(library.is_inherited_component(data))
                except BaseException:
                    pass
                components.append(entry)
            return components, None
        except BaseException as error:
            errors.append(f"SubobjectDataSubsystem: {type(error).__name__}: {error}")
    try:
        script = blueprint.get_editor_property("simple_construction_script")
        components = []
        if script is not None:
            for node in script.get_all_nodes():
                components.append({
                    "name": str(node.get_editor_property("variable_name")),
                    "classPath": class_path(node.get_editor_property("component_class")),
                })
        return components, None
    except BaseException as error:
        errors.append(f"simple_construction_script: {type(error).__name__}: {error}")
    return [], "Bauteile nicht lesbar: " + " | ".join(errors)[:400]


# ---------------------------------------------------------------------------
# Schauspieler setzen und lesen; die Grundlage jeder Platzierungskontrolle
# ---------------------------------------------------------------------------

BASIC_SHAPES = {
    "cube": "/Engine/BasicShapes/Cube.Cube",
    "sphere": "/Engine/BasicShapes/Sphere.Sphere",
    "plane": "/Engine/BasicShapes/Plane.Plane",
    "cylinder": "/Engine/BasicShapes/Cylinder.Cylinder",
    "cone": "/Engine/BasicShapes/Cone.Cone",
}


_AXIS_NUMBER = re.compile(r"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")


def _triple(value, names, default, alternate=()):
    """Drei Zahlen aus einem Objekt ({x, y, z}, Schlüssel groß oder klein), einer Liste oder einem Text
    ("1, 2, 3", "(X=1,Y=2,Z=3)"). Fehlende Achsen bekommen default; None, wenn nichts Lesbares da ist."""
    if isinstance(value, dict):
        lowered = {str(key).lower(): item for key, item in value.items()}
        found = False
        result = []
        for index, name in enumerate(names):
            item = number(lowered, name)
            if item is None and alternate:
                item = number(lowered, alternate[index])
            found = found or item is not None
            result.append(float(default if item is None else item))
        return tuple(result) if found or not value else None
    if isinstance(value, (list, tuple)):
        numbers = [float(item) for item in value if isinstance(item, (int, float)) and not isinstance(item, bool)]
        if len(numbers) == len(value) and 1 <= len(numbers) <= 3:
            return tuple(numbers + [float(default)] * (3 - len(numbers)))
        return None
    if isinstance(value, str):
        labelled = {match.group(1).lower(): float(match.group(2)) for match in
                    re.finditer(r"([A-Za-z]+)\s*[=:]\s*(" + _AXIS_NUMBER.pattern + ")", value)}
        if labelled:
            return _triple(labelled, names, default, alternate)
        numbers = [float(item) for item in _AXIS_NUMBER.findall(value)]
        if 1 <= len(numbers) <= 3:
            return tuple(numbers + [float(default)] * (3 - len(numbers)))
    return None


def vector_from(dictionary, key, default=0.0):
    """Ort oder Größe als (x, y, z); das Feld darf ein Objekt, eine Liste [x, y, z] oder Text sein."""
    value = dictionary.get(key) if isinstance(dictionary, dict) else None
    found = _triple(value, ("x", "y", "z"), default)
    return found if found is not None else (float(default), float(default), float(default))


def angles_from(dictionary, key, default=0.0):
    """Drehung als (pitch, yaw, roll) in Grad. Eine einzelne Zahl ist die Drehung um die Hochachse (yaw),
    eine Liste nennt [pitch, yaw, roll]; x/y/z bedeuten wie im Details-Panel roll/pitch/yaw."""
    value = dictionary.get(key) if isinstance(dictionary, dict) else None
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return (float(default), float(value), float(default))
    if isinstance(value, str):
        try:
            return (float(default), float(value), float(default))
        except ValueError:
            pass
    found = _triple(value, ("pitch", "yaw", "roll"), default, alternate=("y", "z", "x"))
    return found if found is not None else (float(default), float(default), float(default))


def scale_from(dictionary, key="scale", default=1.0):
    """Maßstab als (x, y, z); eine einzelne Zahl gilt für alle Achsen."""
    value = dictionary.get(key) if isinstance(dictionary, dict) else None
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return (float(value), float(value), float(value))
    if isinstance(value, str):
        try:
            return (float(value), float(value), float(value))
        except ValueError:
            pass
    if isinstance(value, (list, tuple)) and len(value) == 1:
        return scale_from({key: value[0]}, key, default)
    found = _triple(value, ("x", "y", "z"), default)
    return found if found is not None else (float(default), float(default), float(default))


def make_vector(values):
    if isinstance(values, dict):
        values = (values.get("x", 0.0), values.get("y", 0.0), values.get("z", 0.0))
    return unreal.Vector(float(values[0]), float(values[1]), float(values[2]))


def make_rotator(values):
    """Baut eine Drehung aus (pitch, yaw, roll) oder einem Wörterbuch mit diesen Schlüsseln.

    Achtung: Epics Python-Konstruktor heißt Rotator(roll, pitch, yaw). Positionsargumente in
    der Reihenfolge pitch, yaw, roll legen den Nickwinkel als Rollen ab; deshalb nur Schlüsselwörter.
    """
    if isinstance(values, dict):
        values = (values.get("pitch", 0.0), values.get("yaw", 0.0), values.get("roll", 0.0))
    return unreal.Rotator(pitch=float(values[0]), yaw=float(values[1]), roll=float(values[2]))


def in_play_session():
    """True, solange eine Spielvorschau (PIE) läuft; dann gibt es keine bearbeitbare Editorwelt."""
    handler = level_subsystem()
    try:
        return bool(handler.is_in_play_in_editor()) if handler is not None else False
    except BaseException:
        return False


_AUTO_LABEL = re.compile(r"^(.*?)_?\d*$")


def auto_actor_label(label, class_name):
    """True für eine Beschriftung, die der Editor selbst vergab (StaticMeshActor_12, SM_Fels2, PointLight)."""
    if not label:
        return True
    stem = _AUTO_LABEL.match(label).group(1).lower()
    return stem in (class_name.lower(), class_name.lower().removesuffix("_c"), class_name.lower().removesuffix("actor"))


def actor_names(actor):
    """(Name, Beschriftung, Pfad) eines Actors oder None, wenn er gerade zerstört wird."""
    try:
        return (actor.get_name(), actor.get_actor_label() if hasattr(actor, "get_actor_label") else "",
                actor.get_path_name())
    except BaseException:
        return None


def match_actors(candidates, wanted):
    """Die Actors, die eine Angabe meint: zuerst genau, dann ohne Groß/Klein, dann Anfang, dann Teilwort.

    candidates sind (Actor, (Name, Beschriftung, Pfad)); die erste Stufe mit Treffern entscheidet.
    """
    lowered = wanted.lower()
    stages = (
        lambda names: wanted in names,
        lambda names: lowered in (names[0].lower(), names[1].lower(), names[2].lower()),
        lambda names: names[1].lower().startswith(lowered) or names[0].lower().startswith(lowered),
        lambda names: lowered in names[1].lower() or lowered in names[0].lower(),
    )
    for stage in stages:
        found = [actor for actor, names in candidates if stage(names)]
        if found:
            return found
    return []


def describe_actors(actors, limit=8):
    parts = []
    for actor in actors[:limit]:
        names = actor_names(actor)
        if names is None:
            continue
        parts.append(names[1] + " (" + names[0] + ")" if names[1] and names[1] != names[0] else names[0])
    return ", ".join(parts) + (f" und {len(actors) - limit} weitere" if len(actors) > limit else "")


def find_actor(world, wanted):
    """Sucht einen Schauspieler nach Name, Beschriftung oder Pfad; Groß/Klein und ein eindeutiger
    Namensanfang oder Namensteil genügen. Mehrdeutiges und Fehlendes nennt die Kandidaten."""
    wanted = (wanted or "").strip()
    if not wanted:
        raise OpsError("unreal.actor_name_required", "Ein Schauspielername fehlt (actorName).")
    candidates = [(actor, names) for actor in actors_in_world(world)
                  for names in (actor_names(actor),) if names is not None]
    matches = match_actors(candidates, wanted)
    if len(matches) == 1:
        return matches[0]
    if matches:
        raise OpsError("unreal.actor_ambiguous",
                       f"{len(matches)} Schauspieler entsprechen {wanted}: {describe_actors(matches)}. "
                       "Den Namen in Klammern (eindeutig) verwenden.")
    labelled = [actor for actor, names in candidates
                if names[1] and not auto_actor_label(names[1], actor.get_class().get_name())]
    raise OpsError("unreal.actor_missing",
                   f"Kein Schauspieler namens {wanted} in der offenen Welt."
                   + (f" Benannt sind: {describe_actors(labelled, 12)}." if labelled else "")
                   + " unreal.level operation=read mit nameFilter listet weitere.")


def actor_report(actor):
    # get_actor_bounds liefert in UE 5.8 zwei Vektoren: Mittelpunkt und halbe Ausdehnung.
    try:
        origin, extent = actor.get_actor_bounds(False)
    except BaseException:
        origin, extent = None, None
    report = {
        "name": actor.get_name(),
        "path": actor.get_path_name(),
        "classPath": class_path(actor),
        "location": vector_dict(actor.get_actor_location()),
        "rotation": rotation_dict(actor.get_actor_rotation()),
        "scale": scale_dict(actor.get_actor_scale3d()),
    }
    try:
        report["label"] = actor.get_actor_label()
    except BaseException:
        pass
    if extent is not None:
        report["boundsOrigin"] = vector_dict(origin) if origin is not None else {}
        report["boundsExtent"] = vector_dict(extent)
        if origin is not None:
            report["boundsMin"] = {"x": origin.x - extent.x, "y": origin.y - extent.y, "z": origin.z - extent.z}
            report["boundsMax"] = {"x": origin.x + extent.x, "y": origin.y + extent.y, "z": origin.z + extent.z}
    try:
        report["hiddenInEditor"] = bool(actor.is_hidden_ed())
    except BaseException:
        pass
    return report


def placeable_class(path):
    """Klasse aus /Script/...-Pfad oder aus einem Blueprint (/Game/X/BP_Y, /Game/X/BP_Y.BP_Y_C).

    find_object kennt eine Blueprint-Klasse nur, solange sie geladen ist; sonst über das Asset laden.
    """
    found = None
    path = str(path or "").strip()
    if path and "/" not in path:
        # Kurzname einer Engineklasse ("PointLight", "StaticMeshActor", "TriggerBox"), auch mit C++-Präfix A.
        short = path[1:] if path[:1] == "A" and not hasattr(unreal, path) and hasattr(unreal, path[1:]) else path
        candidate = getattr(unreal, short, None)
        try:
            if isinstance(candidate, type) and issubclass(candidate, unreal.Actor):
                return candidate
        except BaseException:
            pass
    if hasattr(unreal, "find_object"):
        try:
            found = unreal.find_object(None, path)
        except BaseException:
            found = None
    if found is not None or path.startswith("/Script/"):
        return found
    package = path.split(".", 1)[0]
    if not package.startswith("/") or ".." in package or "\\" in package:
        return None
    asset = load_asset(package)
    if asset is None:
        return None
    for getter in (lambda: unreal.BlueprintEditorLibrary.generated_class(asset),
                   lambda: asset.generated_class()):
        try:
            generated = getter()
            if generated is not None:
                return generated
        except BaseException:
            pass
    return None


def mark_world_dirty(world):
    try:
        world.get_outermost().mark_package_dirty()
    except BaseException:
        pass


@operation("actor.read", "Liest einen gesetzten Schauspieler mit Ort, Drehung, Maßstab und Ausdehnung.")
def op_actor_read(arguments, context):
    world = current_world()
    if world is None:
        raise OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    wanted = text(arguments, "actorName") or text(arguments, "name") or text(arguments, "assetPath")
    actor = find_actor(world, wanted)
    report = actor_report(actor)
    report["world"] = world.get_path_name()
    components = []
    try:
        # get_components(True) gibt es in Python nicht; die Liste blieb deshalb bei jedem Actor leer.
        for component in actor.get_components_by_class(unreal.ActorComponent):
            components.append({"name": component.get_name(), "classPath": class_path(component)})
    except BaseException:
        pass
    report["components"] = components[:MAX_ITEMS_REPORTED]
    variables = blueprint_instance_variables(actor)
    if variables:
        report["variables"] = variables
    return report


def blueprint_instance_variables(actor):
    """Eigene Blueprint-Variablen eines gesetzten Actors mit ihrem Wert in dieser Instanz.

    Objektverweise erscheinen mit dem Outliner-Namen, damit die Verbindung zur Welt prüfbar ist.
    """
    generated = actor.get_class()
    path = generated.get_path_name()
    if not path.startswith("/Game/"):
        return {}
    blueprint = unreal.EditorAssetLibrary.load_asset(path.split(".")[0])
    if blueprint is None:
        return {}
    values = {}
    for name in _names(unreal.BlueprintEditorLibrary.list_member_variable_names, blueprint, False)[:MAX_ITEMS_REPORTED]:
        if name.startswith("/Script/"):
            continue
        try:
            value = actor.get_editor_property(name)
        except BaseException:
            continue
        if value is None:
            values[name] = None
        elif isinstance(value, unreal.Actor):
            values[name] = value.get_actor_label()
        elif isinstance(value, unreal.Object):
            values[name] = value.get_path_name()
        elif isinstance(value, (bool, int, float, str)):
            values[name] = value
        else:
            values[name] = str(value)[:200]
    return values


# Kommandos, die der Adapter aus dem bestehenden Katalog kennt, aber erst in späteren
# Ausbaustufen über Python geliefert werden. Sie antworten mit einer klaren Grenze,
# statt eine nicht ausgeführte Änderung vorzutäuschen.
KNOWN_UNIMPLEMENTED = {
    # Leer: alle dem Adapter bekannten Kommandos sind registriert. Neue Grenzen tragen hier
    # eine ausdrückliche Meldung, statt als unbekannte Antwort durchzugehen.
}


def describe_operations():
    return {name: getattr(function, "operation_description", "") for name, function in OPERATIONS.items()}
