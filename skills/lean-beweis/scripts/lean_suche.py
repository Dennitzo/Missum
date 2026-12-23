#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Mathlib-Namen suchen: zu einem geratenen Namen oder ein paar Stichworten die aehnlichsten vorhandenen Namen
mit Signatur. Veraltete Namen stehen mit ihrem Nachfolger da.

Aufruf:
  python lean_suche.py FRAGE [FRAGE ...] [--anzahl N] [--pruefbefehl "lake env lean --json {datei}"]
         [--arbeitsordner DIR] [--zeitlimit SEK]
Beispiele fuer FRAGE: div_le_iff, Real.sin_sq, "cos two mul". Ausgabe: JSON.
"""
import argparse
import collections
import difflib
import json
import math
import re
import subprocess
import sys
import tempfile
from pathlib import Path

BEFEHL = "lean --json {datei}"
ERZEUGT = re.compile(r"\.(?:eq_\d+|eq_def|congr_simp|hcongr_\d+|sizeOf_spec|inj|injEq|noConfusion.*|rec.*|casesOn|proof_\d+|match_\d+.*|_.*)$")
VORLAGE = r'''import Mathlib
open Lean Meta Elab Command
run_cmd liftTermElabM do
  let env ← getEnv
  let griff ← IO.FS.Handle.mk "@NAMEN@" .write
  let mut puffer := ""
  let mut anzahl := 0
  for (n, ci) in env.constants.map₁.toList do
    match ci with
    | .thmInfo _ | .defnInfo _ =>
      unless n.isInternalDetail do
        puffer := (puffer ++ n.toString).push '\n'
        anzahl := anzahl + 1
        if anzahl % 4096 == 0 then
          griff.putStr puffer
          puffer := ""
    | _ => pure ()
  griff.putStr puffer
  griff.flush
  let aus ← IO.Process.output { cmd := "@PYTHON@", args := #["-I", "-X", "utf8", "@SKRIPT@", "--auswahl", "@NAMEN@", "@FRAGEN@"] }
  for z in aus.stdout.splitOn "\n" do
    let teile := z.splitOn "\t"
    if teile.length == 2 then
      let n := teile[1]!.toName
      if env.contains n then
        let sig ← PrettyPrinter.ppSignature n
        let neu := match Linter.deprecatedAttr.getParam? env n with
          | some i => (i.newName?.map toString).getD "-"
          | none => ""
        logInfo (MessageData.ofFormat (Std.Format.text ("MISSUM_NAME:" ++ (Json.mkObj [("frage", toJson teile[0]!),
          ("name", toJson n.toString), ("signatur", toJson (sig.fmt.pretty 400)), ("neu", toJson neu)]).compress)))
  unless aus.stderr.isEmpty do logWarning (MessageData.ofFormat (Std.Format.text aus.stderr))
'''


def teile(s):
    s = re.sub(r"[₀₁₂'’]", "", s)
    s = re.sub(r"(?<=[a-z0-9])(?=[A-Z])", "_", s)
    return [t.lower() for t in re.split(r"[_.\s]+", s) if t]


def auswahl(namen, fragen, anzahl):
    """Die aehnlichsten Namen je Frage: gemeinsame seltene Wortteile, Reihenfolge der Teile, Schreibweise."""
    namen = [n for n in namen if n and "«" not in n and not ERZEUGT.search(n)]
    zerlegt = [teile(n) for n in namen]
    haeufig = collections.Counter(t for x in zerlegt for t in set(x))

    def gewicht(t):
        return math.log(len(zerlegt) / (1 + haeufig.get(t, 0))) + 0.5

    gesucht = {t for f in fragen for t in teile(f)}
    stellen = collections.defaultdict(list)
    for i, x in enumerate(zerlegt):
        for t in set(x) & gesucht:
            stellen[t].append(i)
    for frage in fragen:
        ft = teile(frage)
        punkte = collections.Counter()
        for t in set(ft):
            for i in stellen[t]:
                punkte[i] += gewicht(t)
        voll = sum(gewicht(t) for t in set(ft)) or 1

        def wert(i):
            folge = difflib.SequenceMatcher(None, ft, zerlegt[i], autojunk=False).ratio()
            schrift = difflib.SequenceMatcher(None, frage.lower(), namen[i].lower(), autojunk=False).ratio()
            return punkte[i] / voll * 2 + folge * 1.5 + schrift - 0.02 * len(zerlegt[i])

        kandidaten = [i for i, _ in punkte.most_common(400)]
        for i in sorted(kandidaten, key=lambda i: (-wert(i), namen[i]))[:anzahl]:
            yield frage, namen[i]


def main():
    if len(sys.argv) > 2 and sys.argv[1] == "--auswahl":
        auftrag = json.loads(Path(sys.argv[3]).read_text(encoding="utf-8"))
        with open(sys.argv[2], encoding="utf-8") as f:
            for frage, name in auswahl([z.rstrip("\n") for z in f], auftrag["fragen"], auftrag["anzahl"]):
                print(f"{frage}\t{name}")
        return 0
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("fragen", nargs="+")
    ap.add_argument("--anzahl", type=int, default=5)
    ap.add_argument("--pruefbefehl", default=BEFEHL)
    ap.add_argument("--arbeitsordner", default=None)
    ap.add_argument("--zeitlimit", type=int, default=300)
    a = ap.parse_args()
    fragen = list(dict.fromkeys(re.sub(r"\s+", " ", f).strip() for f in a.fragen))
    with tempfile.TemporaryDirectory(prefix="suche_") as ordner:
        o = Path(ordner)
        (o / "fragen.json").write_text(json.dumps(dict(fragen=fragen, anzahl=a.anzahl)), encoding="utf-8")
        lean = VORLAGE
        for platz, wert in (("@NAMEN@", o / "namen.txt"), ("@FRAGEN@", o / "fragen.json"),
                            ("@SKRIPT@", Path(__file__).resolve()), ("@PYTHON@", Path(sys.executable))):
            lean = lean.replace(platz, wert.as_posix())
        (o / "Suche.lean").write_text(lean, encoding="utf-8", newline="\n")
        befehl = [t.replace("{datei}", str(o / "Suche.lean")) for t in a.pruefbefehl.split()]
        try:
            r = subprocess.run(befehl, capture_output=True, text=True, encoding="utf-8", errors="replace",
                               timeout=a.zeitlimit, cwd=a.arbeitsordner)
        except subprocess.TimeoutExpired:
            print(json.dumps(dict(treffer=[], fehler="Zeitlimit überschritten"), ensure_ascii=False))
            return 2
    treffer, probleme = {f: [] for f in fragen}, []
    for zeile in r.stdout.splitlines():
        try:
            m = json.loads(zeile)
        except ValueError:
            continue
        if m["data"].startswith("MISSUM_NAME:"):
            t = json.loads(m["data"].split(":", 1)[1])
            eintrag = dict(name=t["name"], signatur=re.sub(r"^(\S+?)\.\{[^}]*\}", r"\1", re.sub(r"\s+", " ", t["signatur"]))[:600])
            if t["neu"]:
                eintrag["veraltet"] = "kein Nachfolger" if t["neu"] == "-" else "neu: " + t["neu"]
            treffer.setdefault(t["frage"], []).append(eintrag)
        elif m["severity"] == "error":
            probleme.append(m["data"][:600])
    aus = dict(treffer=[dict(frage=f, namen=n) for f, n in treffer.items()])
    if probleme or r.returncode != 0:
        aus["fehler"] = " ".join(probleme) or r.stderr[:600]
    print(json.dumps(aus, ensure_ascii=False, indent=2))
    return 0 if any(treffer.values()) else 2


if __name__ == "__main__":
    for strom in (sys.stdout, sys.stderr):
        if hasattr(strom, "reconfigure"):
            strom.reconfigure(encoding="utf-8")
    sys.exit(main())
