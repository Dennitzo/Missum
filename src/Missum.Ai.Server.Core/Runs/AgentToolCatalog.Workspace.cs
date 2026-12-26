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
                + "Prüfe im Ergebnis opened/displayed. media.analyze mit window:<Titel> zeigt danach den tatsächlich sichtbaren Fensterinhalt; "
                + "ein Missum-Chat-Screenshot ist kein Beleg für eine Simulation. Vorhandene PNG-Plots siehst du mit media.analyze über ihren Pfad an, "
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
        // Never offered: the app's part of media.analyze, image.generate and video.generate (MediaLoader).
        Client(WorkspaceTools.ImageInput, "Dateien des Projekts und Programmfenster für den laufenden Schritt laden.",
            ToolRiskClass.ReadOnly, Parse("""
            {"type":"object","properties":{"operation":{"type":"string","enum":["files"]},"paths":{"type":"array","items":{"type":"string"}}},"required":["operation","paths"],"additionalProperties":false}
            """)),
    ];
}
