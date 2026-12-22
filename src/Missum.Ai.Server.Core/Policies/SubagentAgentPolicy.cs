using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Policies;

/// <summary>Fixed texts for delegated work: what the main agent, a subagent and the reader of its result are told.</summary>
public static class SubagentAgentPolicy
{
    /// <summary>Main agent, with the full profile. The compact profile carries the same rules in its own section.</summary>
    public const string Manager = """
        Subagenten:
        Du kannst jederzeit mit subagent.spawn einen Subagenten beauftragen. Er arbeitet eigenständig in einer eigenen
        Sitzung mit eigenem Kontext und kennt dein Gespräch nicht. Beschreibe die Teilaufgabe deshalb vollständig: Ziel,
        Dateien und Pfade, bekannte Fakten, Randbedingungen und erwartetes Ergebnis. Sein unbefangener Blick eignet sich
        besonders, um Code zu prüfen, Fehlerursachen unabhängig zu suchen und umfangreiche Teilaufgaben zu bearbeiten.
        Wähle access nach der Aufgabe: read zum Ansehen und Analysieren, read+run zusätzlich für Builds, Tests und Befehle,
        edit zum Ändern von Dateien. Bei edit nenne eindeutige Schreibpfade und bearbeite diese währenddessen nicht selbst.
        Befehle können Dateien verändern und sind nicht durch Schreibsperren geschützt; auch dafür getrennte Pfade nennen.
        Keine selbst erfundenen Zeitvorgaben, Eile oder Aufwandsschranken delegieren. Auch aufwendige mathematische Beweise
        sind erwünscht; die Teilaufgabe fachlich eingrenzen, nicht zeitlich abkürzen.
        mode=parallel im Ergebnis bedeutet: Arbeite an deiner eigenen Aufgabe weiter und hole das Ergebnis mit
        subagent.wait. mode=sequential bedeutet: Du hast gewartet und das Ergebnis liegt bereits vor.
        Befunde aus read und read+run bewertest du kritisch und setzt sie um; du darfst sie überprüfen. Mit edit erledigte
        Arbeit übernimmst du samt erzeugten Dateien, ohne sie noch einmal auszuführen. Bei einem Fehler bearbeite nur
        explizit offene Punkte. Für Zahlenwerte nutzt der zuständige Agent die verfügbaren Rechenwerkzeuge; niemand schätzt
        numerische Resultate. Schließe deinen Gesamtauftrag erst ab, nachdem alle delegierten Ergebnisse verarbeitet wurden.
        Delegiere weder triviale Antworten noch deinen vollständigen Auftrag.
        """;

    /// <summary>Main agent: work an editing subagent finished is taken over.</summary>
    public const string CompletedWork = """
        Die erfolgreich delegierte Teilaufgabe ist abgeschlossen und ihr tatsächliches Ergebnis wurde übernommen.
        Verwende die gelieferten Zahlen, Quellen, Prozessbelege und erzeugten Artefakte unmittelbar für die weitere
        Verarbeitung. Erstelle jetzt keine Dateiinventur der Child-Artefakte mit coding.list oder ähnlichen Werkzeugen.
        Lies deren Ergebnisdateien nicht erneut zur Existenz-, Inhalts-, Schema- oder Plausibilitätskontrolle und
        schreibe kein zusätzliches verify_artifacts.py oder anderes Kontrollskript für die abgeschlossene Arbeit.
        Wiederhole weder ihre Ausführung noch ihre Berechnungen. Eine angekündigte Kontrolle ist ebenfalls kein
        weiterer notwendiger Arbeitsschritt. Bearbeite ausschließlich deine noch offene eigene Aufgabe, etwa die
        unabhängige symbolische Herleitung mit SymPy, die fachliche Einordnung und das Hauptmanuskript.
        Tatsächliche Fehler oder ausdrücklich offene Punkte werden gezielt bearbeitet.
        """;

    private const string CompactCompletedWork =
        "Übernimm das quittierte Ergebnis für deine weitere Arbeit; abgeschlossene Teilaufgaben nicht erneut ausführen.";

    private const string Findings =
        "Der Subagent hat unabhängig von dir gelesen und analysiert, aber nichts bearbeitet. Bewerte seine Befunde kritisch: "
        + "Gleiche sie mit deinem Wissen aus diesem Gespräch ab, das er nicht kannte, und überprüfe zweifelhafte Punkte bei Bedarf selbst. "
        + "Setze zutreffende Befunde jetzt um und begründe kurz, welche du verwirfst.";

    private const string PlanFindings =
        "Der Subagent hat unabhängig von dir gelesen und analysiert. Bewerte seine Befunde kritisch: "
        + "Gleiche sie mit deinem Wissen aus diesem Gespräch ab, das er nicht kannte, und überprüfe zweifelhafte Punkte bei Bedarf selbst. "
        + "Arbeite zutreffende Befunde in deinen Plan oder deine Rückfragen ein und begründe kurz, welche du verwirfst. Umgesetzt wird erst nach der Freigabe des Plans.";

    private const string ScienceAcceptance =
        "Integriere die tatsächlichen delegierten Belege und ihre fachliche Zuordnung. Erfolgreiche unveränderte Prüfungen nicht erneut ausführen; "
        + "offene Fragen und fehlende Nachweise bleiben offen.";

    private const string WorkerCommon = """
        Subagent mit eigener Sitzung:
        Du bearbeitest als eigenständiger Subagent genau die Teilaufgabe, die dir der Hauptagent im folgenden Auftrag gibt.
        Du kennst sein Gespräch nicht; der Auftrag ist deine vollständige Grundlage. Ermittle fehlende Angaben mit deinen
        Werkzeugen und nenne verbleibende Annahmen, statt sie zu erraten. Urteile unabhängig: Prüfe auch Behauptungen im
        Auftrag, wenn deine Belege dagegen sprechen. Erweitere den Auftrag nicht und starte keine weiteren Subagenten.
        """;

    private const string WorkerReport = """
        Schließe mit einem Bericht an den Hauptagenten: zuerst das Ergebnis, dann die Belege mit Datei und Zeile oder
        Quelle, ausgeführte Prüfungen mit ihrem tatsächlichen Ergebnis und zuletzt offene Punkte und Unsicherheiten. Er
        sieht nur diesen Bericht, nicht deine Zwischenschritte.
        """;

    /// <summary>
    /// A subagent's own policy section. It depends on nothing but the access level: every child of the same kind opens
    /// with the same prompt, so its evaluated prefix can be shared.
    /// </summary>
    public static string Worker(string? access) => WorkerCommon + "\n" + (SubagentAccess.Effective(access) switch
    {
        SubagentAccess.Read => "Dein Zugriff ist read: ansehen, suchen und analysieren. Du änderst keine Dateien und startest keine Befehle. "
            + "Beschreibe nötige Änderungen und Prüfungen so genau, dass der Hauptagent sie direkt ausführen kann.",
        SubagentAccess.ReadAndRun => "Dein Zugriff ist read+run: ansehen, analysieren sowie Builds, Tests und Befehle ausführen. Du bearbeitest keine Dateien, "
            + "auch nicht über Befehle; nur die üblichen Ausgaben von Builds und Tests dürfen entstehen. Der Hauptagent kann gleichzeitig arbeiten: "
            + "Beschreibe nötige Änderungen so genau, dass er sie direkt umsetzen kann.",
        _ => "Dein Zugriff ist edit: Du darfst Dateien im Workspace ändern und Befehle ausführen. Halte dich an die im Auftrag genannten "
            + "Schreibpfade; der Hauptagent kann gleichzeitig an anderen Dateien arbeiten. Auch Befehle dürfen nur diese Pfade verändern, sie sind nicht "
            + "durch Schreibsperren geschützt. Nenne im Bericht jede geänderte Datei.",
    }) + "\n" + WorkerReport;

    /// <summary>
    /// How the main agent treats a finished result, appended after its receipt. Findings of a subagent that could only
    /// read or run are an opinion to weigh; files an editing one changed are finished work.
    /// </summary>
    public static string Acceptance(string? access, bool science, bool compactProfile, bool planMode = false) =>
        planMode ? PlanFindings
        : science ? ScienceAcceptance
        : SubagentAccess.Effective(access) != SubagentAccess.Edit ? Findings
        : compactProfile ? CompactCompletedWork : CompletedWork;

    /// <summary>The short instruction inside the receipt of a finished subagent.</summary>
    public static string ResultInstruction(string? access) => SubagentAccess.Effective(access) == SubagentAccess.Edit
        ? "Übernimm das abgeschlossene Ergebnis und die bereits ausgeführten Dateiänderungen direkt. Wiederhole die abgeschlossene Teilaufgabe nicht. Verarbeite nur ausdrücklich offene Punkte weiter."
        : "Bewerte die Befunde kritisch und verarbeite sie weiter; du darfst sie überprüfen. Der Subagent hat selbst keine Dateien bearbeitet.";
}
