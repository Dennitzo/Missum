# SPDX-License-Identifier: MIT
"""Assetkatalog des Missum-Unreal-Kanals: Überblick, Suche, Steckbrief und Vorschaubilder.

Ein Projekt mit gekauften Paketen hat schnell tausende Assets. Eine flache Liste hilft dann nicht:
der Agent muss erst sehen, was es gibt (overview), dann gezielt suchen (search), ein Asset verstehen
(read: Größe, Pivot, Materialien, Verwendung) und es ansehen können (preview), bevor er es in die
Karte setzt. Alles liest aus der Asset-Registry und lädt dafür kein Asset; nur read und preview
laden das eine, um das es geht.
"""

import base64
import json
import os
import re
import time
import uuid

import unreal

import unreal_ops as ops
import unreal_views as views


SEARCH_LIMIT_DEFAULT = 40
SEARCH_LIMIT_MAX = 200
OVERVIEW_ROWS = 140
PREVIEW_LIMIT = 16
PREVIEW_PARALLEL = 4
PREVIEW_TIMEOUT_SECONDS = 120.0
PREVIEW_TILE = 256

# Kurzwörter für Klassen. Ein Eintrag mit "~" passt auf jeden Klassennamen, der ihn enthält.
CLASS_ALIASES = {
    "mesh": ("StaticMesh",), "meshes": ("StaticMesh",), "staticmesh": ("StaticMesh",), "netz": ("StaticMesh",),
    "modell": ("StaticMesh",), "model": ("StaticMesh",),
    "skeletalmesh": ("SkeletalMesh",), "skelett": ("SkeletalMesh",), "character": ("SkeletalMesh",),
    "blueprint": ("Blueprint",), "blueprints": ("Blueprint",), "bp": ("Blueprint",),
    "placeable": ("StaticMesh", "Blueprint"), "platzierbar": ("StaticMesh", "Blueprint"),
    "material": ("Material", "MaterialInstanceConstant"), "materials": ("Material", "MaterialInstanceConstant"),
    "materialinstance": ("MaterialInstanceConstant",), "mi": ("MaterialInstanceConstant",),
    "texture": ("~Texture",), "textures": ("~Texture",), "textur": ("~Texture",), "texturen": ("~Texture",),
    "map": ("World",), "maps": ("World",), "level": ("World",), "karte": ("World",), "karten": ("World",),
    "world": ("World",),
    "foliage": ("~FoliageType",), "bewuchs": ("~FoliageType",),
    "sound": ("~Sound",), "audio": ("~Sound",), "ton": ("~Sound",),
    "effect": ("NiagaraSystem", "ParticleSystem"), "effekt": ("NiagaraSystem", "ParticleSystem"),
    "fx": ("NiagaraSystem", "ParticleSystem"), "vfx": ("NiagaraSystem", "ParticleSystem"),
    "niagara": ("~Niagara",), "partikel": ("NiagaraSystem", "ParticleSystem"),
    "animation": ("~Anim",), "anim": ("~Anim",),
}

# Assetnamen sind fast immer englisch. Wer deutsch sucht, findet damit trotzdem.
SYNONYMS = {
    "baum": ("tree",), "bäume": ("tree",), "baeume": ("tree",), "stamm": ("trunk", "log", "stump"),
    "ast": ("branch",), "äste": ("branch",), "zweig": ("branch", "twig"), "wurzel": ("root",),
    "blatt": ("leaf", "leaves"), "laub": ("leaf", "leaves"), "busch": ("bush", "shrub"),
    "strauch": ("shrub", "bush"), "gras": ("grass",), "farn": ("fern",), "blume": ("flower",),
    "pflanze": ("plant",), "pilz": ("mushroom",), "moos": ("moss",), "palme": ("palm",),
    "tanne": ("fir", "spruce", "pine"), "fichte": ("spruce", "fir"), "kiefer": ("pine",), "eiche": ("oak",),
    "birke": ("birch",), "fels": ("rock", "boulder", "cliff"), "felsen": ("rock", "boulder", "cliff"),
    "stein": ("stone", "rock", "pebble"), "steine": ("stone", "rock", "pebble"), "klippe": ("cliff",),
    "kiesel": ("pebble",), "boden": ("ground", "floor"), "erde": ("dirt", "soil", "ground"),
    "sand": ("sand",), "schnee": ("snow",), "eis": ("ice",), "wasser": ("water",), "see": ("lake",),
    "fluss": ("river",), "himmel": ("sky",), "wolke": ("cloud",), "nebel": ("fog",), "feuer": ("fire",),
    "rauch": ("smoke",), "licht": ("light",), "lampe": ("lamp", "light"), "haus": ("house", "building"),
    "gebäude": ("building", "house"), "hütte": ("hut", "cabin", "shack"), "huette": ("hut", "cabin", "shack"),
    "zaun": ("fence",), "mauer": ("wall",), "wand": ("wall",), "tür": ("door",), "tuer": ("door",),
    "fenster": ("window",), "dach": ("roof",), "treppe": ("stairs", "stair"), "brücke": ("bridge",),
    "bruecke": ("bridge",), "weg": ("path", "road"), "pfad": ("path",), "straße": ("road", "street"),
    "strasse": ("road", "street"), "tisch": ("table",), "stuhl": ("chair",), "bank": ("bench",),
    "kiste": ("crate", "box"), "fass": ("barrel",), "kerze": ("candle",), "holz": ("wood", "log"),
    "treibholz": ("driftwood",), "vogel": ("bird",), "fisch": ("fish",), "koralle": ("coral",),
    "muschel": ("shell",), "wald": ("forest",), "wiese": ("meadow", "grass"), "berg": ("mountain",),
    "hügel": ("hill",), "huegel": ("hill",), "landschaft": ("landscape", "terrain"),
}


# ---------------------------------------------------------------------------
# Suche (ohne Engine): Ordner, Klassenwort, Suchwörter
# ---------------------------------------------------------------------------

_DRIVE = re.compile(r"^[A-Za-z]:/")


def content_folder(value, default="/Game"):
    """Ein Inhaltsordner zum Lesen: /Game/…, /Engine/…, ein Plugin, oder eine der üblichen
    Schreibweisen (Game/Meshes, Content\\Meshes, C:\\…\\Content\\Meshes, nur Meshes)."""
    raw = str(value or "").strip().strip('"').replace("\\", "/")
    while "//" in raw:
        raw = raw.replace("//", "/")
    drive = bool(_DRIVE.match(raw))
    raw = raw.rstrip("/")
    if not raw:
        return default
    if ".." in raw.split("/"):
        raise ops.OpsError("unreal.invalid_asset_path", "Ordnerangaben dürfen kein .. enthalten.")
    lowered = raw.lower()
    marker = lowered.rfind("/content")
    if drive:
        if marker < 0 or lowered[marker + len("/content"):][:1] not in ("", "/"):
            raise ops.OpsError("unreal.invalid_asset_path",
                               f"{value} liegt in keinem Content-Ordner. Inhaltsordner heißen /Game/Ordner.")
        rest = raw[marker + len("/content"):].strip("/")
        return "/Game" + ("/" + rest if rest else "")
    if not raw.startswith("/"):
        head, _, rest = raw.partition("/")
        if head.lower() in ("game", "content"):
            return "/Game" + ("/" + rest if rest else "")
        return "/Game/" + raw
    return raw


def class_matcher(value):
    """Prüffunktion für ein Klassenwort ("mesh", "Blueprint|Material", "Texture") oder None ohne Filter."""
    tokens = [token for token in re.split(r"[,|;\s]+", str(value or "").strip()) if token]
    if not tokens:
        return None
    exact, partial = set(), []
    for token in tokens:
        key = token.lower().replace("_", "").replace("-", "")
        for entry in CLASS_ALIASES.get(key, ("~" + token,)):
            if entry.startswith("~"):
                partial.append(entry[1:].lower())
            else:
                exact.add(entry.lower())
    return lambda name: name.lower() in exact or any(part in name.lower() for part in partial)


def parse_query(query):
    """Suchwörter: Leerzeichen heißt UND, a|b nennt Alternativen, -wort schließt aus.

    Liefert (Gruppen, Ausgeschlossenes, Ergänzungen). Jede Gruppe ist eine Liste gleichwertiger
    Schreibweisen; deutsche Wörter bekommen die englischen Entsprechungen, eine Mehrzahl die Einzahl.
    """
    groups, excluded, expanded = [], [], {}
    for word in re.split(r"[\s,]+", str(query or "").strip().lower()):
        if not word:
            continue
        if word.startswith("-") and len(word) > 1:
            excluded.append(word[1:])
            continue
        alternatives = [part for part in word.split("|") if part]
        extra = []
        for part in alternatives:
            for synonym in SYNONYMS.get(part, ()):
                if synonym not in alternatives and synonym not in extra:
                    extra.append(synonym)
            # Englische Mehrzahl (rocks, trees) findet auch die Einzahl im Assetnamen.
            if part not in SYNONYMS and len(part) > 3 and part.endswith("s") and not part.endswith("ss") \
                    and part[:-1] not in alternatives:
                extra.append(part[:-1])
        if extra:
            expanded[word] = extra
        groups.append(alternatives + extra)
    return groups, excluded, expanded


def score_match(name, path, groups, excluded):
    """Rangzahl eines Assets (Name und Pfad in Kleinbuchstaben) oder None, wenn es nicht passt."""
    for word in excluded:
        if word in name or word in path:
            return None
    score = 0
    for alternatives in groups:
        best = 0
        for word in alternatives:
            if word == name:
                best = max(best, 6)
            elif name.startswith(word) or "_" + word in name:
                best = max(best, 4)
            elif word in name:
                best = max(best, 3)
            elif word in path:
                best = max(best, 1)
        if best == 0:
            return None
        score += best
    return score


def parse_size(value):
    """"112x122x96" -> (112.0, 122.0, 96.0) oder None."""
    try:
        parts = [float(part) for part in str(value or "").lower().split("x")]
    except ValueError:
        return None
    return tuple(parts) if len(parts) == 3 else None


def short_class(reference):
    """"/Script/CoreUObject.Class'/Script/Engine.Actor'" -> "Actor"; ein Assetverweis -> Assetname."""
    value = str(reference or "").strip()
    quoted = re.search(r"'([^']+)'", value)
    if quoted:
        value = quoted.group(1)
    value = value.rstrip("'")
    return value.rpartition(".")[2].rpartition("/")[2].removesuffix("_C")


# ---------------------------------------------------------------------------
# Registry
# ---------------------------------------------------------------------------

def registry():
    found = ops._asset_registry()
    if found is None:
        raise ops.OpsError("unreal.registry_missing", "Die Asset-Registry ist in diesem Editor nicht erreichbar.")
    return found


def catalog(folder):
    """Alle Assets unter einem Ordner als (Name, Paket, Klasse, AssetData); ohne Umleitungen und
    ohne die Actor-Dateien partitionierter Karten."""
    try:
        found = registry().get_assets_by_path(folder, True) or []
    except BaseException as error:
        raise ops.OpsError("unreal.registry_failed", f"{type(error).__name__}: {error}")
    items = []
    for data in found:
        try:
            package = str(data.package_name)
            if "/__External" in package:
                continue
            name = str(data.asset_class_path.asset_name)
            if name == "ObjectRedirector":
                continue
            items.append((str(data.asset_name), package, name, data))
        except BaseException:
            continue
    return items


def tag(data, name):
    try:
        value = data.get_tag_value(name)
    except BaseException:
        return ""
    return "" if value is None else str(value)


def asset_entry(name, package, class_name, data):
    """Eine Trefferzeile mit den Kenndaten, die ohne Laden bekannt sind."""
    entry = {"assetPath": package, "class": class_name}
    if class_name == "StaticMesh":
        size = tag(data, "ApproxSize")
        if size:
            entry["sizeCm"] = size
        triangles = tag(data, "Triangles")
        if triangles.isdigit():
            entry["triangles"] = int(triangles)
        if tag(data, "NaniteEnabled") == "True":
            entry["nanite"] = True
        if tag(data, "CollisionPrims") == "0":
            entry["simpleCollision"] = False
    elif class_name == "SkeletalMesh":
        triangles = tag(data, "Triangles")
        if triangles.isdigit():
            entry["triangles"] = int(triangles)
        if tag(data, "Skeleton"):
            entry["skeleton"] = short_class(tag(data, "Skeleton"))
    elif class_name.endswith("Blueprint"):
        parent = tag(data, "NativeParentClass") if tag(data, "ParentClass") == tag(data, "NativeParentClass") \
            else tag(data, "ParentClass")
        if parent:
            entry["parent"] = short_class(parent)
    elif "Texture" in class_name:
        if tag(data, "Dimensions"):
            entry["pixels"] = tag(data, "Dimensions")
    elif class_name == "MaterialInstanceConstant":
        if tag(data, "Parent"):
            entry["parent"] = short_class(tag(data, "Parent"))
    elif class_name == "SoundWave":
        try:
            entry["seconds"] = round(float(tag(data, "Duration")), 1)
        except ValueError:
            pass
    return entry


def _sort_key(mode, hit):
    score, name, package, class_name, data = hit
    if mode == "size":
        size = parse_size(tag(data, "ApproxSize"))
        return (-(max(size) if size else -1.0), name.lower())
    if mode == "triangles":
        triangles = tag(data, "Triangles")
        return (-(int(triangles) if triangles.isdigit() else -1), name.lower())
    if mode == "path":
        return (package.lower(),)
    if mode == "name":
        return (name.lower(), package.lower())
    return (-score, len(name), name.lower())


def search(arguments):
    """Gemeinsame Suche für search, list und preview: (Treffer, Zählungen, Angaben zur Anfrage)."""
    folder = content_folder(ops.text(arguments, "folder"))
    items = catalog(folder)
    matcher = class_matcher(ops.text(arguments, "classFilter"))
    groups, excluded, expanded = parse_query(ops.text(arguments, "query"))
    minimum = ops.number(arguments, "minSizeCm")
    maximum = ops.number(arguments, "maxSizeCm")
    def any_word(lowered_name, lowered_package):
        """Trifft wenigstens ein Wort? Mehr getroffene Wörter zählen mehr als ein guter Einzeltreffer."""
        scores = [score_match(lowered_name, lowered_package, [group], excluded) for group in groups]
        scores = [score for score in scores if score is not None]
        return (1000.0 * len(scores) + max(scores)) if scores else None

    def collect(scorer):
        hits, by_class = [], {}
        for name, package, class_name, data in items:
            if matcher is not None and not matcher(class_name):
                continue
            score = scorer(name.lower(), package.lower())
            if score is None:
                continue
            if minimum is not None or maximum is not None:
                size = parse_size(tag(data, "ApproxSize"))
                if size is None or (minimum is not None and max(size) < minimum) \
                        or (maximum is not None and max(size) > maximum):
                    continue
            hits.append((score, name, package, class_name, data))
            by_class[class_name] = by_class.get(class_name, 0) + 1
        return hits, by_class

    hits, by_class = collect(lambda name, package: score_match(name, package, groups, excluded))
    # Mehrere Wörter gelten zusammen. Findet das nichts, war die Anfrage meist eine Liste von Synonymen
    # (fern plant flower): dann zählt jedes einzelne Wort, statt mit null Treffern zu antworten.
    loosened = False
    if not hits and len(groups) > 1:
        hits, by_class = collect(any_word)
        loosened = bool(hits)
    mode = ops.text(arguments, "sort").lower() or ("relevance" if groups else "name")
    hits.sort(key=lambda hit: _sort_key(mode, hit))
    info = {"folder": folder, "catalogSize": len(items), "groups": groups, "excluded": excluded,
            "expanded": expanded, "sort": mode, "items": items, "matcher": matcher, "loosened": loosened}
    return hits, by_class, info


def word_hits(info):
    """Treffer je Suchwort im durchsuchten Ordner."""
    return {"|".join(alternatives[:4]): sum(
        1 for name, package, _, _ in info["items"]
        if score_match(name.lower(), package.lower(), [alternatives], []) is not None)
        for alternatives in info["groups"]}


def _no_hit_help(info, arguments):
    """Sagt bei null Treffern, woran es lag: welches Wort nichts fand und was es stattdessen gibt."""
    help_text = {}
    items = info["items"]
    words = word_hits(info)
    if words:
        help_text["hitsPerWord"] = words
    if info["matcher"] is not None:
        counts = {}
        for _, _, class_name, _ in items:
            counts[class_name] = counts.get(class_name, 0) + 1
        help_text["classesInFolder"] = dict(sorted(counts.items(), key=lambda item: -item[1])[:12])
    help_text["hint"] = ("Keine Treffer. Assetnamen sind meist englisch (tree, rock, bush, grass, house); "
                         "weniger Wörter verwenden, Alternativen mit | trennen (rock|stone|cliff) oder mit "
                         "operation=overview nachsehen, welche Ordner und Klassen es gibt.")
    if not items:
        help_text["hint"] = (f"Der Ordner {info['folder']} enthält keine Assets. operation=overview mit folder=/Game "
                             "zeigt die vorhandenen Ordner.")
    return help_text


@ops.operation("asset.search", "Sucht Assets nach Namen, Klasse, Ordner und Größe; Treffer mit Kenndaten.")
def op_asset_search(arguments, context):
    hits, by_class, info = search(arguments)
    limit = max(1, min(int(ops.number(arguments, "limit", SEARCH_LIMIT_DEFAULT)), SEARCH_LIMIT_MAX))
    offset = max(0, int(ops.number(arguments, "offset", 0)))
    page = hits[offset:offset + limit]
    result = {
        "folder": info["folder"],
        "total": len(hits),
        "count": len(page),
        "offset": offset,
        "byClass": dict(sorted(by_class.items(), key=lambda item: (-item[1], item[0]))[:12]),
        "assets": [asset_entry(name, package, class_name, data) for _, name, package, class_name, data in page],
    }
    if offset + len(page) < len(hits):
        result["nextOffset"] = offset + len(page)
        result["more"] = f"{len(hits) - offset - len(page)} weitere Treffer: offset={offset + len(page)} oder die Suche verfeinern."
    if info["expanded"]:
        result["alsoSearched"] = info["expanded"]
    if info["loosened"]:
        result["hitsPerWord"] = word_hits(info)
        result["note"] = ("Kein Asset trifft alle Wörter zugleich; gezeigt wird, was mindestens eines trifft "
                          "(mehr getroffene Wörter zuerst). Für ein Wort allein: nur dieses suchen.")
    if not hits:
        result.update(_no_hit_help(info, arguments))
    elif any(entry["class"] in ("StaticMesh", "Blueprint") for entry in result["assets"]):
        result["next"] = ("Ansehen: operation=preview mit assetPaths. Verstehen: operation=read. Setzen: "
                          "unreal.actor place oder scatter mit assetPath.")
    return result


@ops.operation("asset.list", "Inhalt eines Ordners: Unterordner mit Anzahl und die Assets darin.")
def op_asset_list(arguments, context):
    folder = content_folder(ops.text(arguments, "folder"))
    recursive = ops.flag(arguments, "recursive", False)
    hits, by_class, info = search(arguments)
    children = {}
    direct = []
    for hit in hits:
        relative = hit[2][len(folder):].strip("/").split("/")
        if len(relative) > 1:
            children[relative[0]] = children.get(relative[0], 0) + 1
        if recursive or len(relative) == 1:
            direct.append(hit)
    limit = max(1, min(int(ops.number(arguments, "limit", 60)), ops.MAX_ITEMS_REPORTED))
    offset = max(0, int(ops.number(arguments, "offset", 0)))
    page = direct[offset:offset + limit]
    result = {
        "folder": folder,
        "recursive": recursive,
        "subfolders": [{"folder": folder.rstrip("/") + "/" + name, "assets": count}
                       for name, count in sorted(children.items(), key=lambda item: item[0].lower())],
        "assets": [asset_entry(name, package, class_name, data) for _, name, package, class_name, data in page],
        "count": len(page),
        "total": len(direct),
        "totalWithSubfolders": len(hits),
        "offset": offset,
    }
    if offset + len(page) < len(direct):
        result["nextOffset"] = offset + len(page)
    if not hits:
        result.update(_no_hit_help(info, arguments))
    elif not direct:
        result["hint"] = ("Hier liegen nur Unterordner. Einen davon listen, mit operation=search im ganzen Ordner "
                          "suchen oder mit operation=overview den Aufbau ansehen.")
    return result


@ops.operation("asset.overview", "Aufbau des Projektinhalts: Ordner mit Anzahl je Klasse, Karten, Gesamtzahlen.")
def op_asset_overview(arguments, context):
    folder = content_folder(ops.text(arguments, "folder"))
    depth = max(1, min(int(ops.number(arguments, "depth", 1)), 5))
    items = catalog(folder)
    totals, maps = {}, []
    for _, package, class_name, _ in items:
        totals[class_name] = totals.get(class_name, 0) + 1
        if class_name == "World":
            maps.append(package)
    rows = {}
    while True:
        rows = {}
        deeper = {}
        for _, package, class_name, _ in items:
            parts = package[len(folder):].strip("/").split("/")[:-1]
            for level in range(1, min(len(parts), depth) + 1):
                key = "/".join(parts[:level])
                row = rows.setdefault(key, {"assets": 0, "classes": {}})
                row["assets"] += 1
                row["classes"][class_name] = row["classes"].get(class_name, 0) + 1
            if len(parts) > depth:
                deeper.setdefault("/".join(parts[:depth]), set()).add(parts[depth])
        if len(rows) <= OVERVIEW_ROWS or depth == 1:
            break
        depth -= 1
    listed = []
    for key in sorted(rows, key=str.lower):
        row = rows[key]
        top = sorted(row["classes"].items(), key=lambda item: -item[1])[:4]
        entry = {"folder": folder.rstrip("/") + "/" + key, "assets": row["assets"],
                 "classes": ", ".join(f"{name} {count}" for name, count in top)}
        if key in deeper:
            names = sorted(deeper[key], key=str.lower)
            entry["subfolders"] = ", ".join(names[:14]) + (f" (+{len(names) - 14})" if len(names) > 14 else "")
        listed.append(entry)
    result = {
        "folder": folder,
        "totalAssets": len(items),
        "byClass": dict(sorted(totals.items(), key=lambda item: (-item[1], item[0]))[:20]),
        "depth": depth,
        "folders": listed[:OVERVIEW_ROWS],
        "maps": sorted(maps)[:24],
    }
    if len(listed) > OVERVIEW_ROWS:
        result["foldersTruncated"] = len(listed) - OVERVIEW_ROWS
    if len(maps) > 24:
        result["mapsNote"] = f"{len(maps)} Karten insgesamt; alle mit operation=search classFilter=map."
    if not items:
        result["hint"] = f"{folder} enthält keine Assets. /Game ist der Projektinhalt, /Engine der Engine-Inhalt."
    else:
        result["next"] = ("Suchen: operation=search mit query (z. B. tree, rock|stone) und classFilter (mesh, "
                          "blueprint, material, texture, foliage, map). Tiefer: folder auf einen Unterordner setzen "
                          "oder depth erhöhen.")
    return result


# ---------------------------------------------------------------------------
# Steckbrief eines Assets
# ---------------------------------------------------------------------------

def _dependency_options():
    try:
        return unreal.AssetRegistryDependencyOptions(include_soft_package_references=True,
                                                     include_hard_package_references=True,
                                                     include_searchable_names=False,
                                                     include_soft_management_references=False,
                                                     include_hard_management_references=False)
    except BaseException:
        return unreal.AssetRegistryDependencyOptions()


def _linked(package, getter):
    """Pakete, die package nutzt (get_dependencies) oder die es nutzen (get_referencers), je Klasse."""
    library = registry()
    try:
        names = [str(name) for name in (getattr(library, getter)(package, _dependency_options()) or [])]
    except BaseException:
        return None
    names = [name for name in names if not name.startswith("/Script/") and name != package]
    by_class, maps, listed = {}, [], []
    for name in names:
        class_name = ""
        try:
            found = library.get_assets_by_package_name(name) or []
            if found:
                class_name = str(found[0].asset_class_path.asset_name)
        except BaseException:
            pass
        if "/__External" in name:
            class_name = "ActorInMap"
        by_class[class_name or "?"] = by_class.get(class_name or "?", 0) + 1
        if class_name == "World":
            maps.append(name)
        elif class_name != "ActorInMap" and len(listed) < 12:
            listed.append(name)
    return {"count": len(names), "byClass": by_class, "assets": listed, "maps": maps[:12]}


def _static_mesh_details(mesh, report):
    details = ops.static_mesh_report(mesh)
    bounds = details.get("bounds") or {}
    origin, extent = bounds.get("origin") or {}, bounds.get("boxExtent") or {}
    if origin and extent:
        bottom = origin["z"] - extent["z"]
        details["sizeCm"] = {"x": round(extent["x"] * 2, 1), "y": round(extent["y"] * 2, 1), "z": round(extent["z"] * 2, 1)}
        lift, rule = views.contact_offset(0.0, bottom, extent["z"] * 2)
        if abs(bottom) < 2.0:
            note = "Pivot an der Unterkante: die Position eines Actors ist sein Standpunkt."
        elif rule == "pivot":
            note = (f"Pivot am Fuß, {abs(bottom):.0f} cm über der Unterkante (Wurzeln oder Sockel reichen in den Boden). "
                    "snapToGround stellt den Pivot auf den Boden.")
        else:
            note = (f"Pivot {abs(bottom):.0f} cm {'über' if bottom < 0 else 'unter'} der Unterkante. Ohne snapToGround "
                    f"steckt oder schwebt der Actor; snapToGround hebt ihn um {lift:.0f} cm auf die Unterkante.")
        details["pivot"] = {
            "bottomZ": round(bottom, 1),
            "topZ": round(origin["z"] + extent["z"], 1),
            "centerOffset": {"x": round(origin["x"], 1), "y": round(origin["y"], 1)},
            "note": note,
        }
    details.pop("bounds", None)
    report["staticMesh"] = details


def _foliage_details(asset):
    details = {}
    for name in ("mesh", "density", "radius", "scaling", "scale_x", "align_to_normal", "random_yaw",
                 "ground_slope_angle", "cull_distance", "collision_with_world"):
        value = ops.attribute(asset, name)
        if value is None or callable(value):
            continue
        if isinstance(value, unreal.Object):
            details[name] = value.get_path_name()
        elif isinstance(value, (bool, int, float, str)):
            details[name] = value
        else:
            details[name] = str(value)[:160]
    return details


@ops.operation("asset.read", "Steckbrief eines Assets: Größe, Pivot, Materialien, Bauteile, Verwendung.")
def op_asset_read(arguments, context):
    asset_path = ops.require_asset_path(arguments)
    library = registry()
    data = None
    try:
        found = library.get_assets_by_package_name(asset_path) or []
        data = found[0] if found else None
    except BaseException:
        data = None
    asset = ops.load_asset(asset_path)
    if asset is None:
        raise ops.OpsError("unreal.asset_missing", f"Das Asset {asset_path} lädt nicht.")
    report = {
        "assetPath": asset_path,
        "classPath": ops.class_path(asset),
        "assetClassName": asset.get_class().get_name(),
    }
    file_path = ops.asset_disk_file(asset_path)
    report["file"] = os.path.normpath(file_path) if file_path else ""
    report["bytes"] = os.path.getsize(file_path) if file_path else 0
    report["existsOnDisk"] = bool(file_path)
    if data is not None:
        report["summary"] = {key: value for key, value in asset_entry(
            str(data.asset_name), asset_path, str(data.asset_class_path.asset_name), data).items()
            if key not in ("assetPath", "class")}
    if isinstance(asset, unreal.StaticMesh):
        _static_mesh_details(asset, report)
    if isinstance(asset, unreal.Texture2D):
        texture = {}
        for name, call in (("sizeX", asset.blueprint_get_size_x), ("sizeY", asset.blueprint_get_size_y)):
            value = ops.safe_number(call)
            if value is not None:
                texture[name] = value
        for name in ("pixel_format", "compression_settings", "srgb", "mip_load_options"):
            value = ops.attribute(asset, name)
            if value is not None and not callable(value):
                texture[name] = str(value)
        report["texture"] = texture
    if isinstance(asset, (unreal.MaterialInterface if hasattr(unreal, "MaterialInterface") else unreal.Material)):
        report["material"] = ops.material_summary(asset)
    if isinstance(asset, unreal.Blueprint):
        report["blueprint"] = ops.blueprint_summary(asset)
        report["placement"] = "Als Actor setzen: unreal.actor place mit diesem assetPath."
    if asset.get_class().get_name().startswith("FoliageType"):
        report["foliage"] = _foliage_details(asset)
    if isinstance(asset, unreal.StaticMesh):
        report["placement"] = "In die Karte setzen: unreal.actor place oder scatter mit diesem assetPath."
    uses = _linked(asset_path, "get_dependencies")
    if uses is not None:
        report["uses"] = uses
    used_by = _linked(asset_path, "get_referencers")
    if used_by is not None:
        report["usedBy"] = used_by

    # Wird ein Schauspieler mitgegeben, kommen die tatsächlich zugewiesenen Felder dazu.
    actor_name = ops.text(arguments, "actorName")
    if actor_name:
        world = ops.current_world()
        if world is None:
            raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
        actor = ops.find_actor(world, actor_name)
        report["actor"] = ops.actor_report(actor)
        components = []
        try:
            for component in actor.get_components_by_class(unreal.ActorComponent):
                info = ops.component_report(component)
                if "materials" in info or "slotNames" in info:
                    components.append(info)
        except BaseException:
            pass
        report["actorComponents"] = components
    report["operationId"] = ops.text(arguments, "operationId")
    return report


# ---------------------------------------------------------------------------
# Vorschaubilder: ein beschrifteter Bogen aus den Thumbnails des Editors
# ---------------------------------------------------------------------------

def _preview_paths(arguments):
    """Die Assets einer Vorschau: ausdrücklich genannt oder die ersten Treffer einer Suche."""
    limit = max(1, min(int(ops.number(arguments, "limit", 12)), PREVIEW_LIMIT))
    named = arguments.get("assetPaths")
    if isinstance(named, str):
        named = [part.strip() for part in re.split(r"[,;\n]+", named) if part.strip()]
    if not named and ops.text(arguments, "assetPath"):
        named = [ops.text(arguments, "assetPath")]
    if named:
        if len(named) > PREVIEW_LIMIT:
            raise ops.OpsError("unreal.preview_too_many",
                               f"{len(named)} Assets für eine Vorschau; höchstens {PREVIEW_LIMIT} je Bogen.")
        return [ops.resolve_asset_path(item) for item in named], 0
    if not (ops.text(arguments, "query") or ops.text(arguments, "classFilter") or ops.text(arguments, "folder")):
        raise ops.OpsError("unreal.preview_target_required",
                           "preview braucht assetPaths oder eine Suche (query, classFilter, folder).")
    if not ops.text(arguments, "classFilter"):
        arguments = dict(arguments, classFilter="placeable")
    hits, _, _ = search(arguments)
    offset = max(0, int(ops.number(arguments, "offset", 0)))
    if not hits:
        raise ops.OpsError("unreal.preview_empty", "Die Suche für die Vorschau fand kein Asset.")
    return [hit[2] for hit in hits[offset:offset + limit]], len(hits)


@ops.operation("asset.preview", "Vorschaubilder von bis zu 16 Assets als beschrifteter Bogen.")
def op_asset_preview(arguments, context):
    import unreal_toolsets as toolsets
    root = ops.capture_root(context)
    if not root:
        raise ops.OpsError("unreal.capture_root_missing",
                           "Das Missum-Aufnahmeverzeichnis wurde dem Editor nicht mitgeteilt.")
    library = toolsets.registry()
    try:
        toolsets.find_tool(toolsets.find_toolset(toolsets.EDITOR_APP_TOOLSET), "CaptureAssetImage")
    except ops.OpsError:
        library = None
    if library is None:
        raise ops.OpsError("unreal.preview_unavailable",
                           "Vorschaubilder brauchen Epics EditorToolset (UE 5.8+). Ersatz: das Asset mit "
                           "unreal.actor place in eine Testkarte setzen und mit unreal.view.capture aufnehmen.")
    paths, total = _preview_paths(arguments)
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    output_path = ops.text(arguments, "outputPath")
    if not output_path:
        output_path = os.path.join(root, "assets-" + time.strftime("%Y%m%d-%H%M%S") + "-" + operation_id[:8] + ".png")
    output_path = views_output_path(root, output_path)
    world = ops.current_world()
    if world is None:
        raise ops.OpsError("unreal.world_missing", "Es ist keine Editorwelt geöffnet.")
    record = {
        "state": "pending",
        "operationId": operation_id,
        "kind": "assetPreview",
        "path": output_path,
        "projectPath": context.get("projectPath", ""),
        "instanceId": context.get("instanceId", ""),
        "world": world.get_path_name(),
        "startedAt": time.monotonic(),
        "question": ops.text(arguments, "question"),
        "_queue": list(paths),
        "_running": [],
        "_tiles": {},
        "_order": list(paths),
        "_searchTotal": total,
    }
    context.setdefault("operations", {})[operation_id] = record
    _advance_preview(record, context)
    return {key: value for key, value in record.items() if not key.startswith("_")}


def views_output_path(root, output_path):
    """Prüft ein Bildziel: absolut, im Aufnahmeordner des Projekts, .png, noch nicht vorhanden."""
    if not os.path.isabs(output_path):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel fehlt oder ist kein absoluter Pfad.")
    output_path = os.path.normpath(output_path)
    if not output_path.lower().endswith(".png"):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel muss auf .png enden.")
    real_root = os.path.realpath(root).lower()
    if not os.path.realpath(output_path).lower().startswith(real_root + os.sep):
        raise ops.OpsError("unreal.capture_path",
                           f"Das Bildziel liegt nicht im Aufnahmeordner des Projekts ({root}).")
    os.makedirs(root, exist_ok=True)
    if os.path.exists(output_path):
        raise ops.OpsError("unreal.capture_path", "Das Bildziel existiert bereits.")
    return output_path


def _advance_preview(record, context):
    import unreal_toolsets as toolsets
    library = toolsets.registry()
    still_running = []
    for path, result in record["_running"]:
        if not toolsets._is_complete(result):
            still_running.append((path, result))
            continue
        tile = {"assetPath": path}
        try:
            failure = str(result.error or "")
            if failure:
                tile["error"] = failure[:200]
            else:
                value = json.loads(str(result.value or "{}"))
                value = value.get("returnValue", value)
                raw = base64.b64decode(value.get("data") or "")
                if raw[:8] != b"\x89PNG\r\n\x1a\n":
                    tile["error"] = "kein PNG"
                else:
                    tile["_png"] = raw
        except BaseException as error:
            tile["error"] = f"{type(error).__name__}: {error}"[:200]
        record["_tiles"][path] = tile
    record["_running"] = still_running
    while record["_queue"] and len(record["_running"]) < PREVIEW_PARALLEL and library is not None:
        path = record["_queue"].pop(0)
        try:
            result = library.execute_tool(toolsets.EDITOR_APP_TOOLSET, "CaptureAssetImage",
                                          json.dumps({"assetPath": path}))
        except BaseException as error:
            record["_tiles"][path] = {"assetPath": path, "error": f"{type(error).__name__}: {error}"[:200]}
            continue
        if result is None:
            record["_tiles"][path] = {"assetPath": path, "error": "kein Ergebnis"}
            continue
        record["_running"].append((path, result))
    timed_out = time.monotonic() - record["startedAt"] > PREVIEW_TIMEOUT_SECONDS
    if (record["_queue"] or record["_running"]) and not timed_out:
        return
    _finish_preview(record, timed_out)


def _finish_preview(record, timed_out):
    world = ops.current_world()
    directory = os.path.dirname(record["path"])
    stem = os.path.splitext(os.path.basename(record["path"]))[0]
    library = registry()
    tiles, listed, temporary = [], [], []
    for index, path in enumerate(record["_order"]):
        tile = record["_tiles"].get(path) or {"assetPath": path, "error": "nicht fertig geworden"}
        entry = {"index": index + 1, "assetPath": path}
        try:
            found = library.get_assets_by_package_name(path) or []
            if found:
                entry.update({key: value for key, value in asset_entry(
                    str(found[0].asset_name), path, str(found[0].asset_class_path.asset_name), found[0]).items()
                    if key != "assetPath"})
        except BaseException:
            pass
        file_path = ""
        if "_png" in tile:
            file_path = os.path.join(directory, f"{stem}-t{index + 1}.png")
            try:
                with open(file_path, "wb") as stream:
                    stream.write(tile["_png"])
                temporary.append(file_path)
            except OSError as error:
                entry["error"] = str(error)
                file_path = ""
        else:
            entry["error"] = tile.get("error", "kein Bild")
        note = entry.get("sizeCm", "")
        tiles.append({"file": file_path, "label": f"{index + 1} {path.rpartition('/')[2]}",
                      "note": (note + " cm") if note else ""})
        listed.append(entry)
    pictured = [entry for entry in listed if "error" not in entry]
    try:
        if not pictured:
            raise RuntimeError("Kein Asset lieferte ein Vorschaubild"
                               + (" (Zeitgrenze)." if timed_out else ": "
                                  + "; ".join(str(entry.get("error")) for entry in listed[:3])))
        columns = min(4, len(tiles))
        width, height = views.compose_sheet(world, tiles, record["path"], PREVIEW_TILE, PREVIEW_TILE, columns, 1.0,
                                             two_lines=True)
    except BaseException as error:
        record.update({"state": "failed", "errorCode": "unreal.preview_failed",
                       "errorMessage": f"{type(error).__name__}: {error}"[:600]})
        return
    finally:
        for path in temporary:
            try:
                os.remove(path)
            except OSError:
                pass
        for key in ("_queue", "_running", "_tiles", "_order"):
            record.pop(key, None)
    legend = "; ".join(f"{entry['index']} = {entry['assetPath'].rpartition('/')[2]}" for entry in pictured)
    record.update({
        "state": "completed",
        "bytes": os.path.getsize(record["path"]),
        "width": width,
        "height": height,
        "assets": listed,
        "pictured": len(pictured),
        "sightPrompt": (
            f"Das Bild ist ein Bogen mit {len(pictured)} Vorschaubildern von 3D-Assets aus einem Unreal-Projekt. "
            "Unter jeder Kachel stehen Nummer und Assetname. Beschreibe je Nummer in einem Satz, was das Asset "
            "zeigt (Art des Gegenstands, Form, Farbe und Material, Stil) und wofür es sich in einer Szene eignet. "
            f"Zuordnung: {legend}."
            + ((" Zusätzliche Frage: " + record["question"]) if record.get("question") else "")),
    })
    total = record.pop("_searchTotal", 0)
    if total > len(listed):
        record["more"] = f"Die Suche hat {total} Treffer; weitere Bögen mit offset={len(listed)}."
    record.pop("question", None)


def advance_previews(context):
    """Rückt laufende Vorschauen weiter; läuft in jeder Pump-Runde."""
    for record in list((context.get("operations") or {}).values()):
        if record.get("state") == "pending" and record.get("kind") == "assetPreview" and "_queue" in record:
            _advance_preview(record, context)


ops.TICK_HANDLERS["assetPreviews"] = advance_previews
