#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Gegenproben fuer Lean-Saetze: Sagt der bewiesene Satz ueberhaupt etwas?

Fuer jeden gewaehlten Satz entstehen Proben. Sie stehen zusammen in einer Kopie der Datei und laufen in einem
einzigen Lean-Prozess:
  Widerspruch  Aus den Voraussetzungen allein folgt False. Dann gilt der Satz nur, weil sie nie zugleich gelten.
  Umstellung   Der Schluss folgt schon aus einer einzigen Voraussetzung (woertlich, gedreht oder linear umgestellt).
  Definition   Der Schluss gilt allein durch Einsetzen einer Definition dieser Datei (rfl).
  Hypothese    Der Beweis geht auch ohne diese Voraussetzung: Er gelingt mit (P) ∨ True statt P, oder der fertige
               Beweisterm benutzt sie nicht.
  Erfuellbar   Zahlenbeispiel fuer die Voraussetzungen, gerechnet mit rationalen Zahlen (nur einfache Formeln).
Ergebnisse: "befund", "ohne Befund", "nicht geprüft" (Zeitlimit, Typfehler). "besteht nicht" heisst, dass schon
der Satz selbst Fehler hat. Ein Befund ist ein Hinweis, den der Autor beurteilt, kein Fehler.

Aufruf:
  python lean_gegenprobe.py DATEI.lean [--satz NAME ...] [--pruefbefehl "lake env lean --json {datei}"]
         [--arbeitsordner DIR] [--zeitlimit SEK] [--nur-erzeugen DATEI] [--json]
Exitcode 0 ohne Befund, 1 mit Befund, 2 ohne passenden Satz oder ohne Ergebnis.
"""
import argparse
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from lean_ehrlichkeit import PRAEDIKATE, deklarationen, ist_aussage  # noqa: E402

BEFEHL = "lean --json -DautoImplicit=false -DmaxErrors=0 {datei}"
SCHLIESSER = ("first | (linarith; done) | (nlinarith; done) | (simp_all; done) | (norm_num at *; done) | (omega; done)")
# Nur Grundrechenarten, Vergleiche und natuerliche Potenzen lassen sich ueber den rationalen Zahlen ausprobieren.
NICHT_RECHENBAR = re.compile(r"[ℂ∫∑∏∀∃√π‖⟨↦|]|→L|ℝ\s*→|→\s*ℝ|(?<![\w.'])(?:fun|Type|Prop|Fin|Set|deriv|Matrix)\b"
                             r"|(?<![\w'])(?:Real|Complex|Finset|Filter|Set|MeasureTheory)\.|!!\[")
TEXTE = {
    "Widerspruch": "Die Voraussetzungen widersprechen sich. Der Satz sagt nichts; berichtige sie.",
    "Umstellung": "Der Schluss folgt schon aus einer einzigen Voraussetzung. Als Hilfssatz in Ordnung, als Ergebnis fehlt der eigentliche Beweis.",
    "Definition": "Der Schluss gilt allein durch Einsetzen einer Definition. Nenne ihn nicht Ergebnis.",
    "Hypothese": "Der Beweis geht auch ohne diese Voraussetzung. Streiche sie oder erkläre, warum sie nicht eingeht.",
}

TERMPRUEFUNG = '''
open Lean Meta Elab Command in
def missumPutze (e : Expr) : MetaM Expr :=
  Meta.transform e (pre := fun e => do
    match e with
    | .letE _ _ _ b _ => if b.hasLooseBVar 0 then return .continue else return .visit (b.lowerLooseBVars 1 1)
    | .app .. =>
      match e.getAppFn with
      | .lam _ _ b _ =>
        if b.hasLooseBVar 0 then return .continue
        else
          let args := e.getAppArgs
          return .visit (mkAppN (b.lowerLooseBVars 1 1) (args.extract 1 args.size))
      | _ => return .continue
    | _ => return .continue)

open Lean Meta Elab Command in
run_cmd do
  let env ← getEnv
  let names := env.constants.foldStage2 (fun ns n ci => match ci with | .thmInfo _ => ns.push n | _ => ns) (#[] : Array Name)
  for n in names do
    let some range ← findDeclarationRanges? n | continue
    let axioms ← collectAxioms n
    let offen := axioms.contains ``sorryAx
    let some ci := env.find? n | continue
    let mut leer : Array String := #[]
    unless offen do
      if let some v := ci.value? (allowOpaque := true) then
        leer ← liftTermElabM do
          lambdaTelescope v fun xs body => do
            let body ← missumPutze body
            let ziel ← instantiateForall ci.type xs
            let mut leer : Array String := #[]
            for i in [0:xs.size] do
              let x := xs[i]!
              unless (← isProp (← inferType x)) do continue
              if (← x.fvarId!.getBinderInfo).isInstImplicit then continue
              let mut benutzt := body.containsFVar x.fvarId! || ziel.containsFVar x.fvarId!
              for j in [i+1:xs.size] do
                if (← inferType xs[j]!).containsFVar x.fvarId! then benutzt := true
              unless benutzt do leer := leer.push (toString (← x.fvarId!.getUserName))
            return leer
    logInfo (MessageData.ofFormat (Std.Format.text ("MISSUM_PROBE:" ++ (Json.mkObj [
      ("zeile", toJson range.selectionRange.pos.line), ("offen", toJson offen), ("unbenutzt", toJson leer)]).compress)))
'''


def abschluss(roh, ende):
    """Schliesst offene namespace/section-Bloecke nach einer abgeschnittenen Datei."""
    offen = []
    for m in re.finditer(r"(?m)^[ \t]*(namespace\s+(\S+)|noncomputable\s+section\b|section(?:[ \t]+(\S+))?|end\b(?:[ \t]+(\S+))?)", roh[:ende]):
        t = m.group(1)
        if t.startswith("namespace"):
            offen.append("end " + m.group(2))
        elif t.startswith("end"):
            if offen:
                offen.pop()
        elif t.startswith("noncomputable"):
            offen.append("end")
        else:
            offen.append("end" + (" " + m.group(3) if m.group(3) else ""))
    return "\n\n" + "\n\n".join(reversed(offen)) + "\n"


def hypothesen(d):
    """Gruppen (namen, start, ende) mit Aussage-Typ, auch implizite; Positionen des Typs im Binderteil."""
    for art, namen, typ, s, e in d["binder"]:
        if art != "[" and namen and (ist_aussage(typ) or all(re.fullmatch(r"_?[hH][\w']*", n) for n in namen)):
            yield namen, s, e


def ohne_nachsatz(text):
    """Docstring oder Kommentar des naechsten Satzes gehoert nicht zu diesem Satz."""
    text = text.rstrip()
    while True:
        m = re.search(r"(/--?(?:(?!-/).)*-/|--[^\n]*)\s*$", text, re.S)
        if not m or m.start() == 0:
            return text
        text = text[:m.start()].rstrip()


def baue(roh, gewaehlt=None):
    """Kopie der Datei mit allen Proben. Liefert (quelltext, saetze, abschnitte)."""
    roh = re.sub(r"(?m)^[ \t]*import[ \t]+[^\r\n]+$", "", roh.replace("\r\n", "\n"))
    _, dekl = deklarationen(roh)
    defs = [d["name"].split(".")[-1] for d in dekl if d["art"] in ("def", "abbrev") and d["name"]]
    text, pos, saetze, abschnitte = "import Lean\nimport Mathlib\n", 0, [], []

    def haenge(stueck, eintrag=None):
        nonlocal text
        if eintrag is not None:
            fuehrend = len(stueck) - len(stueck.lstrip("\n"))
            anfang = text.count("\n") + fuehrend + 1
            abschnitte.append((anfang, anfang + stueck.strip("\n").count("\n"), eintrag))
        text += stueck

    for d in dekl:
        if d["art"] not in ("theorem", "lemma") or not d["name"]:
            continue
        kurz = d["name"].split(".")[-1]
        if gewaehlt and kurz not in gewaehlt and d["name"] not in gewaehlt:
            continue
        satz = ohne_nachsatz(roh[d["start"]:d["ende"]])
        haenge(roh[pos:d["start"]])
        haenge(satz, dict(satz=kurz, probe="ORIGINAL"))
        pos = d["start"] + len(satz)
        saetze.append(kurz)
        # Signatur ab dem Schluesselwort: Attribute wie simp duerfen nicht auf die Proben uebergehen.
        wort = re.search(r"\b(?:theorem|lemma)\b", satz).start()
        name_ende = d["binder_start"] - d["start"]
        sig = satz[name_ende:d["beweis_start"] - d["start"]]
        sig = re.sub(r":=\s*$", "", sig.rstrip()).rstrip()
        beweis = satz[d["beweis_start"] - d["start"]:]
        gruppen = list(hypothesen(d))
        namen = [n for g, _, _ in gruppen for n in g]
        schluss = d["schluss"].strip()
        bedingt = "→" in schluss and not re.search(r"ℝ\s*→|→\s*ℝ", schluss)

        def probe(art, kopf, rumpf, **mehr):
            haenge(f"\n\ntheorem missumProbe{len(abschnitte)}{kopf} :={rumpf}", dict(satz=kurz, probe=art, **mehr))

        def versuch(taktik):
            return f" by\n  first\n  | ({taktik}; done)\n  | sorry"

        if (gruppen or bedingt) and not re.search(r"(?:^|→)\s*False$", schluss):
            probe("Widerspruch", sig, versuch("intros; exfalso; " + SCHLIESSER))
        if gruppen or bedingt:
            einzeln = [f"linarith only [{n}]" for n in namen if re.fullmatch(r"[^\W\d][\w']*", n)]
            wege = ["assumption", "(symm; assumption)", "(constructor <;> assumption)"] + einzeln
            probe("Umstellung", sig, versuch("intros; first | " + " | ".join(wege)))
        if any(re.search(r"(?<![\w.'])" + re.escape(x) + r"(?![\w'])", schluss) for x in defs):
            probe("Definition", sig, versuch("intros; first | rfl | (constructor <;> rfl)"))
        eigener_name = re.search(r"(?<![\w.'])" + re.escape(kurz) + r"(?![\w'])", beweis)
        for g, s, e in gruppen:
            if not eigener_name:
                probe("Hypothese", sig[:s] + " (" + sig[s:e].strip() + ") ∨ True" + sig[e:], beweis, hypothese=", ".join(g))
        if gruppen and not defs and not NICHT_RECHENBAR.search(sig) and not any(p in sig for p in PRAEDIKATE):
            probe("Erfuellbar", sig.replace("ℝ", "ℚ"),
                  " by\n  intros; exfalso; subst_vars; plausible (config := { randomSeed := some 7 })")
    haenge(roh[pos:])
    haenge(abschluss(roh, len(roh)))
    haenge(TERMPRUEFUNG)
    return text, saetze, abschnitte


def werte_aus(saetze, abschnitte, meldungen):
    """Ordnet die Meldungen (zeile, art, text) den Proben zu."""
    def abschnitt(zeile):
        return next((i for i, (a, b, _) in enumerate(abschnitte) if a <= zeile <= b), None)

    fehler, stand = {}, {}
    for zeile, art, text in meldungen:
        if text.startswith("MISSUM_PROBE:"):
            wert = json.loads(text.split(":", 1)[1])
            i = abschnitt(wert["zeile"])
            if i is not None:
                stand[i] = wert
        elif art == "error" and (i := abschnitt(zeile)) is not None:
            fehler.setdefault(i, text)
    befunde, erfuellbar = [], []

    def melde(satz, probe, ergebnis, **mehr):
        eintrag = dict(satz=satz, probe=probe, ergebnis=ergebnis, **mehr)
        if ergebnis == "befund":
            eintrag["bedeutung"] = TEXTE[probe]
        befunde.append(eintrag)

    for kopf, (_, _, eintrag) in enumerate(abschnitte):
        if eintrag["probe"] != "ORIGINAL":
            continue
        satz = eintrag["satz"]
        if kopf in fehler or stand.get(kopf, {}).get("offen"):
            melde(satz, "ORIGINAL", "besteht nicht", grund=fehler.get(kopf, "Der Beweis ist unvollständig.")[:400])
            continue
        unbenutzt = stand.get(kopf, {}).get("unbenutzt")
        gemeldet, vorher = set(), len(befunde)
        for i in range(kopf + 1, len(abschnitte)):
            p = abschnitte[i][2]
            if p["probe"] == "ORIGINAL":
                break
            if p["probe"] == "Erfuellbar":
                if "counter-example" in fehler.get(i, ""):
                    erfuellbar.append(satz)
                continue
            bewiesen = i not in fehler and i in stand and not stand[i]["offen"]
            if p["probe"] == "Hypothese":
                frei = [n for n in p["hypothese"].split(", ") if n in (unbenutzt or [])]
                if bewiesen or frei:
                    h = p["hypothese"] if bewiesen else ", ".join(frei)
                    gemeldet.update(h.split(", "))
                    melde(satz, "Hypothese", "befund", hypothese=h)
                elif unbenutzt is not None:
                    melde(satz, "Hypothese", "ohne Befund", hypothese=p["hypothese"])
                else:
                    melde(satz, "Hypothese", "nicht geprüft", hypothese=p["hypothese"], grund=fehler.get(i, "kein Ergebnis")[:200])
            elif bewiesen:
                melde(satz, p["probe"], "befund")
            elif i in stand and i not in fehler:
                melde(satz, p["probe"], "ohne Befund")
            else:
                melde(satz, p["probe"], "nicht geprüft", grund=fehler.get(i, "kein Ergebnis")[:200])
        for n in unbenutzt or []:
            if n not in gemeldet and "✝" not in n and "_hyg" not in n:
                melde(satz, "Hypothese", "befund", hypothese=n)
        if len(befunde) == vorher:
            melde(satz, "-", "ohne Befund", grund="Keine Voraussetzung und keine eigene Definition: Hier ist nichts zu prüfen.")
    return befunde, erfuellbar


def lies_meldungen(ausgabe):
    """Liest `lean --json`; einfache Textmeldungen gehen auch."""
    aus = []
    for zeile in ausgabe.splitlines():
        try:
            m = json.loads(zeile)
            aus.append((m["pos"]["line"], m["severity"], m["data"]))
            continue
        except (ValueError, KeyError, TypeError):
            pass
        t = re.match(r"^.*?\.lean:(\d+):\d+: (error|warning|info)(?:\([^)]*\))?: (.*)$", zeile)
        if t:
            aus.append((int(t.group(1)), t.group(2), t.group(3)))
        elif aus:
            aus[-1] = (*aus[-1][:2], aus[-1][2] + "\n" + zeile)
    return aus


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("datei")
    ap.add_argument("--satz", nargs="*", help="nur diese Saetze (Standard: alle theorem/lemma der Datei)")
    ap.add_argument("--pruefbefehl", default=BEFEHL)
    ap.add_argument("--arbeitsordner", default=None, help="Arbeitsordner fuer den Pruefbefehl (z. B. das Lean-Projekt)")
    ap.add_argument("--zeitlimit", type=int, default=600)
    ap.add_argument("--nur-erzeugen", metavar="DATEI", help="die Probendatei nur schreiben, nicht pruefen")
    ap.add_argument("--json", action="store_true")
    a = ap.parse_args()
    text, saetze, abschnitte = baue(Path(a.datei).read_text(encoding="utf-8-sig"), a.satz)
    if not saetze:
        print("Kein passender Satz gefunden.")
        return 2
    if a.nur_erzeugen:
        Path(a.nur_erzeugen).write_text(text, encoding="utf-8", newline="\n")
        print(f"{len(abschnitte) - len(saetze)} Proben zu {len(saetze)} Sätzen in {a.nur_erzeugen} geschrieben.")
        return 0
    zeitlimit = False
    with tempfile.TemporaryDirectory(prefix="gegenprobe_") as ordner:
        pfad = Path(ordner) / "Proben.lean"
        pfad.write_text(text, encoding="utf-8", newline="\n")
        befehl = [teil.replace("{datei}", str(pfad)) for teil in a.pruefbefehl.split()]
        try:
            r = subprocess.run(befehl, capture_output=True, text=True, encoding="utf-8", errors="replace",
                               timeout=a.zeitlimit, cwd=a.arbeitsordner)
            ausgabe = r.stdout + "\n" + r.stderr
        except subprocess.TimeoutExpired as abbruch:
            zeitlimit = True
            ausgabe = (abbruch.stdout or b"").decode("utf-8", "replace")
    meldungen = lies_meldungen(ausgabe)
    if not zeitlimit and not any(t.startswith("MISSUM_PROBE:") for _, _, t in meldungen):
        print("Lean lieferte kein Ergebnis: " + ausgabe.strip()[:1500], file=sys.stderr)
        return 2
    befunde, erfuellbar = werte_aus(saetze, abschnitte, meldungen)
    treffer = [b for b in befunde if b["ergebnis"] in ("befund", "besteht nicht")]
    if a.json:
        print(json.dumps(dict(datei=a.datei, saetze=saetze, befunde=befunde, erfuellbar=erfuellbar, zeitlimit=zeitlimit),
                         ensure_ascii=False, indent=2))
    else:
        for b in befunde:
            print(f"{b['satz']}: {b['probe']}" + (f" {b['hypothese']}" if "hypothese" in b else "") + f": {b['ergebnis']}"
                  + (f" – {b.get('bedeutung') or b.get('grund')}" if b.get("bedeutung") or b.get("grund") else ""))
        for s in erfuellbar:
            print(f"{s}: Voraussetzungen erfüllbar (Zahlenbeispiel gefunden)")
        print(f"{len(saetze)} Sätze, {len(treffer)} Befund(e).")
    return 1 if treffer else 0


if __name__ == "__main__":
    for strom in (sys.stdout, sys.stderr):
        if hasattr(strom, "reconfigure"):
            strom.reconfigure(encoding="utf-8")
    sys.exit(main())
