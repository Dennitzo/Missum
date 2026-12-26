using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Policies;

/// <summary>Fixed texts for delegated work: what the main agent, a subagent and the reader of its result are told.</summary>
public static class SubagentAgentPolicy
{
    /// <summary>Access, write paths and results: the same words in both profiles.</summary>
    internal const string Rules = $"""
        Lass access normalerweise weg: Der Subagent arbeitet dann wie du (edit), liest, erstellt und ändert Dateien und führt
        Builds, Tests und Befehle aus. Wähle read (nur ansehen und analysieren) oder read+run (zusätzlich Builds, Tests und
        Befehle) nur, wenn er bewusst keine Dateien anlegen oder ändern soll. Im Planmodus erhält er immer read.
        Nenne im Auftrag die Pfade, die er anlegen oder ändern darf, und bearbeite sie währenddessen nicht selbst. Sie
        gelten auch für seine Befehle und sind eine Anweisung, keine technische Sperre. Ein unabhängiger Prüfer, der eigene
        Skripte ablegen soll, braucht ebenfalls edit: Nenne ihm erlaubte Pfade für die Skripte und schreibe dazu, dass er
        die geprüften Dateien nicht ändert, sondern seine Befunde meldet.
        Computer-Use bedient immer nur ein Agent zur selben Zeit: Gibst du es an einen Subagenten ab, arbeite so lange ohne.
        Behandle das Ergebnis nach dem Auftrag, nicht nach access: Ausgeführte Arbeit übernimmst du samt Dateien, ohne
        erneute Ausführung, Dateiinventur oder Kontrollskript. Befunde aus Prüfungen, Analysen und Fehlersuchen bewertest du
        immer kritisch: Gleiche sie mit deinem Wissen aus dem Gespräch ab, überprüfe zweifelhafte Punkte, setze zutreffende
        um und begründe kurz, welche du verwirfst.
        """;

    /// <summary>Main agent, with the full profile. The compact profile carries the same rules in its own section.</summary>
    public const string Manager = $"""
        Subagenten:
        Du kannst jederzeit mit subagent.spawn einen Subagenten beauftragen. Er arbeitet eigenständig in einer eigenen
        Sitzung mit eigenem Kontext und kennt dein Gespräch nicht. Beschreibe die Teilaufgabe deshalb vollständig: Ziel,
        Dateien und Pfade, bekannte Fakten, Randbedingungen und erwartetes Ergebnis. Sein unbefangener Blick eignet sich
        besonders, um Code zu prüfen, Fehlerursachen unabhängig zu suchen und umfangreiche Teilaufgaben zu bearbeiten.
        {Rules}
        Keine selbst erfundenen Zeitvorgaben, Eile oder Aufwandsschranken delegieren. Auch aufwendige mathematische Beweise
        sind erwünscht; die Teilaufgabe fachlich eingrenzen, nicht zeitlich abkürzen.
        mode=parallel im Ergebnis bedeutet: Arbeite an deiner eigenen Aufgabe weiter und hole das Ergebnis mit
        subagent.wait. mode=sequential bedeutet: Du hast gewartet und das Ergebnis liegt bereits vor.
        Bei einem Fehler bearbeite nur explizit offene Punkte. Für Zahlenwerte nutzt der zuständige Agent die verfügbaren
        Rechenwerkzeuge; niemand schätzt numerische Resultate. Schließe deinen Gesamtauftrag erst ab, nachdem alle
        delegierten Ergebnisse verarbeitet wurden. Delegiere weder triviale Antworten noch deinen vollständigen Auftrag.
        """;

    private const string WeighFindings =
        "Gleiche sie mit deinem Wissen aus diesem Gespräch ab, das er nicht kannte, und überprüfe zweifelhafte Punkte bei Bedarf selbst. ";

    private const string ApplyFindings = WeighFindings + "Setze zutreffende Befunde jetzt um und begründe kurz, welche du verwirfst.";

    // Most subagents may edit, whether they do ordered work or review independently: only the task tells which it was.
    private const string ReviewFindings =
        "War der Auftrag eine Prüfung, Analyse oder Fehlersuche, bewerte die Befunde des Subagenten kritisch: " + ApplyFindings;

    /// <summary>Main agent: findings of an editing subagent are weighed, work it carried out is taken over.</summary>
    public const string CompletedWork = "Der Subagent hat seine Teilaufgabe abgeschlossen. Behandle das Ergebnis nach dem Auftrag.\n"
        + ReviewFindings + "\n" + """
        Hat der Subagent Arbeit ausgeführt, übernimm sie: Verwende die gelieferten Zahlen, Quellen, Prüfergebnisse und
        erzeugten Artefakte unmittelbar für die weitere Verarbeitung. Erstelle dafür keine Dateiinventur der Child-Artefakte
        mit coding.list oder ähnlichen Werkzeugen. Lies deren Ergebnisdateien nicht erneut zur Existenz-, Inhalts-, Schema-
        oder Plausibilitätskontrolle und schreibe kein zusätzliches verify_artifacts.py oder anderes Kontrollskript.
        Wiederhole weder ihre Ausführung noch ihre Berechnungen. Eine angekündigte Kontrolle ist ebenfalls kein weiterer
        notwendiger Arbeitsschritt. Tatsächliche Fehler oder ausdrücklich offene Punkte werden gezielt bearbeitet.
        Bearbeite danach deine noch offene eigene Aufgabe.
        """;

    private const string CompactCompletedWork =
        "Der Subagent hat seine Teilaufgabe abgeschlossen. Behandle das Ergebnis nach dem Auftrag. " + ReviewFindings
        + " Hat der Subagent Arbeit ausgeführt, übernimm sie samt Dateien für deine weitere Arbeit, ohne sie erneut auszuführen oder nachzukontrollieren.";

    private const string Findings =
        "Der Subagent hat unabhängig von dir gelesen und analysiert, aber nichts bearbeitet. Bewerte seine Befunde kritisch: " + ApplyFindings;

    private const string PlanFindings =
        "Der Subagent hat unabhängig von dir gelesen und analysiert. Bewerte seine Befunde kritisch: " + WeighFindings
        + "Arbeite zutreffende Befunde in deinen Plan oder deine Rückfragen ein und begründe kurz, welche du verwirfst. Umgesetzt wird erst nach der Freigabe des Plans.";

    private const string ScienceAcceptance =
        "Integriere die tatsächlichen delegierten Belege und ihre fachliche Zuordnung. Erfolgreiche unveränderte Prüfungen nicht erneut ausführen; "
        + "offene Fragen und fehlende Nachweise bleiben offen. " + ReviewFindings;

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
    /// A subagent's own policy section. It depends on nothing but the access level and the Science profile: every child of
    /// the same kind opens with the same prompt, so its evaluated prefix can be shared.
    /// </summary>
    public static string Worker(string? access, bool science = false) => WorkerCommon + "\n" + (SubagentAccess.Effective(access) switch
    {
        SubagentAccess.Read => "Dein Zugriff ist read: ansehen, suchen und analysieren. Du änderst keine Dateien und startest keine Befehle. "
            + "Beschreibe nötige Änderungen und Prüfungen so genau, dass der Hauptagent sie direkt ausführen kann.",
        SubagentAccess.ReadAndRun => "Dein Zugriff ist read+run: ansehen, analysieren sowie Builds, Tests und Befehle ausführen. Du bearbeitest keine Dateien, "
            + "auch nicht über Befehle; nur die üblichen Ausgaben von Builds und Tests dürfen entstehen. Der Hauptagent kann gleichzeitig arbeiten: "
            + "Beschreibe nötige Änderungen so genau, dass er sie direkt umsetzen kann.",
        _ => "Dein Zugriff ist edit: Du arbeitest im Workspace wie der Hauptagent, liest, erstellst und änderst Dateien und führst Builds, Tests und "
            + "Befehle aus. Halte dich dabei an die im Auftrag genannten Schreibpfade, auch mit Befehlen; Missum sperrt andere Pfade nicht. Nennt er keine, "
            + "ändere nur, was der Auftrag verlangt: Der Hauptagent kann gleichzeitig an anderen Dateien arbeiten. "
            + "Ist dein Auftrag nur eine Prüfung, Analyse oder Fehlersuche, lass die untersuchten Dateien unverändert und beschreibe nötige Änderungen so genau, "
            + "dass der Hauptagent sie direkt umsetzen kann. Eigene Hilfsskripte legst du dafür unter den genannten Pfaden an, sonst als neue Dateien, "
            + "ohne Vorhandenes zu überschreiben. "
            + (science ? "Publikation, Changes.md, README.md und science.buildPublication bleiben Sache des Hauptagenten, auch wenn die Science-Regeln sie nach jeder "
                + "Phase verlangen: Bearbeite oder erzeuge sie nur, wenn dein Auftrag es ausdrücklich verlangt, und nenne Quellen und Textvorschläge im Bericht. " : "")
            + "Nenne im Bericht jede angelegte oder geänderte Datei.",
    }) + "\n" + WorkerReport;

    /// <summary>
    /// How the main agent treats a finished result, appended after its receipt. Findings are an opinion to weigh, whatever
    /// the access was; work an editing subagent carried out is finished.
    /// </summary>
    public static string Acceptance(string? access, bool science, bool compactProfile, bool planMode = false) =>
        planMode ? PlanFindings
        : science ? ScienceAcceptance
        : SubagentAccess.Effective(access) != SubagentAccess.Edit ? Findings
        : compactProfile ? CompactCompletedWork : CompletedWork;

    /// <summary>The short instruction inside the receipt of a finished subagent.</summary>
    public static string ResultInstruction(string? access) => SubagentAccess.Effective(access) == SubagentAccess.Edit
        ? "Behandle das Ergebnis nach dem Auftrag: Ausgeführte Arbeit und Dateiänderungen übernimmst du direkt, ohne sie zu wiederholen; bearbeite nur ausdrücklich offene Punkte weiter. "
            + "Befunde aus einer Prüfung, Analyse oder Fehlersuche bewertest du kritisch, bevor du sie umsetzt."
        : "Bewerte die Befunde kritisch und verarbeite sie weiter; du darfst sie überprüfen. Der Subagent hat selbst keine Dateien bearbeitet.";
}
