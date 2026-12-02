using Missum.Core.Models;

namespace Missum.App.Services;

public sealed partial class MissumAiAssistantService
{
    private static string BuildSciencePlanningPrompt(string prompt) =>
        prompt + "\n\nWissenschaftlicher Projektkontext für die Planung: Prüfe den vorhandenen Stand in Publikation.md, einschließlich der zitierten Fachliteratur. "
        + "Trenne Forschungsziel, Annahmen, Herleitung, Belege und Prüfkriterien. Für fachliche Forschungsfragen plane eine Untersuchung oder Prüfung ein. "
        + "Entscheidungen zum Auftrag, die der Nutzer treffen muss, frage zuerst im strukturierten questions-Block ab. "
        + "Plane pro Umsetzungsphase die fachlichen Prüfungen und den vollständigen PDF-Bau mit dem Werkzeug science.buildPublication ein. "
        + "Der PDF-Bau und die Behebung seiner Fehler gehören zur Umsetzung nach der Freigabe.";

    private async Task<string> BuildPublicationWorkspacePromptAsync(ChatSession session, string prompt, CancellationToken cancellationToken)
    {
        if (sciencePublications is null || string.IsNullOrWhiteSpace(session.CodingWorkspacePath)) return prompt;
        var scaffoldWarning = await SciencePublicationScaffold.TryEnsureAsync(session.ChatMode, session.CodingWorkspacePath,
            cancellationToken).ConfigureAwait(false);
        if (scaffoldWarning is not null)
            RunDiagnostic(logger, session.Id.ToString("D"), "Optionale Aktualisierung des lokalen Publikationswerkzeugs zurückgestellt; AI-Lauf wird fortgesetzt", scaffoldWarning);
        var projectId = $"research-{session.Id:N}";
        sciencePresentation?.RegisterWorkspace(projectId, session.CodingWorkspacePath, session.Title);
        var path = await sciencePublications.EnsureWorkspaceDocumentAsync(projectId, session.CodingWorkspacePath,
            session.Title, cancellationToken).ConfigureAwait(false);
        var relative = Path.GetRelativePath(session.CodingWorkspacePath, path).Replace('\\', '/');
        // The PDF is built only by the AI with science.buildPublication; Missum no longer renders it in the background.
        const string localPdfTool = " Nach jeder abgeschlossenen Phase des Arbeitsplans, bevor du sie abschließt oder die nächste beginnst, erzeuge die Publikation mit dem Werkzeug science.buildPublication "
            + "(nicht über coding.command und nicht mit checkOnly). Ist success=false, behebe jede gemeldete Stelle direkt in Publikation.md (Zeile/Spalte, Abschnitt, Ursache) und rufe das Werkzeug erneut auf, bis der Bau erfolgreich ist. "
            + "Eine erhaltene ältere PDF ist kein Erfolg des aktuellen Baus. Wenn Bau oder Korrektur nicht möglich sind, halte die Phase offen und nenne die Blockade. ";
        return prompt + "\n\nPublikation dieses Projekts: " + relative
            + ". Diese direkt bearbeitbare Markdown-Datei ist der aktuelle Projektstand; science.buildPublication setzt daraus die PDF im vorhandenen Layout mit Inhaltsverzeichnis. "
            + "Gliedere Hauptthemen mit ##, Unterthemen mit ### und weitere Ebenen entsprechend; Missum nummeriert Überschriften und Inhaltsverzeichnis gemeinsam als 1, 1.1, 1.2, 2 usw. "
            + "Der Dokumenttitel mit # bleibt unnummeriert. Missum erzeugt das einzige Inhaltsverzeichnis automatisch; lege in Publikation.md weder ein manuelles Inhaltsverzeichnis noch einen zusätzlichen Navigationsabschnitt wie „Aufbau dieser Arbeit“, „Gliederung der Arbeit“ oder eine Kapitelübersicht an. Verwende keine eigenen Kapitelnummern. "
            + "Führe verwendete Literatur und Datengrundlagen am Ende unter ## Literatur und Daten, gegliedert in ### Fachliteratur und ### Forschungsdaten. "
            + "Zitiere jede verwendete Quelle im jeweiligen Kapitel mit ihrem Zitierschlüssel in eckigen Klammern, z. B. [Bohm1952a], "
            + "und führe denselben Schlüssel unter ### Fachliteratur genau einmal mit vollständigem wissenschaftlichem Beleg, z. B. "
            + "[Bohm1952a] D. Bohm, A Suggested Interpretation of the Quantum Theory in Terms of \"Hidden\" Variables. I, Phys. Rev. 85, 166–179 (1952). DOI 10.1103/PhysRev.85.166. "
            + "Schlüssel im Text und in Fachliteratur sind zeichengleich; nur tatsächlich gelesene Quellen mit echten Angaben, erfinde keine Einträge. "
            + "Abschnitte können mit den normalen Projektwerkzeugen ergänzt, geändert oder gelöscht werden. "
            + "Plots können beim jeweiligen Thema als Markdown-Abbildung mit relativen Dateipfaden und Erläuterung eingebettet werden. "
            + "Veraltete Projektplots und Skripte dürfen passend zum Auftrag mit den normalen Projektwerkzeugen bearbeitet oder entfernt werden. "
            + "Geprüfte Lean-Beweise arbeitest du in der Publikation wie in einer Mathematikvorlesung aus: "
            + "Formuliere Voraussetzungen und Satz, führe den mathematischen Beweis mit nachvollziehbaren Zwischenschritten und erläuterten Gleichungen und schließe mit der Folgerung. "
            + "Verwende mathematischen Fließtext mit LaTeX statt Lean-Syntax, Taktiken oder bloß umformatiertem Quellcode. "
            + "Verweise knapp auf die separate Lean-Datei und das tatsächliche Prüfergebnis; bleibe exakt bei der geprüften Aussage und ihren Voraussetzungen. "
            + "Der aktive Science-Skill steuert Etappen und die zur Aussage passenden Prüfmethoden. "
            + "Quellen werden nicht als Dateien im Projekt gespeichert, sondern ausschließlich so zitiert. "
            + "Jede geschriebene oder geänderte Lean-Datei prüfst du sofort mit math.formalProof (operation=check, path=work/lean/<Datei>.lean), nicht mit lake oder lean über coding.command. "
            + "Diese Projektregeln haben Vorrang vor älteren Arbeitsregeln im Auftrag oder Sitzungsverlauf, die Quellen als Auszugs- oder Quelldateien im Projekt sichern, "
            + "die PDF mit Publikation-erzeugen.ps1 bauen oder Lean mit lake env lean übersetzen. "
            + "Forschungsziel, Herleitung, tatsächliche Prüfung und offene Grenzen klar trennen; eine erfolgreiche Ausführung beweist keine fachliche Richtigkeit."
            + localPdfTool;
    }
}
