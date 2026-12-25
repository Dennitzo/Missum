using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class AgentToolCatalog
{
    private static IEnumerable<AgentToolSpec> WorkspaceToolSpecs() =>
    [
        Server("speech.synthesize", "Vorlesen oder Audiodatei erstellen: Synthetisiere den angegebenen Text als Audioartefakt. Verwende dies selbstständig, wenn die Aufgabe eine gesprochene Ausgabe verlangt.",
            ToolRiskClass.ReadOnly, Parse("""
            {"type":"object","properties":{"text":{"type":"string","minLength":1,"maxLength":20000}},"required":["text"],"additionalProperties":false}
            """)),
        Client(WorkspaceTools.Open,
            "Öffne eine im ausgewählten Workspace erstellte Anwendung: relative HTML/PDF-Datei oder eine kompilierte EXE. "
                + "Prüfe im Ergebnis opened/displayed. image.input windows/capture belegt nur den tatsächlich sichtbaren Fensterinhalt; "
                + "ein Missum-Chat-Screenshot ist kein Beleg für eine Simulation. Vorhandene PNG-Plots kannst du mit image.input operation=file analysieren, "
                + "ohne daraus ungeprüfte Eigenschaften einer HTML-Animation abzuleiten.",
            ToolRiskClass.Process, Parse("""
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}
            """)),
        Client(WorkspaceTools.ImageEdit,
            "Bild erstellen – vorhandenes Bild bearbeiten: path (Projektbild, relativ zum Projekt) oder uploadId (angehängtes Bild) und nur die gewünschten Einstellungen "
                + "format (Seitenverhältnis, mittiger Ausschnitt), resolution (längste Kante), upscale (2 oder 4) und filter "
                + "(grayscale|sepia|warm|cool|contrast|soft). Missum legt eine neue Fassung unter assets/images/ an, überschreibt nie das Original "
                + "und meldet path, width und height; binde genau diesen Pfad ein. Den Inhalt ändert image.generate mit referenceUploadIds.",
            ToolRiskClass.LocalMutation, Parse("""
            {"type":"object","properties":{"path":{"type":"string"},"uploadId":{"type":"string","description":"Statt path: angehängtes Bild"},"name":{"type":"string"},"format":{"type":"string","enum":["1:1","4:5","3:2","16:9","9:16","3:1"]},"resolution":{"type":"integer","enum":[1024,2048,4096]},"upscale":{"type":"integer","enum":[2,4]},"filter":{"type":"string","enum":["grayscale","sepia","warm","cool","contrast","soft"]}},"required":[],"additionalProperties":false}
            """)),
        Client(WorkspaceTools.ImageInput,
            "Lade ein lokales Workspace-Bild (operation=file, path), auch einen vorhandenen PNG-Plot, oder erfasse das zur Aufgabe gehörende Anwendungsfenster. "
                + "windows liefert aktuelle windowIds; capture benötigt eine solche windowId. Die Erfassung wechselt keine Missum-Ansicht. "
                + "Verarbeitet das ausgewählte Modell Bilder, liegt das Bild mit dem Ergebnis direkt im Gespräch: selbst ansehen und auswerten. Sonst nennt das Ergebnis media.analyze mit der uploadId als nächsten Schritt. "
                + "Nur tatsächlich sichtbaren Bildinhalt als Beleg verwenden. "
                + "Missum speichert Fensteraufnahmen und Bilder von außerhalb des Projekts im Projekt unter assets/images/ (projectPath im Ergebnis).",
            ToolRiskClass.ReadOnly, Parse("""
            {"type":"object","properties":{"operation":{"type":"string","enum":["file","windows","capture"]},"path":{"type":"string"},"windowId":{"type":"string"}},"required":["operation"],"additionalProperties":false}
            """)),
    ];
}
