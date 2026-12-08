#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Gegenproben fuer Lean-Saetze: absichtlich falsche Varianten muessen scheitern.

Fuer jeden gewaehlten Satz entstehen Varianten (Mutanten):
  A    Schluss verschoben: die letzte Gleichung lhs = rhs wird zu lhs = (rhs) + 1.
       Wird A bewiesen, sind die Voraussetzungen widerspruechlich oder der Schluss ist leer.
  B:h  Hypothese entwertet: (h : P) wird zu (h : (P) ∨ True), der Name bleibt.
       Wird B:h bewiesen, traegt h nichts zum Beweis bei (Scheinhypothese) - streichen oder Aussage pruefen.
Jede Variante wird mit dem Pruefbefehl uebersetzt. "gescheitert" ist das gewuenschte Ergebnis,
"UEBERLEBT" ist ein Befund. Der Originalsatz wird zuerst geprueft; scheitert er, sind die Gegenproben
nicht aussagekraeftig.

Aufruf:
  python lean_gegenprobe.py DATEI.lean [--satz NAME ...] [--pruefbefehl "lake env lean -DwarningAsError=true {datei}"]
         [--arbeitsordner DIR] [--parallel N] [--zeitlimit SEK] [--nur-erzeugen ORDNER] [--json]
Ohne Lean-Umgebung: --nur-erzeugen schreibt die Varianten als Dateien, die man einzeln mit dem eigenen
Pruefwerkzeug (in Missum: math.formalProof mit source) prueft.
"""
import argparse
import concurrent.futures as cf
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from lean_ehrlichkeit import aussage_binder, deklarationen, gleichheitszeichen, oben  # noqa: E402


def abschluss(roh, ende):
    """Schliesst offene namespace/section-Bloecke nach einer abgeschnittenen Datei."""
    offen = []
    for m in re.finditer(r"(?m)^[ \t]*(namespace\s+(\S+)|noncomputable\s+section\b|section(?:\s+(\S+))?|end\b(?:\s+(\S+))?)", roh[:ende]):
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


def varianten(roh, d):
    """Liefert (kennung, beschreibung, quelltext) fuer einen Satz."""
    kopf = roh[:d["start"]]
    rest_ende = abschluss(roh, d["ende"])
    satz = roh[d["start"]:d["ende"]].rstrip()
    # Docstring oder Kommentar des naechsten Satzes gehoert nicht zu diesem Satz
    while True:
        m = re.search(r"(/--?(?:(?!-/).)*-/|--[^\n]*)\s*$", satz, re.S)
        if not m or m.start() == 0:
            break
        satz = satz[:m.start()].rstrip()
    aus = [("ORIGINAL", "unveränderter Satz (muss bestehen)", kopf + satz + rest_ende)]
    # A: letzte Gleichung im Schluss verschieben
    s_rel, e_rel = d["schluss_start"] - d["start"], d["schluss_ende"] - d["start"]
    schluss = satz[s_rel:e_rel]
    gl = gleichheitszeichen(schluss)
    if gl:
        g = gl[-1]
        rechts = schluss[g + 1:]
        ende_rechts = len(rechts)
        for op in ("∧", "∨", "↔", "→"):
            for p in oben(rechts, op):
                ende_rechts = min(ende_rechts, p)
        neu_rechts = " (" + rechts[:ende_rechts].strip() + ") + 1 " + rechts[ende_rechts:]
        neuer_schluss = schluss[:g + 1] + neu_rechts
        aus.append(("A", "Schluss verschoben: rhs -> (rhs) + 1", kopf + satz[:s_rel] + neuer_schluss + satz[e_rel:] + rest_ende))
    # B: jede explizite Hypothesengruppe entwerten: (h : P) -> (h : (P) ∨ True).
    # P bleibt im Typ, damit seine Variablen benutzt bleiben (sonst bricht der Linter die Variante ab),
    # aber aus h laesst sich P nicht mehr gewinnen.
    hyp_namen = {n for n, _ in aussage_binder(d)}
    for art, namen, typ, s, e in d["binder"]:
        if art != "(" or not namen or not set(namen) <= hyp_namen:
            continue
        s_abs, e_abs = d["binder_start"] + s - d["start"], d["binder_start"] + e - d["start"]
        mut = satz[:s_abs] + " (" + satz[s_abs:e_abs].strip() + ") ∨ True" + satz[e_abs:]
        aus.append(("B:" + ",".join(namen), f"Hypothese {', '.join(namen)} entwertet (P ∨ True)", kopf + mut + rest_ende))
    return aus


def pruefe(quelltext, befehl, ordner, zeitlimit, arbeitsordner):
    with tempfile.NamedTemporaryFile("w", suffix=".lean", dir=ordner, delete=False, encoding="utf-8") as f:
        f.write(quelltext)
        pfad = f.name
    try:
        r = subprocess.run(befehl.replace("{datei}", '"' + pfad + '"'), shell=True, capture_output=True,
                           text=True, encoding="utf-8", errors="replace", timeout=zeitlimit, cwd=arbeitsordner)
        return r.returncode, (r.stdout + r.stderr)[-1500:]
    except subprocess.TimeoutExpired:
        return 124, "Zeitlimit überschritten"
    finally:
        Path(pfad).unlink(missing_ok=True)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("datei")
    ap.add_argument("--satz", nargs="*", help="nur diese Saetze (Standard: alle theorem/lemma der Datei)")
    ap.add_argument("--pruefbefehl", default="lake env lean -DwarningAsError=true {datei}")
    ap.add_argument("--arbeitsordner", default=None, help="Arbeitsordner fuer den Pruefbefehl (z. B. das Lean-Projekt)")
    ap.add_argument("--parallel", type=int, default=1)
    ap.add_argument("--zeitlimit", type=int, default=600)
    ap.add_argument("--nur-erzeugen", metavar="ORDNER", help="Varianten nur als Dateien schreiben, nicht pruefen")
    ap.add_argument("--json", action="store_true")
    a = ap.parse_args()
    roh = Path(a.datei).read_text(encoding="utf-8-sig")
    _, dekl = deklarationen(roh)
    saetze = [d for d in dekl if d["art"] in ("theorem", "lemma") and (not a.satz or d["name"].split(".")[-1] in a.satz)]
    if not saetze:
        print("Kein passender Satz gefunden.")
        return 2
    auftraege = [(d["name"], k, b, q) for d in saetze for k, b, q in varianten(roh, d)]
    if a.nur_erzeugen:
        ziel = Path(a.nur_erzeugen)
        ziel.mkdir(parents=True, exist_ok=True)
        for name, k, b, q in auftraege:
            (ziel / f"{name}__{k.replace(':', '_').replace(',', '_')}.lean").write_text(q, encoding="utf-8")
        print(f"{len(auftraege)} Varianten in {ziel} geschrieben. ORIGINAL muss bestehen, alle anderen müssen scheitern.")
        return 0
    ordner = tempfile.mkdtemp(prefix="gegenprobe_")
    with cf.ThreadPoolExecutor(max_workers=max(1, a.parallel)) as ex:
        ergebnisse = list(ex.map(lambda t: (t[0], t[1], t[2], *pruefe(t[3], a.pruefbefehl, ordner, a.zeitlimit, a.arbeitsordner)), auftraege))
    befunde, zeilen = [], []
    for name in dict.fromkeys(n for n, *_ in ergebnisse):
        eigene = [e for e in ergebnisse if e[0] == name]
        orig = next(e for e in eigene if e[1] == "ORIGINAL")
        if orig[3] != 0:
            zeilen.append(f"{name}: ORIGINAL besteht nicht (Exitcode {orig[3]}) – Gegenproben nicht aussagekräftig.\n{orig[4]}")
            befunde.append(dict(satz=name, variante="ORIGINAL", ergebnis="besteht nicht"))
            continue
        for _, k, b, rc, out in eigene:
            if k == "ORIGINAL":
                continue
            ok = rc != 0
            zeilen.append(f"{name}: {k:<12} {'gescheitert (gut)' if ok else 'ÜBERLEBT (Befund)'}  – {b}")
            befunde.append(dict(satz=name, variante=k, beschreibung=b, ergebnis="gescheitert" if ok else "ueberlebt"))
    ueberlebt = [b for b in befunde if b["ergebnis"] in ("ueberlebt", "besteht nicht")]
    if a.json:
        print(json.dumps(dict(datei=a.datei, befunde=befunde), ensure_ascii=False, indent=2))
    else:
        print("\n".join(zeilen))
        print(f"{len(befunde)} Gegenproben, {len(ueberlebt)} Befund(e).")
        for b in ueberlebt:
            if b["variante"] == "A":
                print(f"  {b['satz']}: der verschobene Schluss ist beweisbar – Voraussetzungen widersprüchlich oder Schluss leer.")
            elif b["variante"].startswith("B:"):
                print(f"  {b['satz']}: {b['variante'][2:]} trägt nichts zum Beweis bei – streichen oder prüfen, ob der Satz das Behauptete zeigt.")
    return 1 if ueberlebt else 0


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
