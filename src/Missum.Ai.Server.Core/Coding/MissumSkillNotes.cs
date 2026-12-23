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
              leanEhrlichkeit) und bei jeder Prüfung über path. FEHLER verhindern KernelAccepted wie ein Compilerfehler. Bei
              WARNUNG siehst du die Stelle an und berichtigst oder erklärst sie. HINWEIS ist nur ein Hinweis.
            - Das Ergebnis von math.formalProof steht als Text unter „text“ oder über dem Beleg: Urteil, Fehler mit Zeile und Ziel, „Tu das“ aus der
              Tabelle des Skills, bewiesene Aussagen und Gegenproben. Behebe den ersten Fehler zuerst.
            """,
        _ => "Einbindung in Missum: Referenzdateien dieses Skills liest du bei Bedarf mit skill.read.",
    };
}
