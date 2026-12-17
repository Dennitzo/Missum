# SPDX-License-Identifier: MIT
"""Spiel-Oberflächen (UMG): Menüs und HUDs aus einer Baumbeschreibung bauen, im Spiel ansehen und bedienen.

ui.create baut einen Widget Blueprint aus einem Baum (Panels, Buttons, Texte, Bilder …) mit Epics
UMGToolSet und setzt Eigenschaften und Slots direkt (Text, Schriftgröße, Farben, Anker, Größe,
Abstände). Klick-Aktionen werden als Blueprint-Logik geschrieben (Graph-DSL). ui.preview startet
das Spiel im Editor (PIE), zeigt das Widget und liefert ein Bildschirmfoto für die Sichtprüfung;
Buttons lassen sich danach mit unreal.ui operation=act wirklich anklicken. ui.attach zeigt das
Widget beim Spielstart (BeginPlay eines kleinen Actors in der Karte).
"""

import hashlib
import json
import os
import time
import uuid

import unreal

import unreal_graph as graphs
import unreal_ops as ops
import unreal_toolsets as toolsets
import unreal_ui as ui


UMG = "UMGToolSet"
DEFAULT_FOLDER = "/Game/MissumGenerated/UI"
TYPES = {
    "canvas": "CanvasPanel", "canvaspanel": "CanvasPanel", "vbox": "VerticalBox", "vertical": "VerticalBox",
    "verticalbox": "VerticalBox", "hbox": "HorizontalBox", "horizontal": "HorizontalBox",
    "horizontalbox": "HorizontalBox", "overlay": "Overlay", "border": "Border", "panel": "Border",
    "button": "Button", "text": "TextBlock", "textblock": "TextBlock", "label": "TextBlock", "image": "Image",
    "progress": "ProgressBar", "progressbar": "ProgressBar", "slider": "Slider", "checkbox": "CheckBox",
    "input": "EditableTextBox", "textbox": "EditableTextBox", "editabletextbox": "EditableTextBox",
    "spacer": "Spacer", "sizebox": "SizeBox", "size": "SizeBox", "scalebox": "ScaleBox", "scroll": "ScrollBox",
    "scrollbox": "ScrollBox", "grid": "UniformGridPanel", "uniformgrid": "UniformGridPanel",
    "combo": "ComboBoxString", "combobox": "ComboBoxString", "wrapbox": "WrapBox", "wrap": "WrapBox",
}
H_ALIGN = {"fill": "H_ALIGN_FILL", "left": "H_ALIGN_LEFT", "center": "H_ALIGN_CENTER", "right": "H_ALIGN_RIGHT"}
V_ALIGN = {"fill": "V_ALIGN_FILL", "top": "V_ALIGN_TOP", "center": "V_ALIGN_CENTER", "bottom": "V_ALIGN_BOTTOM"}
ANCHORS = {
    "top-left": (0, 0, 0, 0), "top": (0.5, 0, 0.5, 0), "top-right": (1, 0, 1, 0), "left": (0, 0.5, 0, 0.5),
    "center": (0.5, 0.5, 0.5, 0.5), "right": (1, 0.5, 1, 0.5), "bottom-left": (0, 1, 0, 1),
    "bottom": (0.5, 1, 0.5, 1), "bottom-right": (1, 1, 1, 1), "fill": (0, 0, 1, 1), "full": (0, 0, 1, 1),
    "top-stretch": (0, 0, 1, 0), "bottom-stretch": (0, 1, 1, 1),
}


# UE 5.9 hat das Plugin UMGToolSet entfernt: Dieselben Werkzeuge liegen im Engine-Subsystem
# WidgetBlueprintEditorSubsystem (AddWidget heißt dort CreateAndAddWidget, Klassen sind {refPath}),
# die Beschreibung eines Widgets liefert WidgetStaticAnalysisToolset.DescribeWidget.
UMG_SUBSYSTEM = "WidgetBlueprintEditorSubsystem"
UMG_ANALYSIS = "WidgetStaticAnalysisToolset"
CLASS_ARGUMENTS = ("parentClass", "widgetClass", "propertyClass")


def _require():
    if not toolsets.has_toolset(UMG) and not toolsets.has_toolset(UMG_SUBSYSTEM):
        raise ops.OpsError("unreal.ui_toolset_missing",
                           "Epics Widget-Werkzeuge sind nicht geladen (UE 5.8: Plugin UMGToolSet, ab UE 5.9: "
                           "WidgetBlueprintEditorSubsystem über ToolsetRegistry). Missum schaltet sie beim Editorstart ein.")


def _umg(tool, arguments=None):
    """Ruft ein Widget-Werkzeug mit den Namen aus UE 5.8 und übersetzt sie für UE 5.9."""
    arguments = dict(arguments or {})
    if toolsets.has_toolset(UMG):
        return toolsets.call_now(UMG, tool, arguments)
    for key in CLASS_ARGUMENTS:
        if isinstance(arguments.get(key), str):
            arguments[key] = {"refPath": arguments[key]}
    if tool == "GetWidgetDescription":
        arguments.setdefault("bIncludeFullDescription", True)
        return toolsets.call_now(UMG_ANALYSIS, "DescribeWidget", arguments)
    return toolsets.call_now(UMG_SUBSYSTEM, "CreateAndAddWidget" if tool == "AddWidget" else tool, arguments)


def _object(ref):
    path = ref.get("refPath") if isinstance(ref, dict) else str(ref or "")
    found = unreal.find_object(None, path) if path else None
    if found is None and path:
        found = unreal.load_object(None, path)
    return found


def _color(value, default=None):
    if value is None:
        return default
    if isinstance(value, str):
        text = value.strip().lstrip("#")
        if len(text) in (6, 8):
            parts = [int(text[index:index + 2], 16) / 255.0 for index in range(0, len(text), 2)]
            # Hex ist sRGB; UMG rechnet linear.
            linear = [((part + 0.055) / 1.055) ** 2.4 if part > 0.04045 else part / 12.92 for part in parts[:3]]
            return unreal.LinearColor(*linear, parts[3] if len(parts) > 3 else 1.0)
        raise ops.OpsError("unreal.ui_color", f"Farbe {value}: #RRGGBB, #RRGGBBAA oder [r, g, b, a] (0–1).")
    if isinstance(value, dict):
        value = [value.get("r", 0), value.get("g", 0), value.get("b", 0), value.get("a", 1)]
    parts = [float(part) for part in value] + [1.0] * 4
    return unreal.LinearColor(*parts[:4])


def _margin(value):
    if value is None:
        return None
    if isinstance(value, (int, float)):
        return unreal.Margin(float(value), float(value), float(value), float(value))
    parts = [float(part) for part in value]
    if len(parts) == 2:
        return unreal.Margin(parts[0], parts[1], parts[0], parts[1])
    parts = (parts + [0.0] * 4)[:4]
    return unreal.Margin(*parts)


def _enum(enum_type, table, value, name):
    key = table.get(str(value).lower())
    if key is None:
        raise ops.OpsError("unreal.ui_value", f"{name}={value}: erlaubt {', '.join(table)}.")
    return getattr(enum_type, key)


def _set(widget, prop, value, applied, refused, label):
    try:
        widget.set_editor_property(prop, value)
        applied.append(label)
    except BaseException as error:
        refused.append(f"{label}: {type(error).__name__}: {str(error)[:160]}")


def apply_props(widget, spec, applied, refused):
    kind = widget.get_class().get_name()
    if "text" in spec and kind in ("TextBlock", "EditableTextBox", "RichTextBlock"):
        _set(widget, "text" if kind != "EditableTextBox" else "hint_text" if spec.get("hint") else "text",
             str(spec["text"]), applied, refused, "text")
    if spec.get("hint") is not None and kind == "EditableTextBox":
        _set(widget, "hint_text", str(spec["hint"]), applied, refused, "hint")
    if kind == "TextBlock":
        if spec.get("fontSize") is not None or spec.get("bold") is not None:
            font = widget.get_editor_property("font")
            if spec.get("fontSize") is not None:
                font.size = float(spec["fontSize"])
            if spec.get("bold") is not None:
                font.typeface_font_name = "Bold" if spec.get("bold") else "Regular"
            _set(widget, "font", font, applied, refused, "font")
        if spec.get("color") is not None:
            _set(widget, "color_and_opacity", unreal.SlateColor(specified_color=_color(spec["color"])), applied, refused, "color")
        if spec.get("justify") is not None:
            table = {"left": "LEFT", "center": "CENTER", "right": "RIGHT"}
            _set(widget, "justification", getattr(unreal.TextJustify, table.get(str(spec["justify"]).lower(), "LEFT")),
                 applied, refused, "justify")
        if spec.get("wrap") is not None:
            _set(widget, "auto_wrap_text", bool(spec["wrap"]), applied, refused, "wrap")
    background = spec.get("background")
    if background is not None:
        if kind == "Border":
            _set(widget, "brush_color", _color(background), applied, refused, "background")
        elif kind == "Button":
            _set(widget, "background_color", _color(background), applied, refused, "background")
        elif kind == "Image":
            _set(widget, "color_and_opacity", _color(background), applied, refused, "background")
    if kind == "Image" and spec.get("texture"):
        texture = ops.load_asset(ops.resolve_asset_path(str(spec["texture"]), what="Textur"))
        if texture is None:
            refused.append(f"texture: {spec['texture']} nicht gefunden")
        else:
            brush = widget.get_editor_property("brush")
            brush.set_editor_property("resource_object", texture)
            if spec.get("size"):
                brush.set_editor_property("image_size", unreal.Vector2D(*[float(part) for part in spec["size"][:2]]))
            _set(widget, "brush", brush, applied, refused, "texture")
    if kind == "Border" and spec.get("padding") is not None:
        _set(widget, "padding", _margin(spec["padding"]), applied, refused, "padding")
    if kind == "ProgressBar":
        if spec.get("percent") is not None:
            _set(widget, "percent", float(spec["percent"]), applied, refused, "percent")
        if spec.get("fillColor") is not None:
            _set(widget, "fill_color_and_opacity", _color(spec["fillColor"]), applied, refused, "fillColor")
    if kind == "Slider" and spec.get("value") is not None:
        _set(widget, "value", float(spec["value"]), applied, refused, "value")
    if kind == "CheckBox" and spec.get("checked") is not None:
        _set(widget, "checked_state", unreal.CheckBoxState.CHECKED if spec["checked"] else unreal.CheckBoxState.UNCHECKED,
             applied, refused, "checked")
    if kind == "SizeBox":
        if spec.get("width") is not None:
            _set(widget, "width_override", float(spec["width"]), applied, refused, "width")
            _set(widget, "override_width_override", True, [], refused, "width")
        if spec.get("height") is not None:
            _set(widget, "height_override", float(spec["height"]), applied, refused, "height")
            _set(widget, "override_height_override", True, [], refused, "height")
    if kind == "ComboBoxString" and isinstance(spec.get("options"), list):
        _set(widget, "default_options", [str(item) for item in spec["options"]], applied, refused, "options")
    if spec.get("visible") is False:
        _set(widget, "visibility", unreal.SlateVisibility.COLLAPSED, applied, refused, "visible")
    if spec.get("tooltip"):
        _set(widget, "tool_tip_text", str(spec["tooltip"]), applied, refused, "tooltip")
    if spec.get("opacity") is not None:
        _set(widget, "render_opacity", float(spec["opacity"]), applied, refused, "opacity")


def apply_slot(slot, spec, applied, refused):
    if slot is None or not spec:
        return
    kind = slot.get_class().get_name()
    try:
        if kind == "CanvasPanelSlot":
            anchors = spec.get("anchor", "top-left")
            values = ANCHORS.get(str(anchors).lower()) if isinstance(anchors, str) else tuple(anchors)
            if values is None:
                raise ops.OpsError("unreal.ui_value", f"anchor={anchors}: {', '.join(ANCHORS)} oder [minX, minY, maxX, maxY].")
            slot.set_anchors(unreal.Anchors(minimum=unreal.Vector2D(values[0], values[1]),
                                            maximum=unreal.Vector2D(values[2], values[3])))
            stretched = values[0] != values[2] or values[1] != values[3]
            align = spec.get("alignment")
            if align is None and not stretched:
                align = [values[0], values[1]]
            if align is not None:
                slot.set_alignment(unreal.Vector2D(float(align[0]), float(align[1])))
            if stretched:
                slot.set_offsets(_margin(spec.get("margin", 0)))
            else:
                position = spec.get("position") or [0, 0]
                slot.set_position(unreal.Vector2D(float(position[0]), float(position[1])))
                if spec.get("size"):
                    slot.set_size(unreal.Vector2D(float(spec["size"][0]), float(spec["size"][1])))
            if spec.get("autoSize") is not None:
                slot.set_auto_size(bool(spec["autoSize"]))
            if spec.get("z") is not None:
                slot.set_z_order(int(spec["z"]))
            applied.append("slot")
            return
        if spec.get("padding") is not None and hasattr(slot, "set_padding"):
            slot.set_padding(_margin(spec["padding"]))
        if spec.get("hAlign") is not None and hasattr(slot, "set_horizontal_alignment"):
            slot.set_horizontal_alignment(_enum(unreal.HorizontalAlignment, H_ALIGN, spec["hAlign"], "hAlign"))
        if spec.get("vAlign") is not None and hasattr(slot, "set_vertical_alignment"):
            slot.set_vertical_alignment(_enum(unreal.VerticalAlignment, V_ALIGN, spec["vAlign"], "vAlign"))
        if spec.get("fill") is not None and hasattr(slot, "set_size"):
            size = unreal.SlateChildSize()
            if str(spec["fill"]).lower() == "auto":
                size.size_rule = unreal.SlateSizeRule.AUTOMATIC
            else:
                size.size_rule = unreal.SlateSizeRule.FILL
                size.value = float(spec["fill"])
            slot.set_size(size)
        if kind == "UniformGridSlot":
            if spec.get("row") is not None:
                slot.set_row(int(spec["row"]))
            if spec.get("column") is not None:
                slot.set_column(int(spec["column"]))
        applied.append("slot")
    except ops.OpsError:
        raise
    except BaseException as error:
        refused.append(f"slot: {type(error).__name__}: {str(error)[:160]}")


ACTION_HELP = ("Aktionen: print:Text, quit, close (Menü schließen, Spiel steuern), open:Kartenname, show:Widget, "
               "hide:Widget, toggle:Widget, text:Widget=Neuer Text, dsl:(Rohcode der Graph-DSL).")


def _action_dsl(action, blueprint_name):
    action = str(action or "").strip()

    def widget(name):
        # Widgets des eigenen Baums sind Member-Variablen: die DSL liest sie über den Getter-Knoten.
        return f"(Variables|{blueprint_name}|Get{name.strip()})"

    head, _, rest = action.partition(":")
    head = head.lower()
    quoted = json.dumps(rest, ensure_ascii=False)
    if graphs.dsl_dialect() == "reference":
        return _action_dsl_reference(head, rest, quoted, action)
    if head == "print":
        return f"(Development|PrintString {quoted})"
    if head == "quit":
        return "(Game|QuitGame)"
    if head == "close":
        return ("(bind pc (Widget|GetOwningPlayer))\n"
                "  (Widget|RemovefromParent)\n"
                "  (Input|SetInputModeGameOnly pc)\n"
                "  (Class|PlayerController|SetShowMouseCursor :self pc :bShowMouseCursor false)")
    if head == "open":
        return f"(Game|OpenLevel(byName) :LevelName {quoted})"
    if head in ("show", "hide"):
        visibility = "Visible" if head == "show" else "Collapsed"
        return f"(Widget|SetVisibility {widget(rest)} \"{visibility}\")"
    if head == "toggle":
        return (f"(bind target {widget(rest)})\n"
                f"  (if (Widget|IsVisible target)\n"
                f"    (Widget|SetVisibility target \"Collapsed\")\n"
                f"    (else (Widget|SetVisibility target \"Visible\")))")
    if head == "text":
        name, _, value = rest.partition("=")
        return f"(Widget|SetText(Text) {widget(name)} {json.dumps(value, ensure_ascii=False)})"
    if head == "dsl":
        return rest
    raise ops.OpsError("unreal.ui_action_unknown", f"Unbekannte Aktion {action}. {ACTION_HELP}")


_BIND_COUNTER = [0]


def _action_dsl_reference(head, rest, quoted, action):
    """Dieselben Aktionen in der DSL ab UE 5.9: Namen in Backticks, Aufrufe als Owner.Member.
    Ein gebundener Name gilt für das ganze Ereignis, deshalb bekommt jede Bindung eine eigene Nummer."""
    _BIND_COUNTER[0] += 1
    local = f"_m{_BIND_COUNTER[0]}"

    def widget(name):
        return f"(`self.{name.strip()}`)"

    if head == "print":
        return f"(`KismetSystemLibrary.PrintString` {quoted})"
    if head == "quit":
        return "(`KismetSystemLibrary.QuitGame` null)"
    if head == "close":
        return (f"(bind {local} (`self.GetOwningPlayer`))\n"
                "  (`self.RemoveFromParent`)\n"
                f"  (`WidgetBlueprintLibrary.SetInputMode_GameOnly` {local})\n"
                f"  (set `PlayerController.bShowMouseCursor` {local} false)")
    if head == "open":
        return f"(`GameplayStatics.OpenLevel` {quoted})"
    if head in ("show", "hide"):
        visibility = "Visible" if head == "show" else "Collapsed"
        return f"(`Widget.SetVisibility` {widget(rest)} \"{visibility}\")"
    if head == "toggle":
        return (f"(bind {local} {widget(rest)})\n"
                f"  (if (`Widget.IsVisible` {local})\n"
                f"    (`Widget.SetVisibility` {local} \"Collapsed\")\n"
                f"    (else (`Widget.SetVisibility` {local} \"Visible\")))")
    if head == "text":
        name, _, value = rest.partition("=")
        return f"(`TextBlock.SetText` {widget(name)} {json.dumps(value, ensure_ascii=False)})"
    if head == "dsl":
        return rest
    raise ops.OpsError("unreal.ui_action_unknown", f"Unbekannte Aktion {action}. {ACTION_HELP}")


@ops.operation("ui.create", "Baut einen Widget Blueprint (Menü, HUD) aus einer Baumbeschreibung mit Aktionen.")
def op_ui_create(arguments, context):
    _require()
    tree = arguments.get("tree") or arguments.get("root")
    if not isinstance(tree, dict):
        raise ops.OpsError("unreal.ui_tree_missing", "tree fehlt: {type, name, children, slot, …}. Beispiel: "
                                                    "{type:canvas, children:[{type:vbox, slot:{anchor:center}, children:[…]}]}.")
    name = ops.text(arguments, "name") or "WBP_Menu"
    safe = "".join(char if char.isalnum() or char == "_" else "_" for char in name)
    folder = (ops.text(arguments, "folder") or DEFAULT_FOLDER).rstrip("/")
    asset_path = f"{folder}/{safe}"
    if unreal.EditorAssetLibrary.does_asset_exist(asset_path):
        if not ops.flag(arguments, "replace", True):
            raise ops.OpsError("unreal.asset_exists", f"{asset_path} existiert schon.")
        unreal.EditorAssetLibrary.delete_asset(asset_path)
    created = _umg("CreateWidgetBlueprint", {"folderPath": folder, "assetName": safe,
                                                              "parentClass": "/Script/UMG.UserWidget"})
    if not created:
        raise ops.OpsError("unreal.ui_create_failed", f"{asset_path} ließ sich nicht anlegen.")
    blueprint_ref = created if isinstance(created, dict) else {"refPath": str(created)}
    summary, applied, refused, events = [], [], [], []
    names = set()

    def add(spec, parent_ref, depth, index):
        raw_type = str(spec.get("type") or "").strip()
        type_name = TYPES.get(raw_type.lower().replace("_", "").replace("-", ""), raw_type)
        if not type_name:
            raise ops.OpsError("unreal.ui_type_missing", "Ein Element ohne type.")
        widget_class = type_name if type_name.startswith("/") else f"/Script/UMG.{type_name}"
        base = str(spec.get("name") or f"{type_name}_{index}")
        widget_name = "".join(char if char.isalnum() or char == "_" else "_" for char in base)
        while widget_name in names:
            widget_name += "_1"
        names.add(widget_name)
        info = _umg("AddWidget", {"widgetBlueprint": blueprint_ref, "widgetClass": widget_class,
                                                    "widgetDisplayName": widget_name, "parentWidget": parent_ref,
                                                    "childIndex": -1})
        if not isinstance(info, dict) or not isinstance(info.get("widget"), dict):
            raise ops.OpsError("unreal.ui_add_failed", f"{type_name} {widget_name} wurde nicht angelegt: {str(info)[:200]}")
        widget = _object(info["widget"])
        own_applied, own_refused = [], []
        apply_props(widget, spec, own_applied, own_refused)
        apply_slot(_object(info.get("slot")) if isinstance(info.get("slot"), dict) else None, spec.get("slot") or {},
                   own_applied, own_refused)
        if spec.get("variable") or spec.get("onClick"):
            try:
                _umg("ToggleWidgetAsVariable", {"widgetBlueprint": blueprint_ref,
                                                                  "widget": info["widget"], "bIsVariable": True})
            except ops.OpsError:
                pass
        summary.append("  " * depth + f"{type_name} {widget_name}" + (f' "{spec.get("text")}"' if spec.get("text") else ""))
        applied.extend(f"{widget_name}.{item}" for item in own_applied)
        refused.extend(f"{widget_name}.{item}" for item in own_refused)
        if spec.get("onClick"):
            events.append((widget_name, type_name, spec["onClick"]))
        children = spec.get("children") or []
        if type_name == "Button" and spec.get("text") and not children:
            children = [{"type": "text", "name": widget_name + "_Text", "text": spec["text"],
                         "fontSize": spec.get("fontSize", 22), "color": spec.get("color", "#FFFFFF"),
                         "justify": "center"}]
        for child_index, child in enumerate(children):
            if isinstance(child, dict):
                add(child, info["widget"], depth + 1, child_index)

    add(tree, None, 0, 0)
    # Aktionen: auf Ziel-Widgets wird über Variablen zugegriffen, also müssen sie Variablen sein.
    variables = set()
    for _, _, actions in events:
        for action in (actions if isinstance(actions, list) else [actions]):
            target = str(action).partition(":")[2].split("=")[0].strip()
            if str(action).lower().startswith(("show:", "hide:", "toggle:", "text:")) and target in names:
                variables.add(target)
    for target in sorted(variables):
        if True:
            path = blueprint_ref["refPath"].rsplit(".", 1)[0] + "." + blueprint_ref["refPath"].rsplit(".", 1)[1] + ":WidgetTree." + target
            try:
                _umg("ToggleWidgetAsVariable", {"widgetBlueprint": blueprint_ref,
                                                                  "widget": {"refPath": path}, "bIsVariable": True})
            except ops.OpsError as error:
                refused.append(f"{target}: nicht als Variable nutzbar ({error.message[:120]})")
    blueprint = unreal.load_asset(asset_path)
    wired = []
    if events:
        for widget_name, type_name, action in events:
            event_name = "OnClicked" if type_name == "Button" else "OnCheckStateChanged" if type_name == "CheckBox" \
                else "OnValueChanged"
            _umg("BindToEventProperty", {"widgetBlueprint": blueprint_ref, "eventName": event_name,
                                                           "propertyName": widget_name,
                                                           "propertyClass": f"/Script/UMG.{type_name}"})
            actions = action if isinstance(action, list) else [action]
            body = "\n  ".join(_action_dsl(item, safe) for item in actions)
            code = (f"(event `self.{widget_name}.{event_name}`\n  {body})" if graphs.dsl_dialect() == "reference"
                    else f"(event {event_name}({widget_name})\n  {body})")
            try:
                graphs.write_dsl(blueprint, graphs.find_graph(blueprint, ""), code)
                wired.append(f"{widget_name}.{event_name}: {', '.join(str(item) for item in actions)}")
            except ops.OpsError as error:
                refused.append(f"{widget_name}.{event_name}: {error.message[:300]}")
    compiled = _umg("CompileWidgetBlueprint", {"widgetBlueprint": blueprint_ref})
    unreal.EditorAssetLibrary.save_loaded_asset(blueprint)
    ops.forget_asset_names()
    ok = compiled is True or (isinstance(compiled, dict) and compiled.get("returnValue", compiled.get("success", True)) is not False)
    report = {"assetPath": asset_path, "widgetClass": asset_path + "." + safe + "_C", "tree": summary,
              "applied": len(applied), "events": wired, "compiled": ok}
    if not ok:
        report["compileErrors"] = compiled
    if refused:
        report["refused"] = refused[:30]
    unwired = [name for name, _, _ in events if not any(item.startswith(name + ".") for item in wired)]
    if unwired:
        # Ein Button ohne Logik sieht im Bild richtig aus und tut beim Klick nichts; deshalb laut melden.
        report["complete"] = False
        report["buttonsWithoutLogic"] = unwired
        report["warning"] = ("Diese Buttons haben keine Klick-Logik: " + ", ".join(unwired)
                             + ". Gründe stehen in refused; onClick anpassen und create mit replace=true wiederholen.")
    report["nextStep"] = ("Ansehen und bedienen: unreal.ui operation=preview widget=" + asset_path
                          + " (Spiel im Editor, Bildschirmfoto, danach Buttons mit unreal.ui operation=act klicken). "
                            "Beim Spielstart zeigen: operation=attach.")
    return report


@ops.operation("ui.read", "Widget Blueprints eines Ordners oder Aufbau eines Widgets.")
def op_ui_read(arguments, context):
    _require()
    path = ops.text(arguments, "widget") or ops.text(arguments, "assetPath")
    if not path:
        listed = _umg("ListWidgetBlueprints", {"folderPath": ops.text(arguments, "folder") or "/Game"})
        return {"widgets": listed}
    resolved = ops.resolve_asset_path(path, what="Widget Blueprint")
    asset = ops.load_asset(resolved)
    if asset is None:
        raise ops.OpsError("unreal.asset_unknown", f"{path} nicht gefunden.")
    description = _umg("GetWidgetDescription", {"widgetBlueprint": {"refPath": asset.get_path_name()},
                                                                   "startWidget": None, "maxDepth": 12})
    text = description.get("description") if isinstance(description, dict) else description
    if isinstance(description, dict) and not text:
        text = description.get("Description") or json.dumps(description, ensure_ascii=False)[:6000]
    report = {"assetPath": resolved, "description": str(text)[:8000]}
    try:
        report["graph"] = graphs.read_dsl(graphs.find_graph(asset, ""))[:4000]
    except BaseException:
        pass
    return report


def _widget_class(arguments):
    path = ops.text(arguments, "widget") or ops.text(arguments, "assetPath")
    if not path:
        raise ops.OpsError("unreal.ui_widget_required", "widget fehlt (Pfad des Widget Blueprints aus ui.create).")
    resolved = ops.resolve_asset_path(path, what="Widget Blueprint")
    asset = ops.load_asset(resolved)
    if asset is None:
        raise ops.OpsError("unreal.asset_unknown", f"{path} nicht gefunden.")
    generated = unreal.load_object(None, asset.get_path_name() + "_C")
    if generated is None:
        raise ops.OpsError("unreal.ui_not_compiled", f"{resolved} ist nicht kompiliert.")
    return resolved, generated


def _level_editor():
    return unreal.get_editor_subsystem(unreal.LevelEditorSubsystem)


def _game_world():
    try:
        return unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_game_world()
    except BaseException:
        return None


GAME_SHOT_NOTE = [""]


def _game_shot(output_path):
    """UE 5.9: Spielbild samt UMG über SceneCaptureToolset.CaptureGameViewport. Das Slate-Bildschirmfoto zeigt dort
    nur noch die Widgets auf weißem Grund, ohne Szene und ohne halbtransparente Flächen. None, wenn es das nicht gibt."""
    try:
        captured = toolsets.capture_game_viewport(1920)
    except BaseException as error:
        GAME_SHOT_NOTE[0] = f"CaptureGameViewport: {str(error)[:300]}"
        return None
    GAME_SHOT_NOTE[0] = ""
    if captured is None:
        return None
    raw = captured[0]
    os.makedirs(os.path.dirname(output_path), exist_ok=True)
    with open(output_path, "wb") as stream:
        stream.write(raw)
    return {"path": output_path, "bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest(), "route": "CaptureGameViewport"}


def show_blueprint(resolved, generated, ui_only=True):
    """Ein kleiner Actor-Blueprint, der das Widget bei BeginPlay erzeugt und in den Viewport legt."""
    name = "BP_Show_" + resolved.rpartition("/")[2]
    folder = resolved.rpartition("/")[0]
    path = f"{folder}/{name}"
    blueprint = unreal.load_asset(path) if unreal.EditorAssetLibrary.does_asset_exist(path) else None
    if blueprint is None:
        factory = unreal.BlueprintFactory()
        factory.set_editor_property("parent_class", unreal.Actor)
        blueprint = unreal.AssetToolsHelpers.get_asset_tools().create_asset(name, folder, unreal.Blueprint, factory)
    graph = graphs.find_graph(blueprint, "")
    lines = ["(bind pc (Game|GetPlayerController 0))",
             f'(bind w (UserInterface|CreateWidget :Class "{generated.get_path_name()}" :OwningPlayer pc))',
             "(UserInterface|Viewport|AddtoViewport :self w)"]
    if ui_only:
        lines += ["(Input|SetInputModeUIOnly pc :InWidgetToFocus w)",
                  "(Class|PlayerController|SetShowMouseCursor :self pc :bShowMouseCursor true)"]
    reference = graphs.dsl_dialect() == "reference"
    if reference:
        lines = ["(bind _pc (`GameplayStatics.GetPlayerController` 0))",
                 f'(bind _menu (`|CreateWidget` "{generated.get_path_name()}" _pc))',
                 "(`UserWidget.AddToViewport` _menu 0)"]
        if ui_only:
            lines += ["(`WidgetBlueprintLibrary.SetInputMode_UIOnlyEx` _pc _menu)",
                      "(set `PlayerController.bShowMouseCursor` _pc true)"]
    body = "\n  ".join(lines)
    # Den Ereigniskopf so schreiben, wie der Graph ihn selbst nennt (z. B. "EventBeginPlay"); ein anderer Name
    # wird still angenommen, ohne dass Logik im Ereignis landet.
    existing = graphs.read_dsl(graph)
    heads = [line.strip()[len("(event "):].split(")")[0].split(" (")[0].strip()
             for line in existing.splitlines() if line.strip().startswith("(event ") and "BeginPlay" in line]
    errors = []
    for event in (["`self.ReceiveBeginPlay`"] if reference else heads + ["EventBeginPlay", "Game|EventBeginPlay"]):
        try:
            written = graphs.write_dsl(blueprint, graph, f"(event {event}\n  {body})")
        except ops.OpsError as error:
            errors.append(error.message[:300])
            continue
        if "CreateWidget" in written:
            break
        errors.append(f"{event}: Logik kam nicht an")
    else:
        raise ops.OpsError("unreal.ui_attach_failed", "BeginPlay-Logik ließ sich nicht schreiben: " + " | ".join(errors))
    unreal.BlueprintEditorLibrary.compile_blueprint(blueprint)
    unreal.EditorAssetLibrary.save_loaded_asset(blueprint)
    return path, blueprint, graph


def _press(world, name):
    """Löst das Klick-Ereignis eines Buttons (oder Umschalten einer Checkbox) in den Spiel-Widgets aus."""
    for widget in unreal.WidgetLibrary.get_all_widgets_of_class(world, unreal.UserWidget, False):
        try:
            target = widget.get_editor_property(name)
        except BaseException:
            target = None
        if target is None:
            found = press_label(name)
            if found:
                return {**found, "kind": "Beschriftung"}
            continue
        kind = target.get_class().get_name()
        if isinstance(target, unreal.Button):
            target.on_clicked.broadcast()
        elif isinstance(target, unreal.CheckBox):
            checked = not target.is_checked()
            target.set_is_checked(checked)
            target.on_check_state_changed.broadcast(checked)
        else:
            raise ops.OpsError("unreal.ui_press_kind", f"{name} ist ein {kind}; press löst Buttons und Checkboxen aus.")
        return {"pressed": name, "in": widget.get_class().get_name().removesuffix("_C"), "kind": kind}
    raise ops.OpsError("unreal.ui_press_unknown", f"Kein laufendes Widget hat ein Element {name} (Name aus ui.create, "
                                                  "als Variable markiert). Ist das Spiel gestartet?")


def _children(widget):
    try:
        return list(widget.get_all_children()) if isinstance(widget, unreal.PanelWidget) else \
            ([widget.get_content()] if hasattr(widget, "get_content") and widget.get_content() else [])
    except BaseException:
        return []


def _label(widget):
    texts = []
    stack = [widget]
    while stack:
        current = stack.pop()
        if isinstance(current, unreal.TextBlock):
            texts.append(str(current.get_text()))
        stack.extend(_children(current))
    return " ".join(texts).strip()


def press_label(label):
    """Sucht in den laufenden Spiel-Widgets einen Button mit dieser Beschriftung und löst ihn aus."""
    world = _game_world()
    if world is None or not label:
        return None
    wanted = " ".join(str(label).lower().split())
    # Der Widget-Baum ist in Python geschützt; Buttons der Spielwelt findet der Objekt-Iterator.
    for kind in (unreal.Button, unreal.CheckBox):
        for current in unreal.ObjectIterator(kind):
            try:
                if current.get_world() != world or not current.is_visible():
                    continue
            except BaseException:
                continue
            if " ".join(_label(current).lower().split()) == wanted or current.get_name().lower() == wanted:
                instance = current.get_typed_outer(unreal.UserWidget)
                if isinstance(current, unreal.Button):
                    current.on_clicked.broadcast()
                else:
                    checked = not current.is_checked()
                    current.set_is_checked(checked)
                    current.on_check_state_changed.broadcast(checked)
                return {"pressed": current.get_name(),
                        "in": instance.get_class().get_name().removesuffix("_C") if instance else ""}
    return None


ui.GAME_PRESS["press"] = press_label


def _names_list(value):
    if isinstance(value, str):
        return [value] if value.strip() else []
    return [str(item) for item in value or [] if str(item).strip()]


def _game_actor(world, wanted):
    """Actor der laufenden Spielwelt nach Outliner-Namen oder Objektnamen (die Spielwelt ist eine Kopie)."""
    key = str(wanted).strip().lower()
    actors = unreal.GameplayStatics.get_all_actors_of_class(world, unreal.Actor)
    for actor in actors:
        if actor.get_actor_label().lower() == key:
            return actor
    for actor in actors:
        if actor.get_name().lower() == key:
            return actor
    raise ops.OpsError("unreal.actor_missing", f"{wanted} gibt es in der laufenden Spielwelt nicht.")


def _observe(world, labels):
    """Spielrelevanter Zustand: Ort, Sichtbarkeit, Licht und eigene Blueprint-Variablen."""
    states = {}
    for label in labels:
        try:
            actor = _game_actor(world, label)
        except ops.OpsError:
            states[label] = None
            continue
        location = actor.get_actor_location()
        state = {"location": [round(location.x), round(location.y), round(location.z)],
                 "hiddenInGame": bool(actor.get_editor_property("hidden"))}
        root = actor.get_editor_property("root_component")
        if root is not None:
            state["rootVisible"] = bool(root.is_visible())
        light = actor.get_component_by_class(unreal.LightComponent)
        if light is not None:
            state["lightVisible"] = bool(light.is_visible())
            state["intensity"] = round(float(light.get_editor_property("intensity")), 1)
        try:
            variables = ops.blueprint_instance_variables(actor)
        except BaseException:
            variables = {}
        if variables:
            state["variables"] = variables
        states[label] = state
    return states


def _move_player(world, target):
    """Stellt die Spielfigur an einen Actor (löst dort Überlappungen aus), Blick bleibt."""
    pawn = unreal.GameplayStatics.get_player_pawn(world, 0)
    actor = _game_actor(world, target)
    location = actor.get_actor_location()
    goal = unreal.Vector(location.x, location.y, location.z + 100.0)
    stand_in = None
    if pawn is None:
        # Ohne PlayerStart setzt das GameMode die Figur bei (0,0,0) ab; steckt der Punkt im Gelände,
        # scheitert das Spawnen still. Die Figur des GameModes direkt am Ziel neu starten.
        controller = unreal.GameplayStatics.get_player_controller(world, 0)
        mode = unreal.GameplayStatics.get_game_mode(world)
        if controller is not None and mode is not None:
            try:
                mode.restart_player_at_transform(controller, unreal.Transform(goal))
                pawn = unreal.GameplayStatics.get_player_pawn(world, 0)
                stand_in = "restart"
            except BaseException:
                pawn = None
    if pawn is None:
        mode = unreal.GameplayStatics.get_game_mode(world)
        raise ops.OpsError("unreal.pawn_missing",
                           "Im Spiel gibt es keine Spielfigur. GameMode: "
                           + (mode.get_class().get_path_name() if mode is not None else "keiner")
                           + ". Die Karte braucht einen GameMode mit Default Pawn (World Settings) oder einen PlayerStart.")
    pawn.set_actor_location(goal, False, True)
    reached = pawn.get_actor_location()
    report = {"pawn": pawn.get_class().get_name(), "target": actor.get_actor_label(),
              "at": [round(reached.x), round(reached.y), round(reached.z)]}
    if stand_in:
        report["note"] = ("Beim Spielstart entstand keine Spielfigur (kein PlayerStart, Ursprung im Gelände?); "
                          "sie wurde am Ziel neu gestartet. Für echte Spielstarts einen PlayerStart setzen.")
    return report


@ops.operation("ui.preview", "Startet das Spiel im Editor, zeigt das Widget und macht ein Bildschirmfoto (stop=true beendet).")
def op_ui_preview(arguments, context):
    ui.require()
    if ops.flag(arguments, "stop", False):
        if _game_world() is not None:
            _level_editor().editor_request_end_play()
        return {"stopped": True, "note": "Der Vorschau-Actor wird nach dem Spielende aus der Karte entfernt."}
    resolved, generated = _widget_class(arguments) if (ops.text(arguments, "widget") or ops.text(arguments, "assetPath")) \
        else (None, None)
    output_path = ui.check_output_path(arguments, context)
    operation_id = ops.text(arguments, "operationId") or uuid.uuid4().hex
    record = {"command": "ui.preview", "timeout": 90.0, "_timeoutCode": "unreal.pie_timeout",
              "_timeoutMessage": "Das Spiel im Editor startete nicht rechtzeitig."}

    def job():
        record_ref = context["operations"][operation_id]
        record_ref["stage"] = "Spiel im Editor starten"
        temporary = None
        if _game_world() is None:
            # Was vor dem Spiel schon bedienbar war, gehört zum Editor; neu dazu kommen Spiel-UI und PIE-Leiste.
            context["uiPreviewBefore"] = {node["ref"] for node in ui.snapshot(context)}
        if generated is not None and _game_world() is None:
            # Der Vorschau-Actor steht nur für den Start in der Karte: die Spielwelt ist eine Kopie.
            _, show, _ = show_blueprint(resolved, generated, ops.flag(arguments, "mouse", True))
            temporary = unreal.get_editor_subsystem(unreal.EditorActorSubsystem).spawn_actor_from_object(
                show, unreal.Vector(0, 0, 0))
            temporary.set_actor_label("MissumUIPreview")
        if _game_world() is None:
            _level_editor().editor_request_begin_play()
        started = time.monotonic()
        world = None
        while time.monotonic() - started < 60.0:
            yield 0.5
            world = _game_world()
            if world is not None and unreal.GameplayStatics.get_player_controller(world, 0) is not None:
                break
        if temporary is not None:
            # Während des Spiels darf der Editor nichts löschen; aufgeräumt wird nach dem Spielende.
            context["uiPreviewCleanup"] = True
        if world is None:
            raise ops.OpsError("unreal.pie_failed", "Das Spiel im Editor lief nicht an (Ausgabeprotokoll prüfen).")
        watched = _names_list(arguments.get("observe"))
        observed_before = _observe(world, watched) if watched else None
        moved = None
        if ops.text(arguments, "moveTo"):
            # Die Spielfigur entsteht oft erst einige Frames nach dem Controller.
            waited = time.monotonic()
            while unreal.GameplayStatics.get_player_pawn(world, 0) is None and time.monotonic() - waited < 5.0:
                yield 0.3
            moved = _move_player(world, ops.text(arguments, "moveTo"))
        pressed = []
        for name in _names_list(arguments.get("press")):
            yield 0.3
            pressed.append(_press(world, str(name)))
        yield float(ops.number(arguments, "settle", 1.0) or 1.0)
        logic = {}
        if moved is not None:
            logic["moved"] = moved
        if watched and _game_world() is not None:
            logic["observed"] = {"before": observed_before, "after": _observe(world, watched)}
            logic["changed"] = [label for label in observed_before
                                if observed_before[label] != logic["observed"]["after"].get(label)]
        if _game_world() is None:
            return {"widget": resolved, "playing": False, "pressed": pressed, **logic,
                    "note": "Das Spiel endete nach der Aktion (z. B. quit)."}
        record_ref["stage"] = "Bildschirmfoto"
        if ui.ensure_observer(context):
            yield 0.4
        if not ops.flag(arguments, "fullEditor", False) and ui.close_content_drawer(context):
            yield 0.4
        nodes = ui.snapshot(context)
        # Was im Spiel bedienbar ist: Elemente, die es vor dem Spielstart nicht gab, mit refs für unreal.editor act.
        before = context.get("uiPreviewBefore") or set()
        fresh = [node for node in nodes if node["ref"] not in before and node["visible"] and node["w"] > 0]
        # Bild nur vom Spielbereich: das Element mit der Größe des Spiel-Viewports (spart bei 4K-Editoren Megabytes).
        game_area = None
        if not ops.flag(arguments, "fullEditor", False):
            try:
                size = unreal.WidgetLayoutLibrary.get_viewport_size(world)
                # Der Viewport selbst steht nicht im Slate-Baum; sein Rahmen (mit der Werkzeugleiste darüber) schon.
                matches = [node for node in nodes if node["visible"] and abs(node["w"] - size.x) <= 4
                           and size.y - 4 <= node["h"] <= size.y + 80]
                game_area = min(matches, key=lambda node: node["h"]) if matches else None
            except BaseException:
                game_area = None
        shot = None if ops.flag(arguments, "fullEditor", False) else _game_shot(output_path)
        if shot is None:
            shot = ui.screenshot_to(output_path, game_area["ref"] if game_area else "")
        visible = [ui.describe(node) for node in fresh
                   if node["role"] in ("button", "checkbox", "slider", "textbox", "combobox")][:40]
        texts = [node["name"] for node in fresh if node["role"] == "text" and node["name"]][:40]
        if GAME_SHOT_NOTE[0]:
            shot = {**shot, "captureNote": GAME_SHOT_NOTE[0] + " Ersatz: Slate-Bildschirmfoto (zeigt nur die Widgets)."}
        return {**shot, "widget": resolved, "playing": True, "pressed": pressed, **logic, "elements": visible, "texts": texts,
                "sightPrompt": "Bildschirmfoto des laufenden Spiels im Editor mit eingeblendetem Widget (Menü/HUD). "
                               "Lies Beschriftungen wörtlich ab und beurteile Anordnung, Lesbarkeit und Abstände.",
                "nextStep": "Bedienen: unreal.ui operation=act action=click ref=… (aus elements), danach erneut "
                            "ansehen mit operation=preview ohne widget. Beenden: operation=preview stop=true."}

    return ui.start_job(context, operation_id, job(), record)


@ops.operation("ui.attach", "Zeigt ein Widget beim Spielstart: legt einen kleinen Actor mit BeginPlay-Logik in die Karte.")
def op_ui_attach(arguments, context):
    resolved, generated = _widget_class(arguments)
    ui_only = ops.flag(arguments, "uiOnly", True)
    path, blueprint, graph = show_blueprint(resolved, generated, ui_only)
    name = path.rpartition("/")[2]
    world = ops.current_world()
    existing = [actor for actor in unreal.GameplayStatics.get_all_actors_of_class(world, unreal.Actor)
                if actor.get_class().get_name() == name + "_C"]
    placed = existing[0] if existing else unreal.get_editor_subsystem(unreal.EditorActorSubsystem).spawn_actor_from_object(
        blueprint, unreal.Vector(0, 0, 0))
    placed.set_actor_label(name)
    ops.mark_world_dirty(world)
    return {"blueprint": path, "actor": placed.get_actor_label(), "widget": resolved, "inputUiOnly": ui_only,
            "logic": graphs.read_dsl(graph)[:1500],
            "nextStep": "Spiel starten und prüfen: unreal.ui operation=preview (ohne widget, das Menü kommt jetzt von selbst)."}


def _cleanup_preview(context):
    """Entfernt den vorübergehenden Vorschau-Actor, sobald kein Spiel mehr läuft."""
    if not context.get("uiPreviewCleanup") or _game_world() is not None:
        return
    context.pop("uiPreviewCleanup", None)
    world = ops.current_world()
    if world is None:
        return
    handler = unreal.get_editor_subsystem(unreal.EditorActorSubsystem)
    for actor in unreal.GameplayStatics.get_all_actors_of_class(world, unreal.Actor):
        try:
            if actor.get_actor_label() == "MissumUIPreview":
                handler.destroy_actor(actor)
        except BaseException:
            continue


ops.TICK_HANDLERS["uiPreview"] = _cleanup_preview
