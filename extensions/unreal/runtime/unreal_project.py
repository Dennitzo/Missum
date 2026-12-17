# SPDX-License-Identifier: MIT
"""Projekt: Plugins, Neustart und Fab (Suche, Bibliothek, Details, Installation samt Nachverfolgung).

Plugins schaltet Epics PluginToolset um; die Änderung steht in der .uproject-Datei und wirkt nach
einem Neustart des Editors. Fab spricht Epics FabToolset an: suchen geht ohne Anmeldung, Bibliothek,
Details und Installation brauchen das angemeldete Epic-Konto des Nutzers. Die Anmeldung erledigt
immer der Nutzer selbst im Browser.

Eine Fab-Installation ist bei Epic "fire-and-forget". Missum merkt sich vorher die Pakete des
Projekts und wartet (bis wait Sekunden), bis neue Assets erscheinen und zur Ruhe kommen; dann meldet
es genau die importierten Pfade. Für die Auswahl vor dem Installieren lädt fab.search auf Wunsch die
Vorschaubilder und setzt sie zu einem nummerierten Bogen zusammen, den die Sichtprüfung beschreibt.
"""

import json
import os
import re
import threading
import time
import urllib.request
import uuid

import unreal

import unreal_ops as ops
import unreal_toolsets as toolsets
import unreal_ui as ui
import unreal_views as views


FAB = "FabToolset"
PLUGINS = "PluginToolset"
FAB_LISTING_TYPES = ("3d-model", "material", "animation", "sprites-and-flipbooks", "decal", "brush", "ui", "audio",
                     "vfx", "hdri", "game-system", "game-template", "tool-and-plugin", "tutorials-examples")
THUMB_HOSTS = ("media.fab.com", "cdn1.epicgames.com", "cdn2.unrealengine.com")
SHEET_TILE = 300
# Fab-Vorschaubilder sind 16:9; quadratische Kacheln ließen über und unter jedem Bild ein Drittel leer.
SHEET_TILE_HEIGHT = 170
QUIXEL_SELLER = "o-cbf5bbfdb340d6a839b5520cb31328"
# Plugins, die Missum nicht einschaltet: sie öffnen den Editor nach außen oder umgehen die Python-Sperren.
REFUSED_PLUGINS = {
    "MCPServer": "öffnet einen ungesicherten Werkzeugserver auf localhost",
    "ProgrammaticToolset": "führt Python ohne Missums Sperrliste aus",
    "MCPClientToolset": "verbindet den Editor mit fremden MCP-Servern",
    "RemoteControl": "öffnet eine Fernsteuerung des Editors über HTTP/WebSocket",
    "WebSocketNetworking": "öffnet Netzwerkzugänge in den Editor",
}


def _comma(value):
    if isinstance(value, (list, tuple)):
        return ",".join(str(item).strip() for item in value if str(item).strip())
    return str(value or "").strip()


def _plugin_list(tool):
    value = toolsets.call_now(PLUGINS, tool)
    if isinstance(value, dict):
        value = value.get("pluginNames") or value.get("plugins") or value.get("names") or list(value.values())[0]
    return [str(item) for item in (value or [])]


# ---------------------------------------------------------------------------
# Projekt und Plugins
# ---------------------------------------------------------------------------

@ops.operation("project.read", "Projekt, Engine, Plugins (mit Suchwort query) und angemeldetes Fab.")
def op_project_read(arguments, context):
    project = os.path.abspath(str(unreal.Paths.get_project_file_path()))
    report = {
        "project": os.path.splitext(os.path.basename(project))[0],
        "projectFile": project,
        "engineVersion": unreal.SystemLibrary.get_engine_version(),
        "toolsets": {"plugins": toolsets.has_toolset(PLUGINS), "fab": toolsets.has_toolset(FAB)},
    }
    query = ops.text(arguments, "query").lower()
    if toolsets.has_toolset(PLUGINS):
        enabled = set(_plugin_list("ListEnabledPlugins"))
        discovered = _plugin_list("ListDiscoveredPlugins")
        report["pluginsEnabled"] = len(enabled)
        report["pluginsDiscovered"] = len(discovered)
        if query:
            words = [word for word in re.split(r"[\s,]+", query) if word]
            hits = [name for name in discovered if all(word in name.lower() for word in words)][:40]
            entries = []
            for name in hits[:12]:
                entry = {"name": name, "enabled": name in enabled}
                try:
                    info = toolsets.call_now(PLUGINS, "GetPluginInfo", {"pluginName": name})
                    if isinstance(info, dict):
                        entry["description"] = str(info.get("description") or info.get("Description") or "")[:200]
                        directory = str(info.get("baseDir") or info.get("BaseDir") or info.get("baseDirectory") or "")
                        entry["location"] = "Projekt" if "/Plugins/" in directory.replace("\\", "/") and \
                            os.path.abspath(str(unreal.Paths.project_dir())).replace("\\", "/").lower() in os.path.abspath(directory).replace("\\", "/").lower() \
                            else ("Engine" if directory else "")
                        entry["experimental"] = "/Experimental/" in directory.replace("\\", "/")
                except ops.OpsError:
                    pass
                entries.append(entry)
            report["plugins"] = entries + [{"name": name, "enabled": name in enabled} for name in hits[12:]]
        else:
            report["hint"] = "Plugins finden: query (Wortteile, z. B. 'pcg' oder 'water'). Umschalten: operation=plugin."
    pending = context.get("pluginRestart")
    if pending:
        report["restartPending"] = pending
    return report


@ops.operation("project.plugin", "Schaltet ein Plugin für dieses Projekt ein oder aus (wirkt nach Neustart).")
def op_project_plugin(arguments, context):
    name = ops.text(arguments, "plugin") or ops.text(arguments, "name")
    if not name:
        raise ops.OpsError("unreal.plugin_required", "plugin fehlt (Name wie in project.read, z. B. PCGPrimitives).")
    enabled = ops.flag(arguments, "enabled", True)
    if enabled and name in REFUSED_PLUGINS:
        raise ops.OpsError("unreal.plugin_refused", f"{name} schaltet Missum nicht ein: {REFUSED_PLUGINS[name]}.")
    discovered = _plugin_list("ListDiscoveredPlugins")
    match = next((item for item in discovered if item == name), None) or \
        next((item for item in discovered if item.lower() == name.lower()), None)
    if match is None:
        close = [item for item in discovered if name.lower() in item.lower()][:12]
        raise ops.OpsError("unreal.plugin_unknown",
                           f"Kein Plugin {name}." + (f" Ähnlich: {', '.join(close)}." if close else
                                                     " Plugins aus Fab installiert unreal.project operation=fabInstall."))
    was = match in set(_plugin_list("ListEnabledPlugins"))
    if was == enabled:
        return {"plugin": match, "enabled": enabled, "changed": False, "restartRequired": False}
    toolsets.call_now(PLUGINS, "SetPluginEnabled", {"pluginName": match, "bEnabled": enabled})
    pending = context.setdefault("pluginRestart", [])
    pending.append({"plugin": match, "enabled": enabled})
    return {"plugin": match, "enabled": enabled, "changed": True, "restartRequired": True,
            "nextStep": "Wirkt nach einem Neustart: unreal.project operation=restart (speichert auf Wunsch), "
                        "danach unreal.connect."}


def _dirty_packages():
    dirty = []
    for getter in ("get_dirty_content_packages", "get_dirty_map_packages"):
        function = getattr(unreal.EditorLoadingAndSavingUtils, getter, None)
        if function is None:
            continue
        try:
            dirty.extend(str(package.get_name()) for package in (function() or []))
        except BaseException:
            continue
    return sorted(set(dirty))


@ops.operation("project.restart", "Beendet den Editor geordnet, damit Plugins wirken; unreal.connect startet ihn neu.")
def op_project_restart(arguments, context):
    dirty = _dirty_packages()
    save = ops.flag(arguments, "save", False)
    if dirty and not save:
        raise ops.OpsError("unreal.restart_unsaved",
                           f"Ungespeichert: {', '.join(dirty[:12])}. Mit save=true speichert Missum vorher alles, "
                           "oder zuerst unreal.level operation=save.")
    saved = []
    if dirty:
        unreal.EditorLoadingAndSavingUtils.save_dirty_packages(True, True)
        saved = dirty
        left = _dirty_packages()
        if left:
            raise ops.OpsError("unreal.restart_unsaved", f"Nicht gespeichert: {', '.join(left[:12])}; Neustart abgebrochen.")
    # Erst antworten, dann beenden: die Pumpe ruft quit_editor im nächsten Durchlauf.
    context["quitAt"] = time.monotonic() + 1.0
    return {"quitting": True, "saved": saved, "plugins": context.get("pluginRestart") or [],
            "nextStep": "Der Editor beendet sich jetzt. In etwa 10 s unreal.connect aufrufen: Missum startet ihn mit "
                        "derselben Karte neu."}


def _quit_when_due(context):
    due = context.get("quitAt")
    if due and time.monotonic() >= due:
        context.pop("quitAt", None)
        unreal.SystemLibrary.quit_editor()


ops.TICK_HANDLERS["projectQuit"] = _quit_when_due


# ---------------------------------------------------------------------------
# Fab
# ---------------------------------------------------------------------------

def _fab_results(value):
    if isinstance(value, dict):
        return value.get("results") or [], value.get("nextCursor")
    return [], None


def _slim(item):
    keep = ("listingId", "title", "seller", "listingType", "category", "free", "rating", "fabUrl", "installOptions",
            "engineVersions", "mature")
    slim = {key: item.get(key) for key in keep if item.get(key) not in (None, [], "")}
    if item.get("sellerId") == QUIXEL_SELLER:
        slim["megascans"] = True
    return slim


def _fab_job(context, operation_id, tool, payload, after, meta):
    """Startet ein (meist asynchrones) Fab-Werkzeug als Ablauf; after(value) formt das Ergebnis."""
    signed_out_ok = bool((meta or {}).pop("signedOutOk", False)) if meta else False

    def job():
        try:
            result = toolsets.start(FAB, tool, payload)
            record = context["operations"][operation_id]
            record["stage"] = f"Fab {tool}"
            while not toolsets.is_complete(result):
                yield 0.2
            value = toolsets.parse_value(result)
        except ops.OpsError as error:
            # Epics Toolset meldet eine fehlende Anmeldung als Fehler, nicht als Status.
            if "not signed in" not in str(error).lower():
                raise
            if not signed_out_ok:
                raise ops.OpsError("unreal.fab_signed_out", _signed_out_text())
            value = {"status": "not-signed-in"}
        if not signed_out_ok and isinstance(value, dict) \
                and str(value.get("status") or "").lower() in ("not-signed-in", "signed-out"):
            raise ops.OpsError("unreal.fab_signed_out", _signed_out_text())
        outcome = after(value)
        if hasattr(outcome, "__next__"):
            outcome = yield from outcome
        return outcome

    meta = dict(meta or {})
    meta.setdefault("timeout", 180.0)
    meta.setdefault("_timeoutCode", "unreal.fab_timeout")
    meta.setdefault("_timeoutMessage", "Fab antwortete nicht rechtzeitig.")
    try:
        return ui.start_job(context, operation_id, job(), meta)
    except ops.OpsError:
        raise


def _signed_out_text():
    return ("Im Editor ist niemand bei Fab angemeldet. Der Nutzer meldet sich selbst an: unreal.project "
            "operation=fabSignin öffnet dafür (nach Rückfrage beim Nutzer) die Epic-Anmeldung im Browser. Danach diesen Schritt wiederholen.")


def _check_signed_in(value):
    text = json.dumps(value, ensure_ascii=False).lower() if not isinstance(value, str) else value.lower()
    if "not signed in" in text or "sign in to fab" in text or "nobody is signed in" in text:
        raise ops.OpsError("unreal.fab_signed_out", _signed_out_text())


def _search_payload(arguments, mine=False):
    payload = {}
    keywords = ops.text(arguments, "query") or ops.text(arguments, "keywords")
    if keywords:
        payload["keywords"] = keywords
    count = int(ops.number(arguments, "count", 12) or 12)
    payload["count"] = max(1, min(24, count))
    for key, field in (("types", "listingTypes"), ("listingTypes", "listingTypes"), ("formats", "assetFormats"),
                       ("assetFormats", "assetFormats"), ("categories", "categories"), ("tags", "tags"),
                       ("licenses", "licenses"), ("sellers", "sellers")):
        value = _comma(arguments.get(key))
        if value:
            payload[field] = value
    types = payload.get("listingTypes", "")
    unknown = [item for item in types.split(",") if item and item not in FAB_LISTING_TYPES]
    if unknown:
        raise ops.OpsError("unreal.fab_filter", f"Unbekannte Listing-Typen {', '.join(unknown)}. "
                                                f"Bekannt: {', '.join(FAB_LISTING_TYPES)}.")
    if ops.flag(arguments, "megascans", False):
        payload["sellers"] = QUIXEL_SELLER
    if not mine and ops.flag(arguments, "free", False):
        payload["bFreeOnly"] = True
    if ops.text(arguments, "cursor"):
        payload["cursor"] = ops.text(arguments, "cursor")
    if ops.text(arguments, "sort"):
        payload["sortBy"] = ops.text(arguments, "sort")
    return payload


def _download_thumbs(items, directory, stem):
    """Lädt Vorschaubilder in einem Hintergrundfaden; das Ergebnis landet in der Liste files."""
    files = [None] * len(items)

    def work():
        for index, item in enumerate(items):
            url = str(item.get("thumbnailUrl") or "")
            host = re.sub(r"^https://([^/]+)/.*$", r"\1", url)
            if not url.startswith("https://") or host not in THUMB_HOSTS:
                continue
            extension = ".png" if url.lower().endswith(".png") else ".jpg"
            path = os.path.join(directory, f"{stem}-t{index + 1}{extension}")
            try:
                request = urllib.request.Request(url, headers={"User-Agent": "Missum-Unreal"})
                with urllib.request.urlopen(request, timeout=12) as response:
                    data = response.read(6 * 1024 * 1024)
                if data[:3] == b"\xff\xd8\xff" or data[:8] == b"\x89PNG\r\n\x1a\n":
                    with open(path, "wb") as stream:
                        stream.write(data)
                    files[index] = path
            except BaseException:
                files[index] = None

    thread = threading.Thread(target=work, name="missum-fab-thumbs", daemon=True)
    thread.start()
    return thread, files


def _sheet_after(context, arguments, items, mine):
    def finish(value):
        _check_signed_in(value)
        results, cursor = _fab_results(value)
        slim = [_slim(item) for item in results]
        report = {"query": ops.text(arguments, "query"), "results": slim, "count": len(slim),
                  "source": "Bibliothek" if mine else "Fab-Marktplatz"}
        if cursor:
            report["nextCursor"] = cursor
        if not slim:
            report["hint"] = ("Nichts gefunden. Weniger oder andere Wörter, types weglassen oder free=false."
                              if not mine else "Nichts in der Bibliothek. Im Marktplatz suchen: operation=fab.search.")
            return report
        if not ops.flag(arguments, "preview", True):
            return report
        root = ops.capture_root(context)
        if not root:
            report["previewError"] = "Kein Aufnahmeordner."
            return report
        output = arguments.get("outputPath") or os.path.join(root, "fab-" + uuid.uuid4().hex[:10] + ".png")
        stem = os.path.splitext(os.path.basename(output))[0]
        thread, files = _download_thumbs(results, os.path.dirname(output), stem)
        deadline = time.monotonic() + 25.0
        while thread.is_alive() and time.monotonic() < deadline:
            yield 0.2
        tiles = []
        for index, item in enumerate(slim):
            note = ("gratis" if item.get("free") else "") + (" · Megascans" if item.get("megascans") else "")
            tiles.append({"file": files[index] if index < len(files) else None,
                          "label": f"{index + 1} {item.get('title', '')}"[:60], "note": note.strip(" ·")})
        try:
            columns = min(4, len(tiles))
            views.compose_sheet(ops.current_world(), tiles, output, SHEET_TILE, SHEET_TILE_HEIGHT, columns, 1.0,
                                two_lines=True)
        finally:
            for path in files:
                if path:
                    try:
                        os.remove(path)
                    except OSError:
                        pass
        legend = "; ".join(f"{index + 1} = {item.get('title', '')}" for index, item in enumerate(slim))
        searched = ops.text(arguments, "query")
        wanted = (f" Gesucht wurde: „{searched}“" + (" (Megascans)" if ops.flag(arguments, "megascans", False) else "")
                  + "." if searched else "")
        report.update({"path": output, "bytes": os.path.getsize(output), "pictured": sum(1 for f in files if f),
                       "sightPrompt": "Das Bild ist ein Bogen mit Fab-Vorschaubildern (Werbebilder der Anbieter). "
                                      "Unter jeder Kachel stehen Nummer und Titel. Beschreibe je Nummer in einem Satz, "
                                      "was zu sehen ist (Art, Form, Farbe, Oberfläche, Stil) und ob es zur Suche passt; "
                                      "unterscheide 3D-Objekte (Pflanze, Stein, Mesh) von flachen Oberflächen/"
                                      f"Materialien.{wanted} Zuordnung: {legend}."})
        return report
    return finish


@ops.operation("fab.search", "Sucht im Fab-Marktplatz; optional Vorschaubogen der Treffer für die Sichtprüfung.")
def op_fab_search(arguments, context):
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    payload = _search_payload(arguments)
    return _fab_job(context, operation_id, "SearchFabListings", payload,
                    _sheet_after(context, arguments, [], False), {"command": "fab.search"})


@ops.operation("fab.library", "Durchsucht oder listet die eigene Fab-Bibliothek (braucht Anmeldung).")
def op_fab_library(arguments, context):
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    payload = _search_payload(arguments, mine=True)
    return _fab_job(context, operation_id, "SearchFabMyLibrary", payload,
                    _sheet_after(context, arguments, [], True), {"command": "fab.library"})


@ops.operation("fab.details", "Beschreibung, Lizenzen und Preise eines Fab-Eintrags (braucht Anmeldung).")
def op_fab_details(arguments, context):
    listing = ops.text(arguments, "listingId")
    if not listing:
        raise ops.OpsError("unreal.fab_listing_required", "listingId aus fab.search oder fab.library fehlt.")
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex

    def after(value):
        _check_signed_in(value)
        if isinstance(value, dict) and isinstance(value.get("description"), str):
            value["description"] = value["description"][:1500]
        return {"listing": value}

    return _fab_job(context, operation_id, "GetFabListingDetails", {"listingId": listing}, after,
                    {"command": "fab.details"})


@ops.operation("fab.signin", "Öffnet die Epic-Anmeldung für Fab im Browser des Nutzers.")
def op_fab_signin(arguments, context):
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex

    def after(value):
        return {"signin": value, "nextStep": "Der Nutzer meldet sich im geöffneten Browser selbst an. Danach den "
                                             "Fab-Schritt wiederholen; nie Zugangsdaten selbst eingeben."}

    return _fab_job(context, operation_id, "FabSignIn", {}, after, {"command": "fab.signin"})


def _game_packages():
    registry = unreal.AssetRegistryHelpers.get_asset_registry()
    found = set()
    for data in registry.get_assets_by_path("/Game", recursive=True) or []:
        found.add(str(data.package_name))
    return found


def _describe_new(packages):
    registry = unreal.AssetRegistryHelpers.get_asset_registry()
    listed = []
    for package in sorted(packages)[:200]:
        try:
            assets = registry.get_assets_by_package_name(package) or []
        except BaseException:
            assets = []
        kind = str(assets[0].asset_class_path.asset_name) if assets else ""
        listed.append({"path": package, "class": kind})
    order = {"StaticMesh": 0, "SkeletalMesh": 1, "MaterialInstanceConstant": 2, "Material": 3, "Blueprint": 4}
    listed.sort(key=lambda item: (order.get(item["class"], 9), item["path"]))
    return listed


@ops.operation("fab.install", "Installiert einen Fab-Eintrag (eigener oder gratis) und wartet auf die importierten Assets.")
def op_fab_install(arguments, context):
    listing = ops.text(arguments, "listingId")
    fmt = ops.text(arguments, "format") or ops.text(arguments, "assetFormat")
    if not listing or not fmt:
        raise ops.OpsError("unreal.fab_install_arguments",
                           "listingId und format (eine der installOptions aus fab.search/fab.library: assetFormat, "
                           "bei unreal-engine auch engineVersion und distributionMethod) angeben.")
    payload = {"listingId": listing, "assetFormat": fmt, "title": ops.text(arguments, "title") or listing}
    for key in ("engineVersion", "distributionMethod", "fileId"):
        if ops.text(arguments, key):
            payload[key] = ops.text(arguments, key)
    wait = max(0.0, min(480.0, float(ops.number(arguments, "wait", 120) or 0)))
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    before = _game_packages()
    started = time.monotonic()

    def after(value):
        _check_signed_in(value)
        status = str((value or {}).get("status") or "") if isinstance(value, dict) else ""
        report = {"install": value, "status": status}
        if status == "choose-file":
            report["nextStep"] = "Mehrere Dateien: eine fileId aus install.files wählen (oder den Nutzer fragen) und erneut aufrufen."
            return report
        kind = str(value.get("kind") or "") if isinstance(value, dict) else ""
        if kind == "plugin":
            context.setdefault("pluginRestart", []).append({"plugin": payload["title"], "enabled": True, "source": "Fab"})
            report["nextStep"] = ("Ein Code-Plugin wird ins Projekt geladen und wirkt erst nach einem Neustart: "
                                  "unreal.project operation=restart, danach unreal.connect.")
            return report
        if status not in ("handed-to-editor", "already-in-progress") or wait <= 0:
            report["nextStep"] = "Download läuft. unreal.project operation=fabStatus mit installId zeigt die neuen Assets."
            context.setdefault("fabInstalls", {})[operation_id] = {"before": before, "title": payload["title"],
                                                                   "startedAt": started}
            return report
        record = context["operations"][operation_id]
        record["stage"] = "Fab-Download und Import"
        last_count, stable_since = 0, None
        while time.monotonic() - started < wait:
            yield 2.0
            new = _game_packages() - before
            if new and len(new) == last_count:
                stable_since = stable_since or time.monotonic()
                if time.monotonic() - stable_since >= 6.0:
                    break
            else:
                stable_since = None
            last_count = len(new)
        new = _game_packages() - before
        report["imported"] = _describe_new(new)
        report["importedCount"] = len(new)
        if not new:
            context.setdefault("fabInstalls", {})[operation_id] = {"before": before, "title": payload["title"],
                                                                   "startedAt": started}
            report["installId"] = operation_id
            report["nextStep"] = (f"Nach {int(wait)} s noch nichts importiert. Später unreal.project operation=fabStatus "
                                  f"installId={operation_id}.")
        else:
            report["nextStep"] = ("Assets prüfen mit unreal.asset operation=preview (Pfade aus imported); Materialien "
                                  "anwenden mit unreal.material operation=assign oder unreal.landscape operation=material.")
        return report

    return _fab_job(context, operation_id, "InstallFabListing", payload, after,
                    {"command": "fab.install", "timeout": wait + 120.0, "title": payload["title"]})


@ops.operation("fab.status", "Fab-Anmeldung prüfen und neue Assets laufender Fab-Installationen zeigen.")
def op_fab_status(arguments, context):
    installs = context.get("fabInstalls") or {}
    install_id = ops.text(arguments, "installId")
    if install_id and install_id not in installs:
        raise ops.OpsError("unreal.fab_install_unknown", "Diese Installation kennt der Editor nicht (Neustart?).")
    chosen = {install_id: installs[install_id]} if install_id else installs
    report = []
    for key, entry in chosen.items():
        new = _game_packages() - entry["before"]
        report.append({"installId": key, "title": entry["title"], "seconds": int(time.monotonic() - entry["startedAt"]),
                       "importedCount": len(new), "imported": _describe_new(new)})
    if install_id or not toolsets.has_toolset(FAB):
        return {"installs": report}
    # Ohne installId beantwortet fabStatus auch die erste Frage vor jedem Fab-Schritt: ist jemand angemeldet?
    # Die eigene Bibliothek mit einem Treffer zu lesen ist der billigste Weg, den Epics Toolset dafür bietet.
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex

    def after(value):
        try:
            _check_signed_in(value)
            signed_in = not (isinstance(value, dict)
                             and str(value.get("status") or "").lower() in ("not-signed-in", "signed-out"))
        except ops.OpsError:
            signed_in = False
        result = {"installs": report, "signedIn": signed_in}
        if signed_in:
            result["nextStep"] = ("Angemeldet: fabLibrary zeigt die eigene Bibliothek, fabSearch den Katalog "
                                  "(megascans=true für Quixel-Oberflächen), fabInstall lädt ins Projekt.")
        else:
            result["nextStep"] = ("Niemand angemeldet. fabSearch geht trotzdem; für fabLibrary und fabInstall meldet sich "
                                  "der Nutzer selbst an (fabSignin öffnet den Browser, vorher fragen).")
        return result

    return _fab_job(context, operation_id, "SearchFabMyLibrary", {"count": 1}, after,
                    {"command": "fab.status", "signedOutOk": True})
