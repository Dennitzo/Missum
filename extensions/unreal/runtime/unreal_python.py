# SPDX-License-Identifier: MIT
"""Freies Editor-Python für Missum: `python.run` führt Code im laufenden Unreal-Editor aus.

Das ist der Harness-Weg ohne eigenes Engine-Plugin: alles, was Epics Python-API im Editor
kann (Assets, Actors, Materialien, Subsysteme, Projekteinstellungen, Imports), steht dem
Agenten offen. Ausgaben von print und die Variable `result` kommen zurück. Änderungen laufen
in einer Editor-Transaktion und lassen sich mit Strg+Z zurücknehmen.
"""

import ast
import contextlib
import io
import json
import traceback

import unreal

import unreal_ops as ops


MAX_CODE = 65536
MAX_OUTPUT = 120000
# Prozessstarts und das Löschen von Dateien gehören nicht in den Editor; das gilt wie in Blender.
# Geprüft wird, was der Code tut (Import, Aufruf), nicht welche Wörter in ihm vorkommen: ein Kommentar
# oder ein Text, der "subprocess" nennt, ist erlaubt.
BLOCKED_MODULES = ("subprocess", "webbrowser", "ctypes")
BLOCKED_CALLS = {
    "os": ("system", "popen", "remove", "unlink", "rmdir", "removedirs", "startfile",
           "spawnl", "spawnv", "execl", "execv"),
    "shutil": ("rmtree",),
}
BLOCKED_HINT = ("Assets löscht unreal.EditorAssetLibrary.delete_asset, Actors unreal.actor operation=remove; "
                "Dateien anlegen und lesen ist erlaubt.")


def blocked_uses(code):
    """Gesperrte Importe und Aufrufe im Code; ein Syntaxfehler zeigt sich erst beim Ausführen."""
    try:
        tree = ast.parse(code)
    except SyntaxError:
        return []
    found = []
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            found += [alias.name for alias in node.names if alias.name.split(".")[0] in BLOCKED_MODULES]
        elif isinstance(node, ast.ImportFrom):
            module = (node.module or "").split(".")[0]
            if module in BLOCKED_MODULES:
                found.append(module)
            found += [f"{module}.{alias.name}" for alias in node.names
                      if alias.name in BLOCKED_CALLS.get(module, ())]
        elif isinstance(node, ast.Attribute) and isinstance(node.value, ast.Name):
            if node.attr in BLOCKED_CALLS.get(node.value.id, ()):
                found.append(f"{node.value.id}.{node.attr}")
        elif isinstance(node, ast.Call) and isinstance(node.func, ast.Name) and node.func.id == "__import__":
            name = node.args[0].value if node.args and isinstance(node.args[0], ast.Constant) else ""
            if str(name).split(".")[0] in BLOCKED_MODULES:
                found.append(str(name))
    return sorted(set(found))


def _json_safe(value, depth=0):
    if depth > 4:
        return repr(value)[:2000]
    if value is None or isinstance(value, (bool, int, float, str)):
        return value
    if isinstance(value, (list, tuple, set)):
        return [_json_safe(item, depth + 1) for item in list(value)[:500]]
    if isinstance(value, dict):
        return {str(key): _json_safe(item, depth + 1) for key, item in list(value.items())[:500]}
    if isinstance(value, unreal.Object):
        try:
            return {"class": value.get_class().get_name(), "path": value.get_path_name()}
        except Exception:
            return repr(value)[:2000]
    for attribute in ("x", "y", "z"):
        if not hasattr(value, attribute):
            break
    else:
        try:
            return {"x": float(value.x), "y": float(value.y), "z": float(value.z)}
        except Exception:
            pass
    return repr(value)[:2000]


@ops.operation("python.run", "Führt Python-Code mit dem Modul unreal im Editor aus; print und result kommen zurück.")
def op_python_run(arguments, context):
    code = ops.text(arguments, "code")
    if not code.strip():
        raise ops.OpsError("unreal.python_empty", "Es fehlt Python-Code.")
    if len(code) > MAX_CODE:
        raise ops.OpsError("unreal.python_too_long", "Der Python-Code ist zu lang (höchstens 64 KB).")
    blocked = blocked_uses(code)
    if blocked:
        raise ops.OpsError("unreal.python_blocked",
                           "Diese Aufrufe sind im Editor gesperrt: " + ", ".join(blocked) + ". " + BLOCKED_HINT)
    namespace = {"unreal": unreal, "result": None, "__name__": "__missum__"}
    stdout = io.StringIO()
    description = ops.text(arguments, "description") or "Missum Python"
    error = None
    suggestion = None
    try:
        with unreal.ScopedEditorTransaction(description[:120]):
            with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stdout):
                exec(compile(code, "<missum>", "exec"), namespace)
    except BaseException as failure:
        error = traceback.format_exc(limit=8)
        suggestion = _attribute_suggestion(failure)
    output = stdout.getvalue()
    if len(output) > MAX_OUTPUT:
        output = output[:MAX_OUTPUT] + "\n… (gekürzt)"
    world = ops.current_world()
    response = {
        "ok": error is None,
        "stdout": output,
        "result": _json_safe(namespace.get("result")),
        "world": world.get_path_name() if world is not None else "",
    }
    if error is not None:
        response["error"] = error[-8000:]
        response["hint"] = "Der Code warf eine Ausnahme; Änderungen bis dahin bleiben in der Transaktion und sind mit Strg+Z rücknehmbar."
        if suggestion:
            response["suggestion"] = suggestion
    try:
        json.dumps(response)
    except (TypeError, ValueError):
        response["result"] = repr(namespace.get("result"))[:2000]
    return response


def _attribute_suggestion(failure):
    """Names the real Unreal Python API when the model guessed a method or property name.

    Python 3.10+ AttributeError carries obj and name; Unreal's names often differ from the C++
    ones (set_actor_scale3d, root_component), so close matches save a blind retry.
    """
    if not isinstance(failure, AttributeError):
        return None
    name = getattr(failure, "name", None)
    target = getattr(failure, "obj", None)
    if not name or target is None:
        return None
    import difflib
    try:
        public = [entry for entry in dir(target) if not entry.startswith("_")]
    except Exception:
        return None
    parts = [part for part in name.lower().replace("get_", "").replace("set_", "").split("_") if len(part) > 2]
    close = difflib.get_close_matches(name, public, n=6, cutoff=0.6)
    related = [entry for entry in public if parts and all(part in entry.lower() for part in parts)]
    candidates = list(dict.fromkeys(close + related))[:10]
    type_name = type(target).__name__
    if not candidates:
        return f"{type_name} hat kein '{name}'. Prüfe die verfügbaren Namen mit print(dir(obj))."
    return f"{type_name} hat kein '{name}'. Passende vorhandene Namen: " + ", ".join(candidates) + "."
