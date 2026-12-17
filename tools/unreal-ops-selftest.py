# SPDX-License-Identifier: MIT
"""Selbsttest der Python-Laufzeit ohne laufende Unreal Engine.

Die Laufzeit importiert `unreal`; für reine Logikprüfungen genügt ein Platzhaltermodul, das
nur die Namen liefert, welche die geprüften Funktionen beim Aufruf berühren. Geprüft wird die
nachhaltige Logik: Pfadprüfung, Umrechnungen, Optionsübernahme, Fehlercodes, Vorgangsquittung
und das Schreiben von Konfigurationswerten.

    python tools/unreal-ops-selftest.py

Ohne Python-Interpreter meldet der zugehörige C+-Test einen begründeten Sprung.
"""

import json
import os
import sys
import tempfile
import types


RUNTIME = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
                       "extensions", "unreal", "runtime")


class UnrealStub(types.ModuleType):
    """Mindestausstattung des unreal-Moduls für Logiktests ohne Engine."""

    def __init__(self):
        super().__init__("unreal")
        self._content = os.path.join(tempfile.gettempdir(), "missum-selftest-content")

    class _Paths:
        @staticmethod
        def project_content_dir():
            return os.path.join(tempfile.gettempdir(), "missum-selftest-content")

        @staticmethod
        def project_saved_dir():
            return os.path.join(tempfile.gettempdir(), "missum-selftest-saved")

        @staticmethod
        def project_config_dir():
            return os.path.join(tempfile.gettempdir(), "missum-selftest-config")

        @staticmethod
        def project_dir():
            return os.path.join(tempfile.gettempdir(), "missum-selftest-project")

    Paths = _Paths

    class Vector:
        def __init__(self, x=0.0, y=0.0, z=0.0):
            self.x, self.y, self.z = float(x), float(y), float(z)

    class Rotator:
        def __init__(self, pitch=0.0, yaw=0.0, roll=0.0):
            self.pitch, self.yaw, self.roll = float(pitch), float(yaw), float(roll)

    class LinearColor:
        def __init__(self, r=0.0, g=0.0, b=0.0, a=1.0):
            self.r, self.g, self.b, self.a = float(r), float(g), float(b), float(a)

    class Blueprint:
        pass

    class StaticMesh:
        pass

    class Texture2D:
        pass

    class CameraActor:
        pass

    class StaticMeshActor:
        pass

    class StaticMeshComponent:
        pass

    class PrimitiveComponent:
        pass

    class ActorComponent:
        pass

    class MaterialInterface:
        pass

    class Material:
        pass

    class MaterialInstanceConstant:
        pass

    class MaterialProperty:
        MP_BASE_COLOR = "MP_BASE_COLOR"
        MP_METALLIC = "MP_METALLIC"
        MP_ROUGHNESS = "MP_ROUGHNESS"
        MP_EMISSIVE_COLOR = "MP_EMISSIVE_COLOR"

    # Der Projektinhalt des Selbsttests: Paketpfad -> Klasse.
    SELFTEST_ASSETS = {
        "/Game/Test/M_Rot": "Material", "/Game/A": "StaticMesh", "/Game/B": "Material",
        "/Game/Wald/Meshes/SM_Eiche": "StaticMesh", "/Game/Wald/Meshes/SM_Fels": "StaticMesh",
        "/Game/Stadt/SM_Fels": "StaticMesh", "/Game/Wald/BP_Tor": "Blueprint", "/Game/Wald/Tor": "Texture2D",
        "/Game/Wald/BP_Tor2": "Blueprint",
    }

    class EditorAssetLibrary:
        @staticmethod
        def does_asset_exist(path):
            return path in UnrealStub.SELFTEST_ASSETS

        @staticmethod
        def save_asset(path):
            return True

    class AssetRegistryHelpers:
        @staticmethod
        def get_asset_registry():
            class _Data:
                def __init__(self, path, kind):
                    self.package_name, self.asset_name = path, path.rpartition("/")[2]
                    self.asset_class_path = types.SimpleNamespace(asset_name=kind)

            class _Registry:
                @staticmethod
                def get_assets_by_path(folder, recursive):
                    return [_Data(path, kind) for path, kind in UnrealStub.SELFTEST_ASSETS.items()]
            return _Registry()


    class AssetToolsHelpers:
        @staticmethod
        def get_asset_tools():
            return object()

    class AssetImportTask:
        pass

    class MaterialEditingLibrary:
        @staticmethod
        def get_scalar_parameter_names(material):
            return []

        @staticmethod
        def get_vector_parameter_names(material):
            return []

        @staticmethod
        def get_texture_parameter_names(material):
            return []

        @staticmethod
        def get_static_switch_parameter_names(material):
            return []

        @staticmethod
        def get_material_expressions(material):
            return []

        @staticmethod
        def get_num_material_expressions(material):
            return 0

    class BlueprintEditorLibrary:
        @staticmethod
        def list_member_variable_names(blueprint):
            return ["/Script/Engine.Actor.Tags", "/Script/Engine.Actor.Label", "MissionActive"]

        @staticmethod
        def list_graph_names(blueprint):
            return ["EventGraph", "BeginMission"]

        @staticmethod
        def get_blueprint_parent_class(blueprint):
            return None

    class SystemLibrary:
        @staticmethod
        def get_engine_version():
            return "5.8.4-selftest"

    @staticmethod
    def get_editor_subsystem(value):
        return None

    @staticmethod
    def load_asset(path):
        return None

    @staticmethod
    def find_object(outer, path):
        return None


def _install_stub():
    stub = UnrealStub()
    sys.modules["unreal"] = stub
    sys.path.insert(0, RUNTIME)


_failures = []
_checks = 0


def check(condition, label):
    global _checks
    _checks += 1
    if not condition:
        _failures.append(label)
        print(f"FEHLEND: {label}")
    else:
        print(f"ok       {label}")


def main():
    if not os.path.isdir(RUNTIME):
        print(f"Laufzeitverzeichnis fehlt: {RUNTIME}")
        return 2
    _install_stub()
    import unreal_ops as ops
    import unreal_materials as materials
    import unreal_capture as capture
    import unreal_light as light
    import unreal_blueprint as blueprints
    print(f"Laufzeitmodule geladen; Register enthält {len(ops.OPERATIONS)} Kommandos.")

    # Pfadprüfung
    check(ops.valid_asset_path("/Game/Maps/Main"), "gf /Game/-Pfad angenommen")
    check(not ops.valid_asset_path("/Game/../Secret"), "Pfad mit Punkt-Punkt-Doppelpunkt abgelehnt")
    check(not ops.valid_asset_path("/Script/Engine.World"), "Fremder Mount abgelehnt")
    check(not ops.valid_asset_path("/Game/Back\\slash"), "Rückstrich abgelehnt")
    # Assetangaben: so, wie Modelle sie schreiben. Abgelehnt wird nur, was es nicht gibt oder hinausführt.
    def refused(value, **options):
        try:
            ops.resolve_asset_path(value, **options)
        except ops.OpsError as error:
            return error
        return None
    missing = refused("OhneSchraegstrich")
    check(missing is not None and missing.code == "unreal.asset_missing", "unbekannter Name meldet unreal.asset_missing")
    for written in ("/Game/Wald/Meshes/SM_Eiche", "/Game/Wald/Meshes/SM_Eiche.SM_Eiche", "Game/Wald/Meshes/SM_Eiche",
                    "Content/Wald/Meshes/SM_Eiche.uasset", "StaticMesh'/Game/Wald/Meshes/SM_Eiche.SM_Eiche'",
                    "C:\\Projekt\\Content\\Wald\\Meshes\\SM_Eiche.uasset", "SM_Eiche", "sm_eiche",
                    "/Game/Falsch/SM_Eiche"):
        check(ops.resolve_asset_path(written) == "/Game/Wald/Meshes/SM_Eiche", f"Assetangabe {written} aufgelöst")
    twice = refused("SM_Fels")
    check(twice is not None and twice.code == "unreal.asset_ambiguous" and "/Game/Stadt/SM_Fels" in str(twice),
          "gleicher Name in zwei Ordnern nennt beide Pfade")
    guess = refused("/Game/Nirgendwo/SM_Fels")
    check(guess is not None and guess.code == "unreal.asset_ambiguous", "falscher Ordner bei doppeltem Namen rät nicht")
    check(ops.resolve_asset_path("Stadt/SM_Fels") == "/Game/Stadt/SM_Fels", "der genannte Ordner entscheidet")
    near = refused("SM_Eich")
    check(near is not None and "/Game/Wald/Meshes/SM_Eiche" in str(near), "Tippfehler nennt den ähnlichen Namen")
    check(refused("/Game/../Secret") is not None and refused("/Game/../Secret").code == "unreal.invalid_asset",
          "Pfad mit .. wird abgelehnt")
    check(ops.resolve_asset_path("BP_Tor", prefer=ops.PLACEABLE_ASSET_CLASSES) == "/Game/Wald/BP_Tor", "bloßer Blueprint-Name")

    # Ordnerumrechnung und Aufteilung
    check(ops.map_folder_for("") == "/Game/Maps", "leerer Kartenordner wird /Game/Maps")
    check(ops.map_folder_for("City/Grid") == "/Game/City/Grid", "relativer Ordner wird unter /Game/ gesetzt")
    try:
        ops.map_folder_for("/Game/../Windows")
        check(False, "Ordner mit Punkt-Punkt-Doppelpunkt wirft")
    except ops.OpsError:
        check(True, "Ordner mit Punkt-Punkt-Doppelpunkt wirft")
    folder, name = ops.split_asset_path("/Game/Maps/Main")
    check((folder, name) == ("/Game/Maps", "Main"), "Assetpfad in Ordner und Name getrennt")

    # Dateipfadumrechnung
    check(ops.package_file("/Game/Maps/Main").endswith(os.path.join("Maps", "Main.umap")),
          "Kartenpfad auf Platte richtig berechnet")
    check(ops.package_file("/Game/A/B", ".uasset").endswith(os.path.join("A", "B.uasset")),
          "Assetpfad mit eigener Endung berechnet")
    try:
        ops.package_file("/Script/Engine.World")
        check(False, "Nur /Game/-Pfade lassen sich umrechnen")
    except ops.OpsError:
        check(True, "Nur /Game/-Pfade lassen sich umrechnen")

    # Umrechnungen
    vector = ops.vector_dict(ops.unreal.Vector(1, 2, 3))
    check(vector == {"x": 1.0, "y": 2.0, "z": 3.0}, "Vektor in Wörterbuch umgerechnet")
    rotation = ops.rotation_dict(ops.unreal.Rotator(10, 20, 30))
    check(rotation == {"pitch": 10.0, "yaw": 20.0, "roll": 30.0}, "Dreher in Wörterbuch umgerechnet")
    angles = ops.angles_from({"rotation": {"pitch": 5, "yaw": 90}}, "rotation")
    check(angles == (5.0, 90.0, 0.0), "Winkel aus pitch, yaw, roll gelesen")
    position = ops.vector_from({"position": {"x": 1, "y": 2}}, "position")
    check(position == (1.0, 2.0, 0.0), "Position mit fehlender Achse auf null ergänzt")

    # Importgrenzen
    check(".fbx" in ops.IMPORT_EXTENSIONS and ".glb" in ops.IMPORT_EXTENSIONS,
          "unterstützte Importformate erfasst")
    try:
        ops.handle("asset.import", {"filePath": "/tmp/keine-datei.fbx", "operationId": "x1"},
                   {"workspace": tempfile.gettempdir(), "ledger": {}})
        check(False, "fehlende Importdatei gemeldet")
    except ops.OpsError as error:
        check(error.code in ("unreal.import_file_missing", "unreal.content_directory_unknown"),
              f"fehlende Importdatei gemeldet ({error.code})")

    # Zuordnung, Änderungen und Vorgangsquittung
    check(ops.is_mutating("blueprint.read") is False, "Lesender Blueprintbefehl gilt als Änderungsfrei")
    check(ops.is_mutating("blueprint.create") is True, "Schreibender Blueprintbefehl gilt als Änderung")
    check(ops.is_mutating("level.list") is False, "Kartenliste ist änderungsfrei")
    check(ops.is_mutating("material.edit") is True, "Materialbearbeitung ist eine Änderung")
    try:
        ops.handle("level.create", {"levelName": "OhneKennung"}, {"ledger": {}})
        check(False, "Änderung ohne Vorgangskennung abgelehnt")
    except ops.OpsError as error:
        check(error.code == "unreal.operation_id_required", "Änderung ohne Vorgangskennung abgelehnt")
    try:
        ops.handle("gibt.es.nicht", {}, {"ledger": {}})
        check(False, "unbekanntes Kommando abgelehnt")
    except ops.OpsError as error:
        check(error.code == "unreal.command_unknown", "unbekanntes Kommando abgelehnt")

    def dummy(arguments, context):
        return {"echo": ops.text(arguments, "wert")}

    ops.operation("blueprint.selftestecho", "Platzhalter für den Selbsttest.")(dummy)
    context = {"ledger": {}}
    first = ops.handle("blueprint.selftestecho", {"wert": "a", "operationId": "op-1"}, context)
    again = ops.handle("blueprint.selftestecho", {"wert": "a", "operationId": "op-1"}, context)
    check(first == again == {"echo": "a"}, "Wiederholung derselben Kennung liefert dieselbe Antwort")
    try:
        ops.handle("blueprint.selftestecho", {"wert": "b", "operationId": "op-1"}, context)
        check(False, "Kennung mit anderen Argumenten abgelehnt")
    except ops.OpsError as error:
        check(error.code == "unreal.operation_conflict", "Kennung mit anderen Argumenten abgelehnt")

    # Konfigurationsschreiben
    with tempfile.TemporaryDirectory() as directory:
        config = os.path.join(directory, "DefaultEngine.ini")
        with open(config, "w", encoding="utf-8") as stream:
            stream.write("[/Script/EngineSettings.GameMapsSettings]\n"
                         "EditorStartupMap=/Game/Old.Old\n"
                         "[/Script/Other]\nX=1\n")
        verified = ops.write_ini_values(config, "/Script/EngineSettings.GameMapsSettings",
                                        {"EditorStartupMap": "/Game/New.New",
                                         "GameMode": "/Game/BP.X_C"})
        content = open(config, encoding="utf-8").read()
        check(verified, "Konfigurationswerte rückgelesen und bestätigt")
        check("EditorStartupMap=/Game/New.New" in content and "GameMode=/Game/BP.X_C" in content,
              "neue Werte im Abschnitt gesetzt")
        check("[/Script/Other]" in content and "X=1" in content,
              "andere Abschnitte blieben erhalten")
        check(content.count("EditorStartupMap=") == 1, "Schlüssel nicht doppelt geschrieben")

    # Weichreferenzen und Materialfelder
    class SoftPath:
        def __init__(self, value):
            self.asset_path = value

    check(ops.soft_path_text(SoftPath("/Game/Materials/M_X")) == "/Game/Materials/M_X",
          "Weichreferenz als Assetkennung gelesen")
    check(ops.soft_path_text(None) == "", "leere Referenz ergibt leere Kennung")
    check(ops.soft_path_text("x") == "x", "einfache Zeichenkette durchgereicht")

    # Blueprintzusammenfassung filtert geerbte Eigenschaften
    class FakeBlueprint:
        def get_editor_property(self, name):
            raise RuntimeError(name)

        def get_class(self):
            raise RuntimeError("class")

    summary = ops.blueprint_summary(FakeBlueprint())
    check(summary["variableNames"] == ["MissionActive"], "nur eigene Variablen gemeldet")
    check(summary["inheritedVariableCount"] == 2, "geerbte Variablen gezählt, nicht gelistet")

    # Materialzielfenster
    try:
        materials.material_property("gibtNicht")
        check(False, "unbekanntes Materialziel wirft")
    except ops.OpsError as error:
        check(error.code == "unreal.material_property_unknown", "unbekanntes Materialziel wirft")
    check(materials.material_property("baseColor") == "MP_BASE_COLOR", "Materialziel zugeordnet")

    # Vorlagen und Weiterleitungen
    check(set(blueprints.TEMPLATES) == {"gameMode", "playerCharacter", "npc", "questObjective",
                                       "questComponent"}, "fünf Baupläne vorhanden")
    missing = [command for command in blueprints.SUB_OPERATIONS if command not in ops.OPERATIONS]
    check(not missing, f"alle Blueprint-Unterbefehle registriert (fehlen: {missing})")
    registered = sorted(ops.OPERATIONS)
    print("registrierte Kommandos: " + ", ".join(registered))
    for expected in ("status", "view.capture", "level.create", "asset.import", "material.assign",
                     "actor.verify", "camera.frame", "light.create", "sky.read", "class.search",
                     "blueprint.pin.connect", "blueprint.selftestecho"):
        check(expected in ops.OPERATIONS, f"Kommando {expected} ist registriert")

    # Ordner: "/Game" ist der Inhaltsstamm, nicht "/Game/Game" (asset.list blieb im E2E-Lauf leer)
    check(ops.map_folder_for("/Game") == "/Game" and ops.map_folder_for("Game") == "/Game"
          and ops.map_folder_for("/Game/") == "/Game", "Inhaltsstamm /Game bleibt /Game")
    check(ops.map_folder_for("Game/Maps") == "/Game/Maps" and ops.map_folder_for("Maps") == "/Game/Maps"
          and ops.map_folder_for("/Game/Test/") == "/Game/Test", "Unterordner unter /Game")

    check(ops.require_asset_path({"materialPath": "/Game/Test/M_Rot"}) == "/Game/Test/M_Rot"
          and ops.require_asset_path({"assetPath": "/Game/A", "materialPath": "/Game/B"}) == "/Game/A",
          "materialPath gilt als assetPath, assetPath hat Vorrang")

    class _TopLevel:
        package_name, asset_name = "/Script/Engine", "World"
    check(ops.top_level_path(_TopLevel()) == "/Script/Engine.World", "Klassenpfad aus TopLevelAssetPath")

    # Lichtwerte lesbar: Farben als Kanäle mit #RRGGBB, Wahrheitswerte bleiben Wahrheitswerte
    class _FakeColor:
        r, g, b, a = 255, 136, 0, 255
    saved_color = getattr(light.unreal, "Color", None)
    light.unreal.Color = _FakeColor
    try:
        shown = light.photometric_value(_FakeColor())
    finally:
        if saved_color is None:
            del light.unreal.Color
        else:
            light.unreal.Color = saved_color
    check(isinstance(shown, dict) and shown.get("hex") == "#FF8800", f"Lichtfarbe lesbar ({shown})")
    check(light.photometric_value(True) is True and light.photometric_value(3) == 3.0, "Licht: bool und Zahl")

    # Sonnenstand: Mittag hoch im Süden, Nachmittag tief im Westen, Mitternacht unter dem Horizont
    noon, noon_azimuth = light.sun_position_from_time(12.0)
    afternoon, afternoon_azimuth = light.sun_position_from_time(16.5)
    morning, morning_azimuth = light.sun_position_from_time(8.0)
    midnight, _ = light.sun_position_from_time(0.0)
    check(40.0 < noon < 60.0 and abs(noon_azimuth - 180.0) < 1.0, f"Sonne mittags im Süden ({noon:.1f}°, {noon_azimuth:.0f}°)")
    check(10.0 < afternoon < noon and 200.0 < afternoon_azimuth < 300.0,
          f"Sonne 16:30 tiefer im Westen ({afternoon:.1f}°, {afternoon_azimuth:.0f}°)")
    check(0.0 < morning < noon and 60.0 < morning_azimuth < 180.0,
          f"Sonne 8 Uhr im Osten ({morning:.1f}°, {morning_azimuth:.0f}°)")
    check(midnight < 0.0, f"Mitternacht unter dem Horizont ({midnight:.1f}°)")

    _check_views_and_python()
    _check_graph_and_toolsets(ops)

    print(f"\nSelbsttest: {_checks} Prüfungen, {len(_failures)} fehlerhaft.")
    if _failures:
        for failure in _failures:
            print(f"  - {failure}")
        return 1
    return 0


def _check_views_and_python():
    """Blickwinkel (unreal_views) und die Sperre des Editor-Pythons ohne Engine."""
    import math
    import unreal_assets  # noqa: F401  (lädt und registriert)
    import unreal_scene  # noqa: F401
    import unreal_python as python
    import unreal_views as views
    import unreal_ops as ops

    for command in ("asset.overview", "asset.search", "asset.preview", "actor.place", "actor.scatter", "actor.set",
                    "camera.view", "camera.frame", "level.read"):
        check(command in ops.OPERATIONS, f"Kommando {command} ist registriert")
    check(not any(ops.is_mutating(command) for command in ("camera.view", "asset.search", "asset.overview",
                                                           "asset.preview", "level.read"))
          and ops.is_mutating("actor.scatter") and ops.is_mutating("actor.place"),
          "Ansehen und Suchen gelten als lesend, Setzen und Streuen als Änderung")

    def close(left, right, tolerance=0.5):
        return all(abs(a - b) <= tolerance for a, b in zip(left, right))

    forward, right, up = views.view_basis(0.0, 0.0)
    check(close(forward, (1, 0, 0), 1e-6) and close(right, (0, 1, 0), 1e-6) and close(up, (0, 0, 1), 1e-6),
          "Blick nach +X: rechts ist +Y, oben ist +Z")
    forward, right, up = views.view_basis(-89.0, 0.0)
    check(up[0] > 0.99 and right[1] > 0.99, "Draufsicht: Bildoben ist +X, rechts ist +Y")

    # Ein flacher Boden (20 m × 20 m) und ein hoher Turm füllen das Bild, statt klein in der Mitte zu stehen.
    def fills(minimum, maximum, pitch, yaw, fov=90.0, aspect=1.4):
        distance = views.fit_distance(minimum, maximum, pitch, yaw, fov, aspect, margin=1.0)
        forward, right, up = views.view_basis(pitch, yaw)
        center = [(low + high) / 2.0 for low, high in zip(minimum, maximum)]
        eye = [center[i] - forward[i] * distance for i in range(3)]
        tan_h = math.tan(math.radians(fov) / 2.0)
        widest = 0.0
        for x in (minimum[0], maximum[0]):
            for y in (minimum[1], maximum[1]):
                for z in (minimum[2], maximum[2]):
                    offset = [x - eye[0], y - eye[1], z - eye[2]]
                    depth = sum(offset[i] * forward[i] for i in range(3))
                    if depth <= 0:
                        return 9.0
                    widest = max(widest,
                                 abs(sum(offset[i] * right[i] for i in range(3))) / (depth * tan_h),
                                 abs(sum(offset[i] * up[i] for i in range(3))) / (depth * tan_h / aspect))
        return widest
    for name, low, high, pitch, yaw in (("Boden schräg", (-1000, -1000, 0), (1000, 1000, 10), -30, 225),
                                        ("Turm von vorn", (-100, -100, 0), (100, 100, 2000), 0, 180),
                                        ("Würfel von oben", (0, 0, 0), (200, 200, 200), -89, 0)):
        share = fills(low, high, pitch, yaw)
        check(0.97 <= share <= 1.001, f"Einpassung {name}: Ziel füllt das Bild ({share:.3f})")

    # Den Viewport bewegen wie von Hand
    position, rotation = views.relative_pose((0, 0, 100), (0, 0, 0), move=(300, 0, 0))[:2]
    check(close(position, (300, 0, 100)) and close(rotation[:2], (0, 0)), "vorwärts gehen folgt der Blickrichtung")
    position, rotation = views.relative_pose((0, 0, 100), (0, 90, 0), move=(0, 200, 50))[:2]
    check(close(position, (-200, 0, 150)), "rechts ist bei Blick nach +Y die Richtung -X; hoch ist +Z")
    position, rotation = views.relative_pose((0, 0, 100), (0, 0, 0), turn=(90, -10))[:2]
    check(close(position, (0, 0, 100)) and close(rotation[:2], (-10, 90)), "umsehen dreht, ohne den Standort zu ändern")
    position, rotation = views.relative_pose((-500, 0, 100), (0, 0, 0), orbit=(90, 0), pivot=(0, 0, 100))[:2]
    check(close(position, (0, -500, 100), 1.0) and abs(rotation[1] - 90) < 0.5, "kreisen hält Abstand und Blick zum Ziel")

    # Vorgaben und eigene Ansichten
    check([item["name"] for item in views.expand_views("around")] == ["front", "right", "back", "left"]
          or len(views.expand_views("around")) == 4, "around ergibt vier Seiten")
    check(len(views.expand_views(["top", {"position": [0, 0, 500], "lookAt": [0, 0, 0]}, {"move": 300}])) == 3,
          "Vorgabe, Pose und relative Ansicht in einer Liste")
    check(views.expand_views(None)[0]["kind"] == "current", "ohne views gilt der aktuelle Viewport")
    try:
        views.expand_views("gibtsnicht")
        check(False, "unbekannte Vorgabe wirft")
    except ops.OpsError as error:
        check("around" in str(error), "unbekannte Vorgabe nennt die Auswahl")
    try:
        views.expand_views(["around6", "around"])
        check(False, "zu viele Ansichten werfen")
    except ops.OpsError:
        check(True, "zu viele Ansichten werfen")

    # Editor-Python: gesperrt ist, was der Code tut, nicht welche Wörter in ihm stehen.
    check(python.blocked_uses('# subprocess wäre falsch\ntext = "ctypes"\nimport os\nos.path.join("a", "b")') == [],
          "Wörter in Kommentar und Text sind erlaubt")
    check(python.blocked_uses("import subprocess as s") == ["subprocess"], "Import von subprocess gesperrt")
    check(python.blocked_uses("import os\nos.remove('x')") == ["os.remove"], "os.remove gesperrt")
    check(python.blocked_uses("from shutil import rmtree") == ["shutil.rmtree"], "from shutil import rmtree gesperrt")
    check(python.blocked_uses("__import__('ctypes')") == ["ctypes"], "__import__ gesperrt")
    check(python.blocked_uses("import shutil\nshutil.copy('a', 'b')\nopen('x', 'w').write('1')") == [],
          "Dateien schreiben und kopieren ist erlaubt")

    # Eine Liste von Synonymen findet, was eines der Wörter trifft, statt mit null Treffern zu enden.
    both, _, info = unreal_assets.search({"query": "eiche fels"})
    check(info["loosened"] and {hit[1] for hit in both} == {"SM_Eiche", "SM_Fels"},
          "Suche ohne gemeinsamen Treffer fällt auf einzelne Wörter zurück")
    strict, _, info = unreal_assets.search({"query": "wald fels"})
    check(not info["loosened"] and [hit[2] for hit in strict] == ["/Game/Wald/Meshes/SM_Fels"],
          "Suche mit gemeinsamem Treffer bleibt streng")

    # Was selbst auf dem Boden steht, trägt nichts: Bäume und Masten sind kein Boden, Felsen und Flächen schon.
    class Extent:
        def __init__(self, x, y, z):
            self.x, self.y, self.z = x, y, z

    class Thing:
        def __init__(self, label, extent, class_name="StaticMeshActor"):
            self.label, self.extent, self.class_name = label, Extent(*extent), class_name

        def get_name(self):
            return self.label

        def get_actor_label(self):
            return self.label

        def get_path_name(self):
            return "/Game/Map." + self.label

        def get_class(self):
            return type("C", (), {"get_name": lambda _self, name=self.class_name: name})()

        def get_component_by_class(self, _kind):
            return None

        def get_actor_bounds(self, _colliding):
            return Extent(0, 0, 0), self.extent

    check(views.stands_on_ground(Thing("Baum_007", (900, 900, 1100))), "ein Baum gilt nicht als Boden")
    check(views.stands_on_ground(Thing("Mast", (20, 20, 400))), "ein schlanker Mast gilt nicht als Boden")
    check(not views.stands_on_ground(Thing("Fels_Mitte", (550, 480, 150))), "ein Felsen trägt")
    check(not views.stands_on_ground(Thing("Floor", (4000, 4000, 200))), "eine Bodenplatte trägt")
    check(not views.stands_on_ground(Thing("Berg", (500, 500, 5000), "Landscape")), "Gelände trägt immer")

    # Ansichten von außen weichen aus, wenn etwas die Sicht verdeckt, und sagen es.
    aim = {"center": (0.0, 0.0, 100.0), "radius": 300.0, "minimum": (-200.0, -200.0, 0.0),
           "maximum": (200.0, 200.0, 200.0), "actors": [object()]}
    original = views.sight_blockers
    try:
        views.sight_blockers = lambda _world, position, _aim: {"Baum_001": 3} if position[0] > 0 else {}
        yaw, pitch, note = views.clear_orbit(None, aim, 180.0, -30.0,
                                             lambda yaw, pitch: views.orbit_pose(aim["center"], 300.0, yaw, pitch)[0])
        check((yaw, pitch) != (180.0, -30.0) and "Baum_001" in note and "ausgewichen" in note,
              "verdeckte Ansicht weicht aus und nennt den Grund")
        views.sight_blockers = lambda _world, _position, _aim: {}
        check(views.clear_orbit(None, aim, 180.0, -30.0, lambda yaw, pitch: (0, 0, 0)) == (180.0, -30.0, ""),
              "freie Ansicht bleibt, wie sie verlangt wurde")
        views.sight_blockers = lambda _world, _position, _aim: {"Wand": 5}
        check(views.clear_orbit(None, aim, 0.0, -30.0, lambda yaw, pitch: (0, 0, 0))[2].startswith("Sicht teilweise"),
              "ohne freie Richtung bleibt die Ansicht und meldet die Verdeckung")
    finally:
        views.sight_blockers = original
    poses = views.build_poses(None, views.expand_views(["iso"]), dict(aim, kind="actors", description="Ziel",
                                                                     actorCount=1, actors=[]))
    check(poses[0]["fieldOfView"] == views.ORBIT_FOV, "Ansichten von außen nutzen das engere Blickfeld")


def _check_graph_and_toolsets(ops):
    """Knoten/Pins (unreal_graph) und die Brücke zu Epics Toolsets (unreal_toolsets) ohne Engine."""
    import unreal_graph as graphs
    import unreal_toolsets as toolsets

    # Pinwerte im Format des Blueprint-Editors
    check(graphs.pin_value_text(True) == "true", "Pinwert bool")
    check(graphs.pin_value_text(2.5) == "2.5", "Pinwert Zahl")
    check(graphs.pin_value_text({"x": 1, "y": 2, "z": 3}) == "1.000000,2.000000,3.000000", "Pinwert Vektor")
    check(graphs.pin_value_text({"r": 1, "g": 0.5, "b": 0}) == "(R=1.000000,G=0.500000,B=0.000000,A=1.000000)",
          "Pinwert Farbe aus r/g/b")
    check(graphs.pin_value_text("#FF0000").startswith("(R=1.000000,G=0.000000,B=0.000000"), "Pinwert Farbe aus #RRGGBB")
    check(graphs.pin_value_text("Hallo") == "Hallo", "Pinwert Text bleibt Text")
    xyz = ("x", "y", "z")
    check(graphs.axis_values("0,0,120", xyz) == [0.0, 0.0, 120.0], "Vektor aus \"0,0,120\"")
    check(graphs.axis_values("(X=1.5,Y=-2,Z=3e2)", xyz) == [1.5, -2.0, 300.0], "Vektor aus (X=..,Y=..,Z=..)")
    check(graphs.axis_values({"X": 1, "z": 2}, xyz) == [1.0, 0.0, 2.0], "Vektor aus Wörterbuch, Schlüssel groß oder klein")
    check(graphs.axis_values("(Pitch=-10,Yaw=90,Roll=0)", ("pitch", "yaw", "roll")) == [-10.0, 90.0, 0.0],
          "Drehung aus (Pitch=..,Yaw=..,Roll=..)")
    check(graphs.axis_values("Hallo", xyz) is None and graphs.axis_values("1,2", xyz) is None,
          "kein Vektor aus Text ohne drei Zahlen")
    check(graphs.EVENT_ALIASES[graphs._norm("Begin Play")] == "ReceiveBeginPlay", "Ereignisname ohne Receive-Präfix")
    check(all(path.startswith("/Script/Engine.") for path in graphs.FUNCTION_LIBRARIES),
          "Funktionsbibliotheken als feste Klassenpfade")
    try:
        graphs.pin_type("quaternion")
        check(False, "unbekannter Variablentyp wird abgelehnt")
    except ops.OpsError as error:
        check(error.code == "unreal.variable_type_unsupported", "unbekannter Variablentyp wird abgelehnt")

    # Schemas der Registry: verschachtelte Teile kommen als Python-Literal
    raw = {"type": "object", "properties": {
        "graph": {"type": "'object'", "title": "'/Script/Engine.EdGraph'",
                  "properties": "{'refPath': {'type': 'string'}}", "required": "['refPath']"},
        "type_id": {"type": "'string'"},
        "pins": {"type": "'array'", "items": "{'type': 'string'}"},
        "declaring_class": {"default": "None", "type": "'object'", "properties": "{'refPath': {'type': 'string'}}"},
        "note": {"type": "'string'"}},
        "required": ["graph", "type_id", "pins"]}
    cleaned = toolsets.clean(raw)
    check(cleaned["properties"]["graph"]["type"] == "object" and cleaned["properties"]["graph"]["required"] == ["refPath"],
          "Schemateile aus Python-Literalen werden echtes JSON")
    tool = {"name": "editor_toolset.toolsets.blueprint.BlueprintTools.create_node", "inputSchema": raw}
    signature = toolsets.signature(tool)
    check(signature.startswith("create_node(graph: Objektpfad(EdGraph), type_id: string, pins: Liste[string]"),
          f"kompakte Signatur ({signature})")
    filled = toolsets._fill_optional(tool, {"graph": "/Game/A.A:EventGraph", "type_id": "X", "pins": []})
    check(filled.get("note", "fehlt") is None and "declaring_class" not in filled,
          "optionale Parameter ohne Standardwert werden null, mit Standardwert ausgelassen")
    try:
        toolsets._fill_optional(tool, {"graph": "/Game/A.A:EventGraph"})
        check(False, "fehlende Pflichtparameter werden gemeldet")
    except ops.OpsError as error:
        check(error.code == "unreal.toolset_arguments_missing" and "pins: []" in error.message,
              "fehlende Pflichtparameter werden gemeldet, leere Listen benannt")
    check(toolsets.denial("editor_toolset.toolsets.programmatic.ProgrammaticToolset") is not None,
          "ProgrammaticToolset gesperrt")
    check(toolsets.denial("EditorToolset.EditorAppToolset", "CaptureViewport") is None, "CaptureViewport erlaubt")
    saved_registry, saved_schemas = toolsets.registry, toolsets.schemas
    toolsets.registry = lambda: object()
    toolsets.schemas = lambda refresh=False: [{"name": "EditorToolset.SceneTools"},
                                              {"name": "editor_toolset.toolsets.programmatic.ProgrammaticToolset"}]
    try:
        found = toolsets.availability()
    finally:
        toolsets.registry, toolsets.schemas = saved_registry, saved_schemas
    check(found["toolsets"] == ["SceneTools"] and "ProgrammaticToolset" in found["denied"],
          "gesperrte Toolsets stehen nur unter denied")
    class _Status:
        name = "BS_UP_TO_DATE"

        def __str__(self):
            return "<BlueprintStatus.BS_UP_TO_DATE: 3>"

    check(ops.enum_name(_Status()) == "BS_UP_TO_DATE" and ops.enum_name("fehlerfrei") == "fehlerfrei",
          "Kompilierstatus als Enum-Name")
    workspace = os.path.join(tempfile.gettempdir(), "Projekt")
    check(ops.capture_root({"workspace": workspace, "captureRoot": os.path.join(tempfile.gettempdir(), "alt")})
          == os.path.join(workspace, "Captures", "Unreal"), "Aufnahmen im Projektordner, nicht im temporären Ordner")
    check(toolsets.short_name("EditorToolset.LogsToolset") == "LogsToolset", "Kurzname eines Toolsets")
    check(toolsets.first_sentence("Erster Satz. Zweiter Satz.") == "Erster Satz.", "erster Satz der Beschreibung")
    check(not ops.is_mutating("toolset.list") and not ops.is_mutating("toolset.describe")
          and ops.is_mutating("toolset.call"), "nur toolset.call braucht eine Vorgangskennung")
    check(all(name in ops.OPERATIONS for name in ("toolset.list", "toolset.describe", "toolset.call", "blueprint.edit")),
          "Toolset-Kommandos registriert")

    # Ein fehlerhafter Tick-Handler hält die übrigen nicht auf
    calls = []
    saved = dict(ops.TICK_HANDLERS)
    ops.TICK_HANDLERS.clear()

    def broken(context):
        raise RuntimeError("kaputt")

    ops.TICK_HANDLERS["kaputt"] = broken
    ops.TICK_HANDLERS["gut"] = lambda context: calls.append(1)
    try:
        ops.tick({})
        check(False, "Tick meldet den Fehler weiter")
    except RuntimeError:
        check(calls == [1], "Tick ruft trotz Fehler alle Handler")
    finally:
        ops.TICK_HANDLERS.clear()
        ops.TICK_HANDLERS.update(saved)


if __name__ == "__main__":
    sys.exit(main())
