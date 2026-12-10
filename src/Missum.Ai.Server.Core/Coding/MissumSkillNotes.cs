namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// Missum's own addendum to a skill with reference files or scripts: where the referenced files and scripts are
/// available in Missum. It is appended after the unchanged skill text, so the skill itself stays as written.
/// </summary>
internal static class MissumSkillNotes
{
    internal static string For(string skillId) => skillId switch
    {
        "lean-beweis" => """
            Einbindung in Missum (Ergänzung zum Skill, nicht Teil davon):
            - Referenzen und Beispiele liest du bei Bedarf mit skill.read (file=lean-beweis/referenzen/…), nicht vorsorglich.
            - scripts/lean_ehrlichkeit.py führt Missum selbst aus: nach jedem Schreiben einer .lean-Datei (Ergebnis unter
              leanEhrlichkeit im Werkzeugergebnis) und bei jeder Prüfung über path. FEHLER verhindern KernelAccepted wie ein
              Compilerfehler; WARNUNG verlangt eine Gegenprobe; HINWEIS ist nur ein Hinweis.
            - Eine gescheiterte Prüfung nennt unter lean.errors je Fehler Zeile, Quellzeile, Satz und Meldung mit
              Zielzustand (errorCount: Gesamtzahl; theoremsWithoutErrors: Sätze ohne Fehler). Behebe den ersten zuerst.
              lean.styleHints sind Stilhinweise einer angenommenen Datei.
            - scripts/lean_gegenprobe.py: math.formalProof mit operation=counterCheck, path der Datei und theorems (die
              Hauptsätze). ORIGINAL muss bestehen, alle Varianten müssen scheitern; eine überlebende Variante ist ein Befund,
              den du behebst oder ausdrücklich meldest. Nenne im Bericht je Hauptsatz die Gegenproben und ihr Ergebnis.
            """,
        _ => "Einbindung in Missum: Referenzdateien dieses Skills liest du bei Bedarf mit skill.read.",
    };
}
