#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Selbsttest der Skill-Skripte ohne Lean-Umgebung: erkennt die statische Pruefung die eingebauten
Fehlerbeispiele, bleibt sie beim berichtigten Beispiel still, und erzeugt und bewertet die Gegenprobe wie erwartet?
Aufruf: python scripts/selbsttest.py   (Exitcode 0 = alles wie erwartet)"""
import json
import re
import sys
import tempfile
from pathlib import Path

HIER = Path(__file__).resolve().parent
BEISPIELE = HIER.parent / "beispiele"
sys.path.insert(0, str(HIER))
from lean_ehrlichkeit import Bericht, deklarationen, pruefe_datei  # noqa: E402
from lean_gegenprobe import baue, werte_aus  # noqa: E402

ERWARTET = {
    "F1_F2_F5_inhaltsleer.lean": {("killing_preserved", "T1"), ("klammer_struktur", "T2"),
                                  ("gegenbeispiel_geschwindigkeit", "T2"), ("gegenbeispiel_geschwindigkeit", "T7"),
                                  ("gegenbeispiel_klammer", "T7"),
                                  ("zirkel", "T5")},
    "F4_ergebnis_in_definition.lean": {("tor_ist_theta_bilanz", "T3"), ("tor_ist_theta_bilanz", "T6"),
                                       ("t_bilanz_bestimmt_pperp", "T6")},
    "OK_berichtigt_GowdyBianchiBilanz.lean": set(),
    "F11_F12_freie_variable_und_zeugen.lean": {("anomalie_null_lokal", "T8"), ("mischterm_kann_nicht_null_sein", "T9")},
    # Gegenfaelle: klammer_dichte_jet ist eine reine Skalaridentitaet, deren Aussagezeile den nicht formalisierten
    # Teil nennt (kein T8); anomalie_nicht_null ist der Wert einer def (kein T9).
    "OK_berichtigt_EinzeitLokalisierung.lean": set(),
}

KOPF = "/-\nBeweis: Probe\nKapitel: 1\nBaut auf: keine\nAussage: {aussage}\n-/\nimport Mathlib\n\n"
# (Name, Quelltext, erwartete Regeln aus T3/T8/T9)
EINZELFAELLE = [
    ("T8 positiv", KOPF.format(aussage="Eine Identitaet.")
     + "theorem id_frei (a b F : ℝ) (ha : a ≠ 0) : a * F / a + b = F + b := by\n  field_simp\n", {"T8"}),
    ("T8 negativ: Beziehung als Hypothese", KOPF.format(aussage="Eine Identitaet.")
     + "theorem id_hyp (a q F : ℝ) (hF : F = a * q) : F - a * q = 0 := by\n  rw [hF]\n  ring\n", set()),
    ("T8 negativ: Aussagezeile erklaert", KOPF.format(aussage="Eine Identitaet; F geht als freie Zahl ein.")
     + "theorem id_erklaert (a b F : ℝ) (ha : a ≠ 0) : a * F / a + b = F + b := by\n  field_simp\n", set()),
    ("T9 positiv", KOPF.format(aussage="Ein Produkt.")
     + "theorem zeugen_frei : ∃ x y : ℝ, x * y ≠ 0 := by\n  exact ⟨1, 2, by norm_num⟩\n", {"T9"}),
    ("T9 negativ: Wert einer def", KOPF.format(aussage="Ein Wert.")
     + "def anomalie (a b : ℝ) : ℝ := a - b\n\ntheorem anomalie_wert : anomalie 1 3 = -2 := by\n"
       "  unfold anomalie\n  norm_num\n", set()),
    ("T9 negativ: Zeuge fuer eine def", KOPF.format(aussage="Ein Wert.")
     + "def anomalie (a b : ℝ) : ℝ := a - b\n\ntheorem anomalie_ex : ∃ a b : ℝ, anomalie a b ≠ 0 := by\n"
       "  refine ⟨1, 3, ?_⟩\n  unfold anomalie\n  norm_num\n", set()),
    ("T9 auch in Termform", KOPF.format(aussage="Ein Produkt.")
     + "theorem zeugen_term : ∃ x y : ℝ, x * y ≠ 0 := ⟨1, 2, by norm_num⟩\n", {"T9"}),
    ("T3 positiv: nur zum Schein benutzt", KOPF.format(aussage="Eine Identitaet.")
     + "theorem schein (x : ℝ) (h : 0 < x) : x + 0 = x := by\n  have h2 : 0 < x := h\n  ring\n", {"T3"}),
    ("T3 negativ: linarith benutzt den Kontext", KOPF.format(aussage="Eine Ungleichung.")
     + "theorem kontext (x : ℝ) (h : 0 < x) : -x < 0 := by\n  have h2 : 0 < x := h\n  linarith\n", set()),
]
STUFEN = {"T3": "FEHLER", "T9": "HINWEIS"}


def main():
    fehler = 0
    for datei, erwartet in ERWARTET.items():
        b = Bericht()
        pruefe_datei(BEISPIELE / datei, b)
        gefunden = {(f["text"].split(":")[0], f["regel"]) for f in b.funde if f["stufe"] in ("FEHLER", "WARNUNG", "HINWEIS")}
        fehlend = erwartet - gefunden
        zuviel = {g for g in gefunden if g not in erwartet and not g[1].startswith("K")}
        status = "ok" if not fehlend and not zuviel else "ABWEICHUNG"
        fehler += status != "ok"
        print(f"{datei}: {status}" + (f"  fehlend={sorted(fehlend)}" if fehlend else "") + (f"  zusaetzlich={sorted(zuviel)}" if zuviel else ""))
    with tempfile.TemporaryDirectory() as ordner:
        for name, quelle, erwartet in EINZELFAELLE:
            datei = Path(ordner) / "probe.lean"
            datei.write_text(quelle, encoding="utf-8")
            b = Bericht()
            pruefe_datei(datei, b)
            gefunden = {f["regel"] for f in b.funde if f["regel"] in ("T3", "T8", "T9")}
            fehler += gefunden != erwartet or any(f["stufe"] != STUFEN.get(f["regel"], f["stufe"]) for f in b.funde)
            print(f"{name}: {'ok' if gefunden == erwartet else f'ABWEICHUNG gefunden={sorted(gefunden)}'}")
    _, saetze, abschnitte = baue(KOPF.format(aussage="Mit let.") + "theorem mit_let (x : ℝ) (h : x = 1) :\n    let y := x + 1\n    y = 2 := by\n"
                                 "  simp only\n  linarith\n")
    ok = [p["probe"] for _, _, p in abschnitte] == ["ORIGINAL", "Widerspruch", "Umstellung", "Hypothese", "Erfuellbar"]
    _, dekl = deklarationen("theorem mit_let (x : ℝ) :\n    let y := x\n    y = x := by\n  rfl\n")
    ok = ok and dekl[0]["beweis"].strip().startswith("by") and dekl[0]["schluss"].strip().endswith("y = x")
    fehler += not ok
    print(f"Satz mit let in der Aussage: {'ok' if ok else 'ABWEICHUNG'}")
    roh = (BEISPIELE / "F4_ergebnis_in_definition.lean").read_text(encoding="utf-8")
    text, saetze, abschnitte = baue(roh, ["tor_ist_theta_bilanz"])
    zeilen = text.split("\n")
    proben = [(p["probe"], p.get("hypothese")) for _, _, p in abschnitte]
    ok = (saetze == ["tor_ist_theta_bilanz"]
          and proben == [("ORIGINAL", None), ("Widerspruch", None), ("Umstellung", None), ("Definition", None),
                         ("Hypothese", "ht"), ("Hypothese", "hE"), ("Hypothese", "hB")]
          and all(re.search(r"theorem", "\n".join(zeilen[a - 1:b])) for a, b, _ in abschnitte))
    fehler += not ok
    print(f"Proben erzeugt: {'ok' if ok else f'ABWEICHUNG {proben}'}")
    # Nachgestellte Antwort des Compilers: Die Probe ohne hB gelingt, alle anderen bleiben offen oder scheitern.
    meldungen = []
    for a, b, p in abschnitte:
        if p.get("hypothese") in ("ht", "hE"):
            meldungen.append((b, "error", "unsolved goals"))
        gelingt = p["probe"] == "ORIGINAL" or p.get("hypothese") == "hB"
        meldungen.append((a, "info", "MISSUM_PROBE:" + json.dumps(dict(zeile=a, offen=not gelingt, unbenutzt=[]))))
    befunde, _ = werte_aus(saetze, abschnitte, meldungen)
    ok = [(b["probe"], b.get("hypothese")) for b in befunde if b["ergebnis"] == "befund"] == [("Hypothese", "hB")]
    fehler += not ok
    print(f"Proben ausgewertet: {'ok' if ok else 'ABWEICHUNG ' + json.dumps(befunde, ensure_ascii=False)}")
    print("Selbsttest bestanden." if not fehler else f"Selbsttest: {fehler} Abweichung(en).")
    return 1 if fehler else 0


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
