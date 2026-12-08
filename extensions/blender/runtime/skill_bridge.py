# SPDX-License-Identifier: MIT
"""Brücke zu den Agent Skills aus EL4CTEO/blender-skills (Ordner skills/, MIT) im Missum-Blender.

Missum führt die geprüften Skill-Skripte über seinen eigenen Kanal aus, nicht über einen fremden
MCP-Server und nicht über den Host-Starter run_in_blender.py:

  skill.list      alle Skills mit Kurzbeschreibung und Skripten
  skill.guide     SKILL.md eines Skills (oder eine Referenz daraus), erst bei Bedarf geladen
  skill.describe  Parameter eines Skripts aus run() und seinen argparse-Angaben (per AST gelesen)
  skill.run       script.run(**args) live im Hauptthread oder als Hintergrundauftrag auf einer Kopie
  skill.job       Stand eines Hintergrundauftrags

Grenzen: nur Skripte aus skills/*/scripts mit run(); batch_process öffnet und leert Dateien und läuft
nicht. Unbekannte Argumente werden abgelehnt (die Skripte nehmen sonst still **_ an). Pfadargumente
müssen im Projektordner liegen. Vor jedem Live-Lauf entsteht ein Rückgängig-Schritt in Blender.
"""

import ast
import importlib.util
import inspect
import json
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from pathlib import Path

import bpy

ROOT = Path(__file__).resolve().parent / "skills"
JOB_RUNNER = Path(__file__).resolve().parent / "skill_job.py"
MARK = "@@JSON@@"
MAX_RESULT_BYTES = 128 * 1024
MAX_GUIDE_CHARS = 24000

# Skripte, die nicht über die Brücke laufen dürfen, mit Grund.
NOT_RUNNABLE = {
    "batch_process": "öffnet und leert .blend-Dateien (read_factory_settings) und ist für Stapelläufe ohne "
                     "offene Szene gedacht; einzelne Exporte mit blender-export-pipelines/export_asset.",
}
# Skripte, die die Szene nicht verändern (keine neue Sichtprüfung nötig). Der Wert nennt die
# Argumente, die sie doch zu einer Änderung machen.
READ_ONLY = {
    "env_report": (),
    "qa_check": (),
    "mesh_stats": (),
    "review_shots": (),
    "export_asset": (),
    "rig_check": ("fix",),
    "kit_check": ("fix",),
    "loop_check": ("fix",),
    "scene_audit": ("fix",),
    "texel_density": ("set",),
    "gn_builder": ("spec", "apply_to", "set"),
}
# Skripte, deren Ertrag Dateien sind; sie dürfen auf einer Kopie im Hintergrund laufen.
BACKGROUND_SCRIPTS = {"bake_maps", "render_batch", "export_asset", "review_shots", "qa_check", "mesh_stats"}
# Argumente, deren Textwert ein Datei- oder Ordnerpfad ist.
PATH_ARGUMENTS = {"out", "textures", "hdri", "heightmap", "export_heightmap", "export_splat", "export_points",
                  "image", "clip", "clips", "audio", "curvature_map", "ao_map", "spec", "map"}
PATH_KEYWORDS = {"auto", ""}

_MODULES = {}
_DESCRIPTIONS = {}
JOBS = {}
_JOBS_LOCK = threading.Lock()


class SkillError(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code
        self.message = message


# --------------------------------------------------------------------------- #
# Katalog und Anleitungen
# --------------------------------------------------------------------------- #

def _front_matter(text):
    """Name und description aus dem YAML-Kopf einer SKILL.md (ohne YAML-Bibliothek)."""
    fields = {}
    if text.startswith("---"):
        end = text.find("\n---", 3)
        for line in text[3:end].splitlines():
            if ":" in line and not line.startswith(" "):
                key, _, value = line.partition(":")
                fields[key.strip()] = value.strip().strip('"')
        text = text[end + 4:].lstrip("\n") if end > 0 else text
    return fields, text


def _skill_dirs():
    return sorted(path for path in ROOT.iterdir() if path.is_dir() and (path / "SKILL.md").is_file())


def _resolve_skill(name):
    wanted = str(name or "").strip().lower()
    if not wanted:
        raise SkillError("blender.skill_missing", "skill fehlt. skill.list nennt alle Skills.")
    for candidate in (wanted, "blender-" + wanted):
        path = ROOT / candidate
        if path.is_dir() and (path / "SKILL.md").is_file() and path.resolve().parent == ROOT:
            return path
    names = ", ".join(path.name for path in _skill_dirs())
    raise SkillError("blender.skill_unknown", f"Skill '{name}' gibt es nicht. Verfügbar: {names}.")


def _scripts(skill_dir):
    folder = skill_dir / "scripts"
    if not folder.is_dir():
        return []
    return sorted(path for path in folder.glob("*.py") if not path.name.startswith("_"))


def _resolve_script(skill_dir, name):
    wanted = str(name or "").strip()
    if wanted.endswith(".py"):
        wanted = wanted[:-3]
    for path in _scripts(skill_dir):
        if path.stem == wanted:
            return path
    available = ", ".join(path.stem for path in _scripts(skill_dir)) or "keine"
    raise SkillError("blender.skill_script_unknown",
                     f"Skript '{name}' gibt es in {skill_dir.name} nicht. Skripte: {available}.")


def skill_list(args, context):
    skills = []
    for skill_dir in _skill_dirs():
        fields, _ = _front_matter((skill_dir / "SKILL.md").read_text(encoding="utf-8"))
        description = fields.get("description", "")
        skills.append({
            "skill": skill_dir.name,
            "description": description[:220] + ("…" if len(description) > 220 else ""),
            "scripts": [path.stem for path in _scripts(skill_dir) if path.stem not in NOT_RUNNABLE],
            "references": sorted(path.stem for path in (skill_dir / "references").glob("*.md"))
            if (skill_dir / "references").is_dir() else [],
        })
    return {
        "skills": skills,
        "count": len(skills),
        "source": "EL4CTEO/blender-skills (MIT), siehe skills/UPSTREAM.md",
        "nextStep": "Bei einer Fachaufgabe zuerst skill.guide für den passenden Skill (Routing steht in "
                    "blender-core), dann skill.describe für das Skript und skill.run.",
    }


MISSUM_NOTE = (
    "> Missum: Skripte laufen über blender.skill operation=run (skill, script, args als Objekt mit den "
    "run()-Parametern), nicht über run_in_blender.py, MCP oder execute_blender_code. Ein Blick auf die Szene "
    "statt MCP look: blender.view.capture (view=review für Mehrfachansichten). Pfade relativ zum "
    "Projektordner oder mit // relativ zur .blend.\n\n"
)


def skill_guide(args, context):
    skill_dir = _resolve_skill(args.get("skill"))
    reference = str(args.get("reference") or "").strip()
    if reference:
        name = reference[:-3] if reference.endswith(".md") else reference
        path = skill_dir / "references" / f"{Path(name).name}.md"
        if not path.is_file():
            available = sorted(item.stem for item in (skill_dir / "references").glob("*.md")) \
                if (skill_dir / "references").is_dir() else []
            raise SkillError("blender.skill_reference_unknown",
                             f"Referenz '{reference}' fehlt in {skill_dir.name}. Vorhanden: {', '.join(available) or 'keine'}.")
        text = path.read_text(encoding="utf-8")
        title = f"{skill_dir.name}/references/{path.name}"
    else:
        _, text = _front_matter((skill_dir / "SKILL.md").read_text(encoding="utf-8"))
        text = MISSUM_NOTE + text
        title = f"{skill_dir.name}/SKILL.md"
    truncated = len(text) > MAX_GUIDE_CHARS
    return {
        "skill": skill_dir.name,
        "document": title,
        "text": text[:MAX_GUIDE_CHARS],
        "truncated": truncated,
        "scripts": [path.stem for path in _scripts(skill_dir) if path.stem not in NOT_RUNNABLE],
    }


# --------------------------------------------------------------------------- #
# Parameter eines Skripts
# --------------------------------------------------------------------------- #

def _literal(node):
    try:
        return ast.literal_eval(node)
    except (ValueError, TypeError, SyntaxError, RecursionError):
        return None


def describe_script(path):
    """Parameter aus run() und den add_argument-Aufrufen; ohne das Skript auszuführen."""
    key = str(path)
    if key in _DESCRIPTIONS:
        return _DESCRIPTIONS[key]
    tree = ast.parse(path.read_text(encoding="utf-8"))
    doc = ast.get_docstring(tree) or ""
    run = next((node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name == "run"), None)
    if run is None:
        raise SkillError("blender.skill_script_invalid", f"{path.stem} hat keine Funktion run().")
    positional = run.args.args
    defaults = [None] * (len(positional) - len(run.args.defaults)) + list(run.args.defaults)
    parameters = {}
    for argument, default in zip(positional, defaults):
        parameters[argument.arg] = {"name": argument.arg, "default": _literal(default) if default is not None else None,
                                    "required": default is None}
    for argument, default in zip(run.args.kwonlyargs, run.args.kw_defaults):
        parameters[argument.arg] = {"name": argument.arg, "default": _literal(default) if default is not None else None,
                                    "required": default is None}
    flags = {}
    # _bpyx.add_common(p) fügt --objects (Liste) hinzu; im AST des Skripts steht es nicht. Ohne diese Angabe
    # käme ein einzelner Name als Text an, und die Skripte liefen über seine Buchstaben (E2E-Lauf B2).
    if any(isinstance(node, ast.Call) and getattr(node.func, "attr", "") == "add_common" for node in ast.walk(tree)):
        flags["objects"] = {"flag": "--objects", "dest": "objects", "nargs": "*",
                            "help": "Objektnamen; ohne Angabe die Auswahl, sonst alle sichtbaren Meshes"}
    for node in ast.walk(tree):
        if not (isinstance(node, ast.Call) and getattr(node.func, "attr", "") == "add_argument"):
            continue
        names = [_literal(item) for item in node.args if isinstance(_literal(item), str)]
        options = {item.arg: item.value for item in node.keywords if item.arg}
        long_name = next((name for name in names if name.startswith("--")), names[0] if names else "")
        if not long_name:
            continue
        dest = _literal(options["dest"]) if "dest" in options else long_name.lstrip("-").replace("-", "_")
        action = _literal(options.get("action")) if "action" in options else None
        info = {"flag": long_name, "dest": dest}
        if action:
            info["action"] = action
        if "choices" in options:
            choices = _literal(options["choices"])
            if isinstance(choices, (list, tuple)):
                info["choices"] = list(choices)
            else:
                # list(PROFILES), sorted(PRESETS): erst mit dem geladenen Modul auflösbar.
                info["_choicesExpression"] = ast.unparse(options["choices"])
        if "nargs" in options:
            info["nargs"] = _literal(options["nargs"])
        if "type" in options and isinstance(options["type"], ast.Name):
            info["type"] = options["type"].id
        if "help" in options and isinstance(_literal(options["help"]), str):
            info["help"] = _literal(options["help"])
        flags[long_name.lstrip("-")] = info
    _resolve_choice_expressions(path, flags)
    for info in flags.values():
        if info["dest"] in parameters:
            parameters[info["dest"]].update({name: value for name, value in info.items() if name != "dest"})
    described = {"doc": doc, "parameters": parameters, "flags": flags}
    _DESCRIPTIONS[key] = described
    return described


def _resolve_choice_expressions(path, flags):
    """Berechnete Auswahlwerte (list(PROFILES)) im Namensraum des geprüften, mitgelieferten Skripts auswerten."""
    pending = [info for info in flags.values() if "_choicesExpression" in info]
    if not pending:
        return
    try:
        namespace = dict(vars(_load(path)))
    except Exception:  # noqa: BLE001 - ohne Auswahlwerte beschreiben statt scheitern
        namespace = None
    for info in pending:
        expression = info.pop("_choicesExpression")
        try:
            values = eval(compile(expression, f"<{path.stem} choices>", "eval"), namespace) if namespace else None  # noqa: S307
        except Exception:  # noqa: BLE001
            values = None
        if isinstance(values, (list, tuple, set, frozenset, dict)):
            info["choices"] = [str(item) for item in (sorted(values) if isinstance(values, (set, frozenset)) else values)]
        else:
            info["choicesFrom"] = expression[:80]


def _type_label(info):
    if "choices" in info:
        return "|".join(str(item) for item in info["choices"])
    if info.get("action") in ("store_true", "store_false"):
        return "bool"
    kind = info.get("type") or (type(info.get("default")).__name__ if info.get("default") is not None else "")
    if info.get("nargs") in ("*", "+") or isinstance(info.get("nargs"), int):
        return f"Liste[{kind or 'text'}]"
    return kind or "text"


def signature(path):
    described = describe_script(path)
    parts = []
    for name, info in described["parameters"].items():
        label = f"{name}: {_type_label(info)}"
        if not info.get("required") and info.get("default") is not None:
            label += f" = {json.dumps(info['default'], ensure_ascii=False)}"
        parts.append(label)
    return f"{path.stem}({', '.join(parts)})"


def skill_describe(args, context):
    skill_dir = _resolve_skill(args.get("skill"))
    script = args.get("script")
    if not script:
        return {
            "skill": skill_dir.name,
            "scripts": [{"script": path.stem, "signature": signature(path),
                         "summary": describe_script(path)["doc"].splitlines()[0] if describe_script(path)["doc"] else "",
                         "runnable": path.stem not in NOT_RUNNABLE,
                         "changesScene": path.stem not in READ_ONLY}
                        for path in _scripts(skill_dir)],
            "nextStep": "skill.describe mit script nennt alle Parameter samt Hilfetext.",
        }
    path = _resolve_script(skill_dir, script)
    described = describe_script(path)
    return {
        "skill": skill_dir.name,
        "script": path.stem,
        "signature": signature(path),
        "doc": described["doc"][:6000],
        "parameters": list(described["parameters"].values()),
        "runnable": path.stem not in NOT_RUNNABLE,
        "blockedReason": NOT_RUNNABLE.get(path.stem),
        "background": path.stem in BACKGROUND_SCRIPTS,
        "changesScene": path.stem not in READ_ONLY,
        "pathArguments": sorted(name for name in described["parameters"] if name in PATH_ARGUMENTS),
    }


# --------------------------------------------------------------------------- #
# Argumente prüfen
# --------------------------------------------------------------------------- #

def _inside(path, root):
    try:
        return Path(path).resolve().is_relative_to(Path(root).resolve())
    except (OSError, ValueError):
        return False


def confine_path(value, workspace, blend_path=""):
    """Pfad im Projektordner als absoluter Pfad; //rel ist relativ zur .blend, rel zum Projektordner."""
    text = str(value).strip()
    if text.startswith("//"):
        base = Path(blend_path).parent if blend_path else Path(workspace)
        candidate = base / text[2:]
    else:
        candidate = Path(text)
        if not candidate.is_absolute():
            candidate = Path(workspace) / candidate
    # Platzhalter wie //render/#### bleiben erhalten; geprüft wird der Ordner davor.
    probe = candidate
    while "#" in probe.name:
        probe = probe.parent
    if not workspace or not _inside(probe, workspace):
        raise SkillError("blender.skill_path_outside",
                         f"Pfad '{text}' liegt außerhalb des Projektordners {workspace}. Pfade relativ zum "
                         "Projektordner oder mit // relativ zur .blend angeben.")
    return str(candidate)


def _coerce(info, value):
    kind = info.get("type")
    nargs = info.get("nargs")
    try:
        if nargs in ("*", "+") or isinstance(nargs, int) and nargs > 1:
            items = value if isinstance(value, (list, tuple)) else [value]
            if kind in ("int", "float"):
                caster = int if kind == "int" else float
                items = [caster(item) for item in items]
            if isinstance(nargs, int) and len(items) != nargs:
                raise SkillError("blender.skill_argument_invalid",
                                 f"{info['name']} braucht genau {nargs} Werte, erhalten: {len(items)}.")
            return list(items)
        if kind == "int":
            return int(value)
        if kind == "float":
            return float(value)
    except (TypeError, ValueError) as error:
        raise SkillError("blender.skill_argument_invalid", f"{info['name']}: {error}") from error
    return value


def normalize_arguments(path, raw, workspace, blend_path=""):
    """Argumente des Modells auf run()-Parameter abbilden; Flags (--max-tris) und store_false beachten."""
    described = describe_script(path)
    parameters = described["parameters"]
    flags = described["flags"]
    result = {}
    unknown = []
    for key, value in (raw or {}).items():
        name = str(key).strip().lstrip("-")  # "out " aus der JSON-Grammatik wie "out" lesen
        flag = flags.get(name) or flags.get(name.replace("_", "-"))
        target = name.replace("-", "_")
        if flag:
            target = flag["dest"]
            if flag.get("action") == "store_false" and target != name.replace("-", "_"):
                value = not bool(value)
        if target not in parameters:
            unknown.append(str(key))
            continue
        info = dict(parameters[target])
        info["name"] = target
        if "choices" in info and value not in info["choices"] and not (
                isinstance(value, list) and all(item in info["choices"] for item in value)):
            raise SkillError("blender.skill_argument_invalid",
                             f"{target}={value!r} ist nicht erlaubt. Möglich: {', '.join(map(str, info['choices']))}.")
        value = _coerce(info, value)
        if target in PATH_ARGUMENTS:
            if isinstance(value, str) and value not in PATH_KEYWORDS:
                value = confine_path(value, workspace, blend_path)
            elif isinstance(value, list):
                value = [confine_path(item, workspace, blend_path) if isinstance(item, str) else item for item in value]
        result[target] = value
    if unknown:
        raise SkillError("blender.skill_argument_unknown",
                         f"{path.stem} kennt {', '.join(unknown)} nicht. Parameter: {', '.join(parameters)}. "
                         "skill.describe nennt Typen und Werte.")
    missing = [name for name, info in parameters.items() if info.get("required") and name not in result
               and name not in ("_",)]
    # run() hat bei den Skills fast immer Vorgaben; ein fehlender Pflichtwert wird klar benannt.
    if missing:
        raise SkillError("blender.skill_argument_missing", f"{path.stem} braucht {', '.join(missing)}.")
    return result


def changes_scene(script, arguments):
    if script not in READ_ONLY:
        return True
    switches = READ_ONLY[script]
    return any(arguments.get(name) not in (None, False, "", [], {}) for name in switches)


# --------------------------------------------------------------------------- #
# Ausführung
# --------------------------------------------------------------------------- #

def _load(path):
    key = str(path)
    module = _MODULES.get(key)
    if module is not None:
        return module
    name = f"missum_skill_{path.parent.parent.name.replace('-', '_')}_{path.stem}"
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    previous = sys.dont_write_bytecode
    try:
        # Der signierte Laufzeitordner muss unverändert bleiben: keine __pycache__-Dateien.
        sys.dont_write_bytecode = True
        spec.loader.exec_module(module)
    finally:
        sys.dont_write_bytecode = previous
    _MODULES[key] = module
    return module


def _json_safe(value):
    """JSON wie _bpyx.emit: Vektoren und Mengen als Listen, Rest als Text."""
    def default(item):
        if hasattr(item, "__len__") and not isinstance(item, str):
            try:
                return [round(entry, 5) if isinstance(entry, float) else entry for entry in item]
            except TypeError:
                pass
        if isinstance(item, (set, frozenset)):
            return sorted(item)
        return str(item)
    return json.loads(json.dumps(value, default=default, ensure_ascii=False, allow_nan=False))


def _view3d_override():
    """Fenster, 3D-Ansicht und Region für Operatoren, die einen Viewport erwarten (Live-Sitzung)."""
    window_manager = bpy.context.window_manager
    for window in getattr(window_manager, "windows", []) or []:
        for area in window.screen.areas:
            if area.type == "VIEW_3D":
                region = next((item for item in area.regions if item.type == "WINDOW"), None)
                if region is not None:
                    return {"window": window, "area": area, "region": region, "screen": window.screen}
    return {}


def _run_live(path, arguments, label, push_undo=True):
    module = _load(path)
    if not hasattr(module, "run"):
        raise SkillError("blender.skill_script_invalid", f"{path.stem} hat keine Funktion run().")
    try:
        if push_undo and not bpy.app.background:
            bpy.ops.ed.undo_push(message=label)
    except Exception:  # noqa: BLE001 - ohne Rückgängig-Schritt weiterarbeiten
        pass
    override = {} if bpy.app.background else _view3d_override()
    started = time.monotonic()
    if override:
        with bpy.context.temp_override(**override):
            outcome = module.run(**arguments)
    else:
        outcome = module.run(**arguments)
    return outcome, time.monotonic() - started


def _start_job(path, arguments, context):
    """Hintergrundauftrag: Kopie der Szene, eigenes Blender ohne Oberfläche, Ergebnis über skill.job."""
    job_id = uuid.uuid4().hex[:16]
    folder = Path(tempfile.gettempdir()) / "missum-blender-jobs" / job_id
    folder.mkdir(parents=True, exist_ok=True)
    copy = folder / "szene.blend"
    bpy.ops.wm.save_as_mainfile(filepath=str(copy), copy=True, relative_remap=True)
    request = folder / "auftrag.json"
    request.write_text(json.dumps({"script": str(path), "arguments": arguments}, ensure_ascii=False), encoding="utf-8")
    command = [bpy.app.binary_path, "-b", str(copy), "--factory-startup", "--python-exit-code", "1",
               "-P", str(JOB_RUNNER), "--", str(request)]
    environment = dict(os.environ)
    environment["PYTHONDONTWRITEBYTECODE"] = "1"
    job = {"jobId": job_id, "state": "running", "script": path.stem, "skill": path.parent.parent.name,
           "startedAt": time.time(), "workspace": context.get("workspaceRoot", "")}
    with _JOBS_LOCK:
        JOBS[job_id] = job

    def worker():
        try:
            completed = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace",
                                       env=environment, timeout=3600,
                                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            line = next((item for item in reversed(completed.stdout.splitlines()) if item.startswith(MARK)), "")
            payload = json.loads(line[len(MARK):]) if line else None
            with _JOBS_LOCK:
                if isinstance(payload, dict) and payload.get("ok") is not False:
                    job.update(state="completed", result=payload)
                else:
                    tail = (completed.stderr or completed.stdout or "")[-1500:]
                    job.update(state="failed", error=(payload or {}).get("error") or f"Exitcode {completed.returncode}",
                               log=tail)
        except subprocess.TimeoutExpired:
            with _JOBS_LOCK:
                job.update(state="failed", error="Zeitlimit von 60 Minuten überschritten.")
        except Exception as error:  # noqa: BLE001
            with _JOBS_LOCK:
                job.update(state="failed", error=f"{type(error).__name__}: {error}")
        finally:
            job["finishedAt"] = time.time()
            try:
                for item in folder.iterdir():
                    item.unlink()
                folder.rmdir()
            except OSError:
                pass

    threading.Thread(target=worker, daemon=True).start()
    return job_id


def _limit(payload):
    text = json.dumps(payload, ensure_ascii=False)
    if len(text.encode("utf-8")) <= MAX_RESULT_BYTES:
        return payload, None
    return None, f"Das Ergebnis ist {len(text)} Zeichen lang und wurde weggelassen; Werte gezielt anfragen."


def skill_run(args, context):
    skill_dir = _resolve_skill(args.get("skill"))
    path = _resolve_script(skill_dir, args.get("script"))
    if path.stem in NOT_RUNNABLE:
        raise SkillError("blender.skill_script_blocked", f"{path.stem} läuft nicht über Missum: {NOT_RUNNABLE[path.stem]}")
    raw = args.get("args")
    if raw is None:
        raw = {}
    if not isinstance(raw, dict):
        raise SkillError("blender.skill_argument_invalid", "args muss ein Objekt mit den run()-Parametern sein.")
    workspace = context.get("workspaceRoot", "")
    arguments = normalize_arguments(path, raw, workspace, bpy.data.filepath or "")
    mode = str(args.get("mode") or "live").strip().lower()
    operation_id = str(args.get("operationId") or context.get("operationId") or "")
    ledger = context.get("ledger")
    if operation_id and ledger is not None and operation_id in ledger:
        known = ledger[operation_id]
        return {"skill": skill_dir.name, "script": path.stem, "deduplicatedInBlender": True,
                "outcome": known.get("outcome"), "summary": known.get("summary")}
    changed = changes_scene(path.stem, arguments)
    if mode == "background":
        if path.stem not in BACKGROUND_SCRIPTS:
            raise SkillError("blender.skill_background_refused",
                             f"{path.stem} ändert die offene Szene und läuft nur live. Im Hintergrund laufen: "
                             f"{', '.join(sorted(BACKGROUND_SCRIPTS))}.")
        job_id = _start_job(path, arguments, context)
        return {"skill": skill_dir.name, "script": path.stem, "mode": "background", "state": "running",
                "jobId": job_id, "changedScene": False,
                "nextStep": "Ergebnis mit blender.skill operation=job und dieser jobId abholen; die offene Szene "
                            "bleibt unverändert, nur Dateien entstehen."}
    if mode != "live":
        raise SkillError("blender.skill_argument_invalid", "mode ist live oder background.")
    objects_before = {obj.name for obj in bpy.data.objects}
    label = f"Missum: {skill_dir.name}/{path.stem}"
    try:
        outcome, seconds = _run_live(path, arguments, label)
    except SkillError:
        raise
    except Exception as error:  # noqa: BLE001 - Teiländerungen ehrlich melden
        if operation_id and ledger is not None:
            ledger[operation_id] = {"outcome": "failed", "summary": f"{path.stem} scheiterte: {error}"}
        raise SkillError(
            "blender.skill_failed",
            f"{path.stem} scheiterte: {type(error).__name__}: {error}. Teile können die Szene schon verändert "
            "haben; in Blender ist ein Rückgängig-Schritt davor angelegt. Szene mit blender.scene.read prüfen "
            "und gezielt korrigieren, Argumente mit skill.describe abgleichen.") from error
    payload = _json_safe(outcome if isinstance(outcome, dict) else {"value": outcome})
    payload, warning = _limit(payload)
    answer = {
        "skill": skill_dir.name,
        "script": path.stem,
        "mode": "live",
        "arguments": _json_safe(arguments),
        "seconds": round(seconds, 2),
        "changedScene": changed,
        "newObjects": sorted({obj.name for obj in bpy.data.objects} - objects_before),
        "sceneName": bpy.context.scene.name,
        "projectPath": bpy.data.filepath or "",
        "unsavedChanges": bool(bpy.data.is_dirty),
    }
    if payload is not None:
        answer["result"] = payload
    if warning:
        answer["resultWarning"] = warning
    if isinstance(payload, dict) and payload.get("ok") is False:
        answer["scriptError"] = payload.get("error")
    if args.get("save") is True and context.get("saveProject") is not None:
        try:
            answer["saved"] = context["saveProject"]()
            answer["unsavedChanges"] = bool(bpy.data.is_dirty)
        except Exception as error:  # noqa: BLE001 - Lauf bleibt gültig, nur das Speichern scheiterte
            answer["saved"] = {"saved": False, "error": getattr(error, "message", str(error))}
    if operation_id and ledger is not None:
        ledger[operation_id] = {"outcome": "applied", "summary": f"{skill_dir.name}/{path.stem} ausgeführt"}
        while len(ledger) > 200:
            ledger.pop(next(iter(ledger)))
    return answer


def skill_job(args, context):
    job_id = str(args.get("jobId") or "").strip()
    with _JOBS_LOCK:
        job = JOBS.get(job_id)
        snapshot = dict(job) if job else None
    if snapshot is None:
        raise SkillError("blender.skill_job_unknown",
                         f"Auftrag '{job_id}' ist in dieser Blender-Sitzung nicht bekannt.")
    snapshot.pop("workspace", None)
    if snapshot.get("result") is not None:
        result, warning = _limit(snapshot["result"])
        snapshot["result"] = result
        if warning:
            snapshot["resultWarning"] = warning
    snapshot["seconds"] = round((snapshot.get("finishedAt") or time.time()) - snapshot["startedAt"], 1)
    return snapshot


COMMANDS = {
    "skill.list": skill_list,
    "skill.guide": skill_guide,
    "skill.describe": skill_describe,
    "skill.run": skill_run,
    "skill.job": skill_job,
}
