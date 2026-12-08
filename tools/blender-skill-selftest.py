"""Selbsttest der Skill-Brücke in einem echten Blender ohne Oberfläche.

Aufruf (Blender 5.2+):
  blender -b --factory-startup --python-exit-code 1 -P tools/blender-skill-selftest.py -- <leerer Projektordner>

Baut eine kleine Szene, speichert sie als Szene.blend im Projektordner und prüft skill.list, guide,
describe, die Argumentprüfung, die Pfadgrenze, die Sperre von batch_process, Live-Läufe der zentralen
Skripte und einen Hintergrundauftrag. Ausgabe: eine Zeile je Prüfung, am Ende eine Zusammenfassung;
Exitcode 1 bei einem Fehler.
"""
import importlib.util
import json
import sys
import time
from pathlib import Path

sys.dont_write_bytecode = True

import bpy  # noqa: E402

REPOSITORY = Path(__file__).resolve().parents[1]
RUNTIME = REPOSITORY / "extensions" / "blender" / "runtime"
WORKSPACE = Path(sys.argv[sys.argv.index("--") + 1]).resolve()
WORKSPACE.mkdir(parents=True, exist_ok=True)

spec = importlib.util.spec_from_file_location("missum_skill_bridge", RUNTIME / "skill_bridge.py")
bridge = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bridge)

CONTEXT = {"workspaceRoot": str(WORKSPACE), "ledger": {}, "operationId": ""}
checks, failures = 0, []


def check(condition, label, detail=""):
    global checks
    checks += 1
    print(("ok       " if condition else "FEHLER   ") + label + (f"  ({detail})" if detail and not condition else ""))
    if not condition:
        failures.append(label + (f": {detail}" if detail else ""))


def call(command, **args):
    try:
        return bridge.COMMANDS[command](args, CONTEXT), None
    except bridge.SkillError as error:
        return None, error
    except Exception as error:  # noqa: BLE001
        return None, error


def run(skill, script, _mode="live", **args):
    return call("skill.run", skill=skill, script=script, args=args, mode=_mode)


# Szene: Würfel als Kiste, Boden, eine Kamera; gespeichert im Projektordner.
for obj in list(bpy.data.objects):
    bpy.data.objects.remove(obj, do_unlink=True)
bpy.ops.mesh.primitive_cube_add(size=1.0, location=(0, 0, 0.5))
crate = bpy.context.active_object
crate.name = "SM_Kiste"
bpy.ops.mesh.primitive_plane_add(size=4.0, location=(0, 0, 0))
bpy.context.active_object.name = "Boden"
blend = WORKSPACE / "Szene.blend"
bpy.ops.wm.save_as_mainfile(filepath=str(blend))

# Katalog und Anleitungen
listed, error = call("skill.list")
check(error is None and listed["count"] == 28, "skill.list nennt 28 Skills", str(error or listed and listed["count"]))
core = next((item for item in (listed or {}).get("skills", []) if item["skill"] == "blender-core"), None)
check(core is not None and "env_report" in core["scripts"], "blender-core mit env_report")
pipeline = next((item for item in (listed or {}).get("skills", []) if item["skill"] == "blender-pipeline-automation"), {})
check("batch_process" not in pipeline.get("scripts", []), "batch_process steht nicht unter den ausführbaren Skripten")
guide, error = call("skill.guide", skill="core")
check(error is None and guide["text"].startswith("> Missum:") and "Route to the specialized skill" in guide["text"],
      "guide mit Kurzname und Missum-Hinweis", str(error))
reference, error = call("skill.guide", skill="blender-core", reference="api-changes-5x")
check(error is None and "5." in reference["text"], "guide liefert eine Referenz", str(error))
_, error = call("skill.guide", skill="blender-gibtsnicht")
check(isinstance(error, bridge.SkillError) and error.code == "blender.skill_unknown", "unbekannter Skill wird benannt")

# Parameter aller Skripte lassen sich beschreiben
broken = []
for skill_dir in bridge._skill_dirs():
    for path in bridge._scripts(skill_dir):
        try:
            bridge.signature(path)
        except Exception as problem:  # noqa: BLE001
            broken.append(f"{path.stem}: {problem}")
check(not broken, "alle Skripte beschreibbar", "; ".join(broken))
described, error = call("skill.describe", skill="blender-asset-qa", script="qa_check")
profile = next((item for item in (described or {}).get("parameters", []) if item["name"] == "profile"), {})
check(error is None and "game" in profile.get("choices", []) and "roblox" in profile.get("choices", []),
      "describe nennt Auswahlwerte", json.dumps(profile))
check(error is None and described["changesScene"] is False, "qa_check gilt als lesend")
pbr, error = call("skill.describe", skill="blender-pbr-materials", script="build_pbr_material")
preset = next((item for item in (pbr or {}).get("parameters", []) if item["name"] == "preset"), {})
check(error is None and "gold" in preset.get("choices", []), "berechnete Auswahlwerte (sorted(PRESETS)) aufgelöst",
      json.dumps(preset)[:200])

# Argumentprüfung und Grenzen
_, error = run("blender-asset-qa", "qa_check", objects=["SM_Kiste"], erfunden=1)
check(isinstance(error, bridge.SkillError) and error.code == "blender.skill_argument_unknown", "unbekanntes Argument abgelehnt")
_, error = run("blender-asset-qa", "qa_check", objects=["SM_Kiste"], profile="mobil")
check(isinstance(error, bridge.SkillError) and error.code == "blender.skill_argument_invalid", "ungültiger Auswahlwert abgelehnt")
_, error = run("blender-export-pipelines", "export_asset", preset="unreal", objects=["SM_Kiste"], out="C:/Windows/Temp/x.fbx")
check(isinstance(error, bridge.SkillError) and error.code == "blender.skill_path_outside", "Pfad außerhalb des Projekts abgelehnt")
_, error = run("blender-export-pipelines", "export_asset", preset="unreal", objects=["SM_Kiste"], out="//../../x.fbx")
check(isinstance(error, bridge.SkillError) and error.code == "blender.skill_path_outside", "// mit .. aus dem Projekt abgelehnt")
_, error = run("blender-pipeline-automation", "batch_process")
check(isinstance(error, bridge.SkillError) and error.code == "blender.skill_script_blocked", "batch_process gesperrt")
single = bridge.normalize_arguments(bridge._resolve_script(bridge._resolve_skill("asset-qa"), "qa_check"),
                                    {"objects": "SM_Kiste"}, str(WORKSPACE), str(blend))
check(single == {"objects": ["SM_Kiste"]}, "einzelner Objektname wird zur Liste (add_common)", json.dumps(single))
normalized = bridge.normalize_arguments(bridge._resolve_script(bridge._resolve_skill("asset-qa"), "qa_check"),
                                        {"--no-uv": True, "max-tris": "5000"}, str(WORKSPACE), str(blend))
check(normalized == {"uv": False, "max_tris": 5000}, "Flags --no-uv und max-tris auf run()-Parameter abgebildet",
      json.dumps(normalized))

# Live-Läufe
result, error = run("blender-core", "env_report")
check(error is None and result["changedScene"] is False and result["result"].get("blender", "").startswith("5."),
      "env_report", str(error))
result, error = run("blender-asset-qa", "qa_check", objects=["SM_Kiste"], profile="game")
check(error is None and "pass" in result["result"], "qa_check meldet pass", str(error or result))
result, error = run("blender-retopology-uv", "uv_pack", objects=["SM_Kiste"], method="smart")
check(error is None and result["changedScene"] is True, "uv_pack ändert die Szene", str(error or result.get("scriptError")))
result, error = run("blender-pbr-materials", "build_pbr_material", name="M_Kiste", preset="wood", objects=["SM_Kiste"])
check(error is None and bpy.data.materials.get("M_Kiste") is not None, "build_pbr_material legt M_Kiste an",
      str(error or result.get("scriptError")))
result, error = run("blender-game-optimization", "mesh_stats", objects=["SM_Kiste"])
check(error is None and result["changedScene"] is False, "mesh_stats", str(error))
result, error = run("blender-game-optimization", "make_lods", objects=["SM_Kiste"])
check(error is None and not result.get("scriptError"), "make_lods", str(error or result.get("scriptError")))
review = WORKSPACE / "Captures" / "Blender" / "review.png"
result, error = run("blender-asset-qa", "review_shots", objects=["SM_Kiste"], out="Captures/Blender/review.png",
                    mode="random", res=256)
check(error is None and review.is_file() and review.stat().st_size > 0, "review_shots schreibt ins Projekt",
      str(error or result.get("scriptError")))
result, error = run("blender-export-pipelines", "export_asset", preset="unreal", objects=["SM_Kiste"],
                    out="Import/Blender/SM_Kiste.fbx")
exported = WORKSPACE / "Import" / "Blender" / "SM_Kiste.fbx"
check(error is None and exported.is_file() and exported.stat().st_size > 0 and result["changedScene"] is False,
      "export_asset unreal nach Import/Blender", str(error or result.get("scriptError")))
result, error = run("blender-geometry-nodes", "gn_builder", describe_types=["GeometryNodeMeshCube"])
check(error is None and result["changedScene"] is False, "gn_builder describe lesend", str(error or result.get("scriptError")))
result, error = run("blender-scene-setup", "scene_audit")
check(error is None and result["changedScene"] is False, "scene_audit ohne fix lesend", str(error))
CONTEXT["operationId"] = "probe-op-1"
first, error = run("blender-retopology-uv", "texel_density", objects=["SM_Kiste"], res=1024)
second, _ = run("blender-retopology-uv", "texel_density", objects=["SM_Kiste"], res=1024)
check(error is None and second.get("deduplicatedInBlender") is True, "gleiche operationId wird nicht doppelt ausgeführt")
CONTEXT["operationId"] = ""
bpy.ops.wm.save_mainfile()

# Hintergrundauftrag auf einer Kopie
_, error = run("blender-retopology-uv", "uv_pack", _mode="background", objects=["SM_Kiste"])
check(isinstance(error, bridge.SkillError) and error.code == "blender.skill_background_refused",
      "szenenändernde Skripte laufen nicht im Hintergrund")
started, error = run("blender-game-optimization", "mesh_stats", _mode="background", objects=["SM_Kiste"])
check(error is None and started.get("jobId"), "Hintergrundauftrag startet", str(error))
job = None
deadline = time.monotonic() + 180
while started and time.monotonic() < deadline:
    job, error = call("skill.job", jobId=started["jobId"])
    if job and job["state"] != "running":
        break
    time.sleep(1)
check(job is not None and job["state"] == "completed" and isinstance(job.get("result"), dict),
      "Hintergrundauftrag liefert ein Ergebnis", json.dumps(job)[:400] if job else str(error))
# Neue Szenenoperationen (scene_ops): radius, rotation, Duplikat-Name, Import, mesh-Statistik, review, render
ops_spec = importlib.util.spec_from_file_location("missum_scene_ops", RUNTIME / "scene_ops.py")
scene_ops = importlib.util.module_from_spec(ops_spec)
ops_spec.loader.exec_module(scene_ops)
OPS_CONTEXT = {"instanceId": "selbsttest", "ledger": {}, "allowPython": True, "workspaceRoot": str(WORKSPACE)}


def edit(*steps):
    return scene_ops.handle("scene.edit", {"operations": list(steps)}, "", OPS_CONTEXT)


reply = edit({"op": "object.create", "primitive": "sphere", "name": "Kugel", "radius": 0.5, "location": [3, 0, 0.5]})
sphere = bpy.data.objects.get("Kugel")
check(reply["ok"] and sphere is not None and abs(sphere.dimensions.x - 1.0) < 0.01, "radius setzt die Kugelgröße",
      json.dumps(reply)[:300])
reply = edit({"op": "object.create", "primitive": "cube", "name": "Gedreht", "rotation": [0, 0, 90]})
turned = bpy.data.objects.get("Gedreht")
check(reply["ok"] and turned is not None and abs(turned.rotation_euler.z - 1.5708) < 0.001,
      "rotation wirkt wie rotationDegrees", json.dumps(reply)[:300])
reply = edit({"op": "object.create", "primitive ": "cone", "name ": "Kegel_Leer", "location ": [0, -3, 1]},
             {"op": "object.parent", "child": "Kegel_Leer", "parent": "Kugel"})
cone = bpy.data.objects.get("Kegel_Leer")
check(reply["ok"] and cone is not None and abs(cone.location.y + 3) < 0.001 and cone.parent is not None,
      "Schlüssel mit Leerzeichen und child als Ziel werden gelesen", json.dumps(reply)[:300])
reply = edit({"op": "object.create", "primitive": "cube", "name": "Platte", "dimensions": [2, 1, 0.1], "location": [0, 6, 0.05]})
plate = bpy.data.objects.get("Platte")
bpy.context.view_layer.update()
check(reply["ok"] and plate is not None and tuple(round(v, 3) for v in plate.scale) == (1.0, 1.0, 1.0)
      and tuple(round(v, 3) for v in plate.dimensions) == (2.0, 1.0, 0.1), "dimensions ins Netz, Skalierung bleibt 1",
      f"scale={tuple(plate.scale) if plate else None} dimensions={tuple(plate.dimensions) if plate else None}")
reply = edit({"op": "camera.create", "name": "Blickkamera", "location": [6, -6, 4], "lookAt": "Kugel", "setAsActive": False},
             {"op": "light.create", "lightType": "sun", "name": "Prüfsonne", "location": [0, 0, 8], "lookAt": "Kugel"})
check(reply["ok"] and bpy.data.objects.get("Blickkamera") is not None, "lookAt mit Objektnamen bei camera.create und light.create",
      json.dumps(reply)[:300])
reply = edit({"op": "object.duplicate", "name": "Kugel", "newName": "Kugel_Kopie", "location": [5, 0, 0.5]})
check(reply["ok"] and bpy.data.objects.get("Kugel_Kopie") is not None, "object.duplicate mit newName",
      json.dumps(reply)[:300])
reply = edit({"op": "project.import", "importPath": "Import/Blender/SM_Kiste.fbx", "location": [0, 4, 0]})
check(reply["ok"] and reply["result"]["results"][0]["result"]["objectCount"] >= 1, "project.import einer FBX",
      json.dumps(reply)[:300])
reply = edit({"op": "project.import", "importPath": "C:/Windows/win.ini"})
check(not reply["ok"], "project.import außerhalb des Projekts abgelehnt")
copy_target = scene_ops._workspace_project_file("Szene_Kopie.blend", str(WORKSPACE))
check(Path(copy_target) == WORKSPACE / "Szene_Kopie.blend", "relativer projectFile gilt im Projektordner", copy_target)
reply = edit({"op": "project.saveAs", "projectFile": "Kopien/Szene_Kopie.blend"})
check(reply["ok"] and (WORKSPACE / "Kopien" / "Szene_Kopie.blend").is_file()
      and Path(bpy.data.filepath) == blend, "saveAs einer benannten Szene speichert eine Kopie", json.dumps(reply)[:300])
read = scene_ops.handle("scene.read", {"include": ["mesh", "materials"], "objectNames": ["SM_Kiste"]}, "", OPS_CONTEXT)
mesh = read["result"]["objects"][0].get("mesh", {}) if read["ok"] else {}
material = next((item for item in read["result"].get("materials", []) if item["name"] == "M_Kiste"), {}) if read["ok"] else {}
check(read["ok"] and mesh.get("triangles") == 12 and mesh.get("uvMaps"), "scene.read include mesh", json.dumps(mesh))
check("nodeTypes" in material and "BSDF_PRINCIPLED" in material["nodeTypes"], "scene.read Materialknoten",
      json.dumps(material)[:300])
review_target = WORKSPACE / "Captures" / "Blender" / "review-test.png"
shot = scene_ops.handle("view.capture", {"view": "review", "reviewMode": "wire", "objects": ["SM_Kiste"],
                                          "targetImage": str(review_target), "width": 256}, "", OPS_CONTEXT)
check(shot["ok"] and review_target.is_file() and shot["result"]["view"] == "review", "view.capture review",
      json.dumps(shot)[:300])
render_target = WORKSPACE / "Captures" / "Blender" / "render-test.png"
for obj in [item for item in bpy.data.objects if item.type == "CAMERA"]:
    bpy.data.objects.remove(obj, do_unlink=True)
shot = scene_ops.handle("view.capture", {"view": "render", "engine": "workbench", "width": 320, "height": 240,
                                          "targetImage": str(render_target)}, "", OPS_CONTEXT)
check(shot["ok"] and render_target.is_file(), "view.capture render ohne Kamera", json.dumps(shot)[:300])
reading = scene_ops.handle("custom.python", {"code": "import bpy\nresult = {'n': len(bpy.data.objects)}"}, "", OPS_CONTEXT)
check(reading["ok"] and reading["result"]["changedScene"] is False, "lesendes custom.run gilt nicht als Änderung",
      json.dumps(reading)[:300])
writing = scene_ops.handle("custom.python", {"code": "import bpy\nbpy.data.objects['Kugel'].location.x += 0.5\nresult = 1"},
                           "", OPS_CONTEXT)
check(writing["ok"] and writing["result"]["changedScene"] is True, "änderndes custom.run gilt als Änderung",
      json.dumps(writing)[:300])
skill_reply = scene_ops.handle("skill.describe", {"skill": "asset-qa", "script": "qa_check"}, "", OPS_CONTEXT)
check(skill_reply["ok"] and skill_reply["result"]["script"] == "qa_check", "skill.* über scene_ops.handle",
      json.dumps(skill_reply)[:300])

leftovers = list((RUNTIME).rglob("__pycache__"))
check(not leftovers, "kein __pycache__ im Laufzeitordner", ", ".join(map(str, leftovers[:3])))

print(f"\nSkill-Selbsttest: {checks} Prüfungen, {len(failures)} fehlerhaft.")
for failure in failures:
    print("  - " + failure)
sys.exit(1 if failures else 0)
