# SPDX-License-Identifier: MIT
"""Oberflächenmaterialien (PBR) aus Texturen, Bilddateien oder einem vorhandenen Material.

material.surface importiert Bilddateien mit den passenden Textureinstellungen (Farbe sRGB, Normal als
Normalmap, Rauheit/Metall/AO/ORM linear als Maske), baut daraus ein Material mit Kachelung oder
weltbezogenen UVs, Tönung, Normalstärke und optionaler Variation gegen sichtbare Kachelmuster und weist
es auf Wunsch Actors zu. Quelle kann auch ein vorhandenes Material sein, etwa eine Megascans-Oberfläche.
"""

import os

import unreal

import unreal_landscape as land
import unreal_ops as ops


DEFAULT_FOLDER = "/Game/MissumGenerated/Materials"
IMAGE_EXTENSIONS = (".png", ".jpg", ".jpeg", ".tga", ".exr", ".bmp", ".tif", ".tiff", ".hdr")
ALIASES = {
    "albedo": "albedo", "basecolor": "albedo", "base_color": "albedo", "color": "albedo", "diffuse": "albedo",
    "normal": "normal", "roughness": "roughness", "rough": "roughness", "metallic": "metallic", "metal": "metallic",
    "ao": "ao", "occlusion": "ao", "ambientocclusion": "ao", "orm": "orm", "arm": "orm",
}
LINEAR = ("roughness", "metallic", "ao", "orm")


def _safe(name):
    return "".join(char if char.isalnum() or char == "_" else "_" for char in str(name)) or "Surface"


def _import_image(path, folder, name, kind):
    if not os.path.isfile(path):
        raise ops.OpsError("unreal.file_missing", f"Bilddatei {path} gibt es nicht.")
    if not path.lower().endswith(IMAGE_EXTENSIONS):
        raise ops.OpsError("unreal.file_type", f"{os.path.basename(path)}: erlaubt sind {', '.join(IMAGE_EXTENSIONS)}.")
    task = unreal.AssetImportTask()
    task.set_editor_property("filename", path)
    task.set_editor_property("destination_path", folder)
    task.set_editor_property("destination_name", name)
    task.set_editor_property("automated", True)
    task.set_editor_property("replace_existing", True)
    task.set_editor_property("save", False)
    unreal.AssetToolsHelpers.get_asset_tools().import_asset_tasks([task])
    imported = [str(item) for item in (task.get_editor_property("imported_object_paths") or [])]
    texture = ops.load_asset(imported[0]) if imported else ops.load_asset(f"{folder}/{name}")
    if not isinstance(texture, unreal.Texture2D):
        raise ops.OpsError("unreal.import_failed", f"{os.path.basename(path)} wurde nicht als Textur importiert.")
    _configure(texture, kind)
    return texture


def _configure(texture, kind):
    """Textureinstellungen je Kanal: nur Farbe ist sRGB; Normalen und Masken würden sonst falsch gerechnet."""
    if kind == "normal":
        texture.set_editor_property("compression_settings", unreal.TextureCompressionSettings.TC_NORMALMAP)
        texture.set_editor_property("srgb", False)
    elif kind in LINEAR:
        texture.set_editor_property("compression_settings", unreal.TextureCompressionSettings.TC_MASKS)
        texture.set_editor_property("srgb", False)
    else:
        texture.set_editor_property("srgb", True)
    unreal.EditorAssetLibrary.save_loaded_asset(texture)


def _texture(value, folder, name, kind, imported):
    value = str(value or "").strip()
    if not value:
        return None
    if value.startswith("/"):
        if value.startswith("/Game") or value.startswith("/Engine") or value.count("/") >= 2 and not os.path.isabs(value):
            asset = ops.load_asset(ops.resolve_asset_path(value, prefer=("Texture2D",), what="Die Textur"))
            if isinstance(asset, unreal.Texture):
                return asset
    if os.path.isabs(value):
        texture = _import_image(value, folder, f"T_{name}_{kind}", kind)
        imported.append(texture.get_path_name().split(".")[0])
        return texture
    asset = ops.load_asset(ops.resolve_asset_path(value, prefer=("Texture2D",), what="Die Textur"))
    if not isinstance(asset, unreal.Texture):
        raise ops.OpsError("unreal.texture_unknown", f"{value} ist keine Textur.")
    return asset


def _color(value):
    if isinstance(value, str):
        text = value.lstrip("#")
        parts = [int(text[index:index + 2], 16) / 255.0 for index in (0, 2, 4)]
        return [((part + 0.055) / 1.055) ** 2.4 if part > 0.04045 else part / 12.92 for part in parts]
    return [float(part) for part in list(value)[:3]]


def _scalar_parameter(material, name, value, x, y):
    node = land._expression(material, "MaterialExpressionScalarParameter", x, y)
    node.set_editor_property("parameter_name", name)
    node.set_editor_property("default_value", float(value))
    return node


@ops.operation("material.surface", "Baut ein PBR-Material aus Texturen, Bilddateien oder einem vorhandenen Material.")
def op_material_surface(arguments, context):
    name = _safe(ops.text(arguments, "name") or "Surface")
    folder = (ops.text(arguments, "folder") or DEFAULT_FOLDER).rstrip("/")
    maps = {}
    for key, value in (arguments.get("maps") or {}).items():
        kind = ALIASES.get(str(key).lower().replace(" ", ""))
        if kind is None:
            raise ops.OpsError("unreal.surface_map_unknown",
                               f"maps.{key}: erlaubt albedo, normal, roughness, metallic, ao, orm (R=AO, G=Rauheit, B=Metall).")
        maps[kind] = value
    imported = []
    textures = {}
    source = ops.text(arguments, "from")
    if source:
        textures.update(land.texture_set(source))
    for kind, value in maps.items():
        texture = _texture(value, f"{folder}/Textures", name, kind, imported)
        if texture is not None:
            textures[kind] = texture
    if not textures and arguments.get("color") is None:
        raise ops.OpsError("unreal.surface_empty",
                           "Keine Quelle: maps {albedo, normal, roughness, …} (Projektpfade oder Bilddateien im Workspace), "
                           "from (vorhandenes Material, etwa eine Megascans-Oberfläche) oder color.")
    asset_path = f"{folder}/M_{name}"
    if unreal.EditorAssetLibrary.does_asset_exist(asset_path):
        if not ops.flag(arguments, "replace", True):
            raise ops.OpsError("unreal.asset_exists", f"{asset_path} existiert schon.")
        unreal.EditorAssetLibrary.delete_asset(asset_path)
    material = unreal.AssetToolsHelpers.get_asset_tools().create_asset(
        f"M_{name}", folder, unreal.Material, unreal.MaterialFactoryNew())
    if ops.flag(arguments, "twoSided", False):
        material.set_editor_property("two_sided", True)
    edit = unreal.MaterialEditingLibrary
    # UVs: Kachelung über die Mesh-UVs oder weltbezogen (Meter je Kachel, nahtlos über mehrere Meshes).
    world_meters = ops.number(arguments, "worldAligned")
    if world_meters:
        position = land._expression(material, "MaterialExpressionWorldPosition", -1600, 0)
        planar = land._mask(material, position, "rg", -1400, 0)
        size = _scalar_parameter(material, "MetersPerTile", float(world_meters), -1400, 120)
        centimeters = land._binary(material, "MaterialExpressionMultiply", size, land._constant(material, 100.0, -1400, 200),
                                   -1250, 120)
        uv = land._binary(material, "MaterialExpressionDivide", planar, centimeters, -1100, 0)
        uv_note = f"weltbezogen, {float(world_meters):g} m je Kachel"
    else:
        tiling = ops.number(arguments, "tiling", 1.0) or 1.0
        coordinates = land._expression(material, "MaterialExpressionTextureCoordinate", -1400, 0)
        factor = _scalar_parameter(material, "Tiling", float(tiling), -1400, 120)
        uv = land._binary(material, "MaterialExpressionMultiply", coordinates, factor, -1100, 0)
        uv_note = f"Mesh-UVs × {float(tiling):g}"

    def sample(kind, x, y):
        node = land._expression(material, "MaterialExpressionTextureSample", x, y)
        node.set_editor_property("texture", textures[kind])
        if kind == "normal":
            node.set_editor_property("sampler_type", unreal.MaterialSamplerType.SAMPLERTYPE_NORMAL)
        elif kind in LINEAR:
            node.set_editor_property("sampler_type", unreal.MaterialSamplerType.SAMPLERTYPE_MASKS)
        land._connect(uv, node, "", "UVs")
        return node

    used = {}
    if "albedo" in textures:
        color = sample("albedo", -800, -300)
        used["albedo"] = textures["albedo"].get_path_name()
    else:
        rgb = _color(arguments.get("color") or [0.5, 0.5, 0.5])
        color = land._expression(material, "MaterialExpressionVectorParameter", -800, -300)
        color.set_editor_property("parameter_name", "Color")
        color.set_editor_property("default_value", unreal.LinearColor(*rgb, 1.0))
    if arguments.get("tint") is not None:
        tint = land._expression(material, "MaterialExpressionVectorParameter", -800, -150)
        tint.set_editor_property("parameter_name", "Tint")
        tint.set_editor_property("default_value", unreal.LinearColor(*_color(arguments["tint"]), 1.0))
        color = land._binary(material, "MaterialExpressionMultiply", color, tint, -500, -300)
    variation = ops.number(arguments, "variation")
    if variation:
        # Großflächige Helligkeitsflecken brechen das Kachelmuster auf, ohne die Textur zu ändern.
        noise = land._expression(material, "MaterialExpressionNoise", -800, -450)
        noise.set_editor_property("scale", 0.002)
        noise.set_editor_property("output_min", 0.0)
        noise.set_editor_property("output_max", 1.0)
        dim = land._constant(material, max(0.0, 1.0 - float(variation)), -650, -520)
        mix = land._expression(material, "MaterialExpressionLinearInterpolate", -500, -450)
        land._connect(dim, mix, "", "A")
        land._connect(land._constant(material, 1.0, -650, -470), mix, "", "B")
        land._connect(noise, mix, "", "Alpha")
        color = land._binary(material, "MaterialExpressionMultiply", color, mix, -300, -350)
    edit.connect_material_property(color, "", unreal.MaterialProperty.MP_BASE_COLOR)

    if "normal" in textures:
        normal = sample("normal", -800, 0)
        strength = ops.number(arguments, "normalStrength")
        if strength is not None and abs(float(strength) - 1.0) > 1e-3:
            flat = land._expression(material, "MaterialExpressionConstant3Vector", -650, 150)
            flat.set_editor_property("constant", unreal.LinearColor(0.0, 0.0, 1.0, 1.0))
            mix = land._expression(material, "MaterialExpressionLinearInterpolate", -450, 0)
            land._connect(flat, mix, "", "A")
            land._connect(normal, mix, "", "B")
            land._connect(_scalar_parameter(material, "NormalStrength", float(strength), -650, 230), mix, "", "Alpha")
            normal = mix
        edit.connect_material_property(normal, "", unreal.MaterialProperty.MP_NORMAL)
        used["normal"] = textures["normal"].get_path_name()

    roughness_value = ops.number(arguments, "roughness")
    if "orm" in textures:
        packed = sample("orm", -800, 300)
        edit.connect_material_property(land._mask(material, packed, "r", -500, 300), "",
                                       unreal.MaterialProperty.MP_AMBIENT_OCCLUSION)
        rough = land._mask(material, packed, "g", -500, 380)
        if roughness_value is not None:
            rough = land._binary(material, "MaterialExpressionMultiply", rough,
                                 _scalar_parameter(material, "RoughnessScale", float(roughness_value), -650, 460), -350, 380)
        edit.connect_material_property(rough, "", unreal.MaterialProperty.MP_ROUGHNESS)
        edit.connect_material_property(land._mask(material, packed, "b", -500, 460), "", unreal.MaterialProperty.MP_METALLIC)
        used["orm"] = textures["orm"].get_path_name()
    else:
        if "roughness" in textures:
            rough = land._mask(material, sample("roughness", -800, 300), "r", -500, 300)
            if roughness_value is not None:
                rough = land._binary(material, "MaterialExpressionMultiply", rough,
                                     _scalar_parameter(material, "RoughnessScale", float(roughness_value), -650, 400),
                                     -350, 300)
            used["roughness"] = textures["roughness"].get_path_name()
        else:
            rough = _scalar_parameter(material, "Roughness", float(roughness_value if roughness_value is not None else 0.7),
                                      -500, 300)
        edit.connect_material_property(rough, "", unreal.MaterialProperty.MP_ROUGHNESS)
        if "metallic" in textures:
            edit.connect_material_property(land._mask(material, sample("metallic", -800, 600), "r", -500, 600), "",
                                           unreal.MaterialProperty.MP_METALLIC)
            used["metallic"] = textures["metallic"].get_path_name()
        elif ops.number(arguments, "metallic") is not None:
            edit.connect_material_property(_scalar_parameter(material, "Metallic", float(arguments["metallic"]), -500, 600),
                                           "", unreal.MaterialProperty.MP_METALLIC)
        if "ao" in textures:
            edit.connect_material_property(land._mask(material, sample("ao", -800, 900), "r", -500, 900), "",
                                           unreal.MaterialProperty.MP_AMBIENT_OCCLUSION)
            used["ao"] = textures["ao"].get_path_name()
    edit.layout_material_expressions(material)
    edit.recompile_material(material)
    unreal.EditorAssetLibrary.save_loaded_asset(material)
    ops.forget_asset_names()
    report = {"assetPath": asset_path, "maps": used, "uv": uv_note, "imported": imported,
              "parameters": "Tiling/MetersPerTile, Tint, Roughness(Scale), NormalStrength, Metallic sind Parameter: "
                            "Materialinstanzen können sie ohne Neubau ändern."}
    targets = arguments.get("assignTo")
    if targets:
        assigned, refused = [], []
        for target in targets if isinstance(targets, list) else [targets]:
            try:
                actor = ops.find_actor(ops.current_world(), str(target))
            except ops.OpsError as error:
                refused.append(f"{target}: {error.message[:200]}")
                continue
            components = actor.get_components_by_class(unreal.MeshComponent)
            for component in components:
                for slot in range(component.get_num_materials()):
                    component.set_material(slot, material)
            assigned.append(actor.get_actor_label())
        report["assigned"] = assigned
        if refused:
            report["refused"] = refused
        ops.mark_world_dirty(ops.current_world())
    report["nextStep"] = ("Ansehen: unreal.asset operation=preview assetPath=" + asset_path
                          + " oder zuweisen mit unreal.material operation=assign und mit unreal.view.capture prüfen.")
    return report
