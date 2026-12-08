# SPDX-License-Identifier: MIT
"""Führt ein Skill-Skript in einem Blender ohne Oberfläche auf einer Kopie der Szene aus.

Aufruf durch skill_bridge (nie direkt durch das Modell):
  blender -b kopie.blend --factory-startup --python-exit-code 1 -P skill_job.py -- auftrag.json
auftrag.json enthält {"script": <absoluter Pfad>, "arguments": {...}}. Ausgabe: eine Zeile @@JSON@@{...}.
"""
import importlib.util
import json
import sys
import traceback

sys.dont_write_bytecode = True
MARK = "@@JSON@@"


def main():
    request_path = sys.argv[sys.argv.index("--") + 1]
    with open(request_path, encoding="utf-8") as stream:
        request = json.load(stream)
    spec = importlib.util.spec_from_file_location("missum_skill_job", request["script"])
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    outcome = module.run(**request.get("arguments", {}))

    def default(item):
        if hasattr(item, "__len__") and not isinstance(item, str):
            try:
                return list(item)
            except TypeError:
                pass
        return str(item)
    print(MARK + json.dumps(outcome if isinstance(outcome, dict) else {"value": outcome}, default=default,
                            ensure_ascii=False), flush=True)


try:
    main()
except Exception as error:  # noqa: BLE001 - als JSON melden, nicht als Ausnahme-Text
    print(MARK + json.dumps({"ok": False, "error": f"{type(error).__name__}: {error}",
                             "trace": traceback.format_exc()[-1200:]}), flush=True)
    sys.exit(1)
