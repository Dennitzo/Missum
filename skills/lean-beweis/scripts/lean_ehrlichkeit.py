#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Statische Ehrlichkeitspruefung fuer Lean-4-Dateien (ohne Lean-Aufruf).

Findet Muster, mit denen eine Datei kompiliert, aber nichts oder weniger zeigt als behauptet:
Saetze mit Schluss True, Gleichungen X = X, Hypothesen gleich dem Schluss, nur zum Schein benutzte
Hypothesen (Linter-Umgehung), im Ergebnis versteckte Definitionen, reine Zahlenrechnungen, reine
Skalaridentitaeten ohne erklaerte Variablen, Existenzsaetze mit frei waehlbaren Zeugen, verbotene
Woerter der Pruefumgebung und fehlende Kopfbloecke. Optional werden die in einer Publikation genannten
Theoremnamen gegen die Lean-Dateien abgeglichen.

Aufruf:
  python lean_ehrlichkeit.py PFAD [PFAD ...] [--json] [--streng] [--ohne-missum]
         [--publikation Publikation.md --wurzel work]
  python lean_ehrlichkeit.py --nur-publikation --publikation Publikation.md --wurzel work [--json]
PFAD ist eine .lean-Datei oder ein Ordner (rekursiv; Ordner, die mit "." oder "_" beginnen, werden
uebersprungen). Exitcode 1, wenn ein FEHLER gefunden wurde; mit --streng auch bei WARNUNG.
Die Pruefung ist heuristisch: Ein FEHLER ist fast immer echt, eine WARNUNG verlangt einen Blick
auf die Stelle, ein HINWEIS ist eine Frage an den Autor.
"""
import argparse
import difflib
import json
import os
import re
import sys
from pathlib import Path

# Woerter, die die Missum-Pruefumgebung ueberall ablehnt (auch in Kommentaren).
VERBOTEN = {"sorry", "sorryAx", "admit", "axiom", "constant", "set_option", "import", "prelude",
            "run_cmd", "run_tac", "run_elab", "elab", "elab_rules", "macro", "macro_rules", "syntax",
            "initialize", "builtin_initialize", "attribute", "IO", "System", "Lean", "unsafe", "extern",
            "implemented_by", "register_option", "simproc", "builtin_simproc", "native_decide", "ofReduceBool",
            "ofReduceNat", "export", "notation", "infix", "infixl", "infixr", "prefix", "postfix"}
# auch ausserhalb von Missum nie in einem fertigen Beweis
IMMER_VERBOTEN = {"sorry", "sorryAx", "admit", "native_decide", "ofReduceBool", "ofReduceNat"}
# Diese Taktiken benutzen Hypothesen, ohne sie zu nennen.
KONTEXTTAKTIK = re.compile(r"\b(?:linarith|nlinarith|positivity|simp_all|omega|assumption|field_simp|tauto|aesop|gcongr|grind|norm_num\s+at\s+\*|simp\s+at\s+\*)")
PRAEDIKATE = ("HasDerivAt", "HasFDerivAt", "HasStrictDerivAt", "HasDerivWithinAt", "Continuous", "ContinuousOn",
              "ContinuousAt", "Differentiable", "DifferentiableAt", "DifferentiableOn", "Summable", "HasSum",
              "IntervalIntegrable", "Integrable", "Measurable", "Tendsto", "Function.Injective",
              "Function.Surjective", "Monotone", "StrictMono", "Antitone", "IsOpen", "IsClosed", "Convex")
OEFFNEN, SCHLIESSEN = "([{⦃⟨", ")]}⦄⟩"
DEKL = re.compile(r"^(?:@\[[^\]]*\]\s*)?(?:(?:private|protected|noncomputable|nonrec)\s+)*"
                  r"(theorem|lemma|def|abbrev|example|instance)\b[ \t]*([^\s(:{\[⦃]*)", re.M)
BLOCKENDE = re.compile(r"^(?:end\b|namespace\b|section\b|noncomputable\s+section\b|open\b|variable\b)", re.M)


def ohne_kommentare(text):
    """Ersetzt Kommentare und Zeichenketten durch Leerzeichen; Laenge und Zeilen bleiben erhalten."""
    aus, i, n, tiefe, in_str = [], 0, len(text), 0, False
    while i < n:
        c = text[i]
        if tiefe:
            if text.startswith("/-", i):
                tiefe += 1; aus.append("  "); i += 2; continue
            if text.startswith("-/", i):
                tiefe -= 1; aus.append("  "); i += 2; continue
            aus.append("\n" if c == "\n" else " "); i += 1; continue
        if in_str:
            if c == "\\" and i + 1 < n:
                aus.append("  "); i += 2; continue
            if c == '"':
                in_str = False
            aus.append("\n" if c == "\n" else " "); i += 1; continue
        if text.startswith("--", i):
            j = text.find("\n", i)
            j = n if j < 0 else j
            aus.append(" " * (j - i)); i = j; continue
        if text.startswith("/-", i):
            tiefe = 1; aus.append("  "); i += 2; continue
        if c == '"':
            in_str = True; aus.append(" "); i += 1; continue
        aus.append(c); i += 1
    return "".join(aus)


def norm(s):
    return re.sub(r"\s+", " ", s).strip()


def token(s):
    return re.findall(r"[A-Za-z_][\w'.]*|\d+|[^\s\w]", s)


def ohne_aussenklammern(s):
    s = s.strip()
    while s.startswith("(") and s.endswith(")") and passende_klammer(s, 0) == len(s) - 1:
        s = s[1:-1].strip()
    return s


def passende_klammer(s, i):
    tiefe = 0
    for j in range(i, len(s)):
        if s[j] in OEFFNEN:
            tiefe += 1
        elif s[j] in SCHLIESSEN:
            tiefe -= 1
            if tiefe == 0:
                return j
    return -1


def oben(s, muster):
    """Positionen von muster auf Klammertiefe 0."""
    tiefe, treffer = 0, []
    for j, c in enumerate(s):
        if c in OEFFNEN:
            tiefe += 1
        elif c in SCHLIESSEN:
            tiefe -= 1
        elif tiefe == 0 and s.startswith(muster, j):
            treffer.append(j)
    return treffer


def gleichheitszeichen(s):
    """Positionen einzelner '=' auf Tiefe 0 (nicht :=, ==, <=, >=, =>, !=)."""
    return [j for j in oben(s, "=")
            if (j == 0 or s[j - 1] not in ":=<>!") and (j + 1 >= len(s) or s[j + 1] not in "=>")]


def zeile(text, pos):
    return text.count("\n", 0, pos) + 1


def binder(text):
    """Zerlegt den Binderteil in Gruppen: (art, [namen], typ, start, ende) mit Positionen relativ zu text."""
    gruppen, j = [], 0
    while j < len(text):
        c = text[j]
        if c in "({[⦃":
            k = passende_klammer(text, j)
            if k < 0:
                break
            inhalt = text[j + 1:k]
            dp = [p for p in oben(inhalt, ":") if not inhalt.startswith(":=", p)]
            if dp:
                namen = inhalt[:dp[0]].split()
                typ = inhalt[dp[0] + 1:]
                typ_start = j + 1 + dp[0] + 1
                gruppen.append((c, namen, typ, typ_start, typ_start + len(typ)))
            else:
                gruppen.append((c, [], inhalt, j + 1, k))
            j = k + 1
        else:
            j += 1
    return gruppen


def ist_aussage(typ):
    t = norm(typ)
    if re.search(r"(?<![:<>=!])=(?![=>])|≠|≤|≥|<|>|↔|∣|¬|∀|∃|\bTrue\b|\bFalse\b", t):
        return True
    return any(t.startswith(p) for p in PRAEDIKATE)


def deklarationen(roh):
    """Liefert die Deklarationen mit Signatur-, Binder-, Schluss- und Beweisteil (Positionen in roh)."""
    code = ohne_kommentare(roh)
    treffer = list(DEKL.finditer(code))
    ergebnisse = []
    for nr, m in enumerate(treffer):
        start = m.start()
        ende = treffer[nr + 1].start() if nr + 1 < len(treffer) else len(code)
        be = BLOCKENDE.search(code, m.end(), ende)
        if be:
            ende = be.start()
        teil = code[start:ende]
        art, name = m.group(1), m.group(2)
        nach_name = m.end() - start
        # Das := eines `let x := …` in der Aussage beginnt nicht den Beweis.
        zuw = [p for p in oben(teil, ":=") if p >= nach_name and not re.search(r"\b(?:let|have)\s[^\n;]*$", teil[nach_name:p])]
        sig_ende = zuw[0] if zuw else len(teil)
        sig = teil[nach_name:sig_ende]
        dp = [p for p in oben(sig, ":") if not sig.startswith(":=", p)]
        if dp:
            binder_text, schluss = sig[:dp[0]], sig[dp[0] + 1:]
            schluss_start = start + nach_name + dp[0] + 1
        else:
            binder_text, schluss, schluss_start = sig, "", start + nach_name + len(sig)
        beweis = teil[sig_ende + 2:] if zuw else ""
        ergebnisse.append(dict(
            art=art, name=name, start=start, ende=ende, binder_text=binder_text,
            binder_start=start + nach_name, binder=binder(binder_text), schluss=schluss,
            schluss_start=schluss_start, schluss_ende=schluss_start + len(schluss),
            beweis=beweis, beweis_start=start + sig_ende + 2))
    return code, ergebnisse


ZAHL = r"\(?\s*-?\d+(?:\.\d+)?(?:\s*/\s*\d+)?(?:\s*:\s*[ℝℕℤℚℂ])?\s*\)?"
SKALAR = re.compile(r"[ℝℂ]")
BEZEICHNER = re.compile(r"(?<![\w.'])[A-Za-z_][\w'.]*")
# Die Aussagezeile sagt, wofuer eine Variable steht, die keine Ausgangsgroesse ist.
ERKLAERT = re.compile(r"nicht\s+formalisiert|geht\s+als\b.*?\bein\b|\bjet\b", re.I | re.S)


def oben_teile(s, trenner=","):
    """Zerlegt s an trenner auf Klammertiefe 0."""
    teile, letzter = [], 0
    for p in oben(s, trenner):
        teile.append(s[letzter:p]); letzter = p + len(trenner)
    return teile + [s[letzter:]]


def existenz_variablen(schluss):
    """Namen der fuehrenden Existenzquantoren des Schlusses (∃ (f g : ℝ) t, ∃ u, ...)."""
    namen, rest = [], schluss.strip()
    while rest.startswith("∃"):
        komma = oben(rest, ",")
        if not komma:
            break
        kopf = rest[1:komma[0]]
        gruppen = binder(kopf)
        if gruppen:
            namen += [n for _, ns, _, _, _ in gruppen for n in ns]
        else:
            namen += kopf.split(":")[0].split()
        rest = rest[komma[0] + 1:].strip()
    return namen, rest


def zeugen(beweis):
    """Die im Beweis zuerst angegebenen Zeugen: ⟨a, b, …⟩ als Term, refine/exact ⟨a, b, …⟩ oder use a, b."""
    m = re.match(r"\s*(?::=)?\s*⟨", beweis) or re.search(r"\b(?:refine|exact)\s*⟨", beweis)
    if m:
        ende = passende_klammer(beweis, m.end() - 1)
        return oben_teile(beweis[m.end():ende]) if ende > 0 else []
    m = re.search(r"\b(?:use|exists|existsi)\s+([^\n;]+)", beweis)
    return oben_teile(m.group(1)) if m else []


def aussage_binder(d):
    """Explizite Hypothesen: Aussage-Typ oder Name nach der ueblichen Konvention h..., H..."""
    for art, namen, typ, s, e in d["binder"]:
        if art == "(" and namen and (ist_aussage(typ) or all(re.fullmatch(r"_?[hH][\w']*", n) for n in namen)):
            for n in namen:
                yield n, typ


class Bericht:
    def __init__(self):
        self.funde = []

    def add(self, datei, zeile_, stufe, regel, text):
        self.funde.append(dict(datei=str(datei), zeile=zeile_, stufe=stufe, regel=regel, text=text))


def pruefe_datei(pfad, bericht, missum=True):
    roh = Path(pfad).read_text(encoding="utf-8-sig")
    code, dekl = deklarationen(roh)

    # K1 Kopfblock, K2 Importe, K3 verbotene Woerter
    if missum:
        kopf = re.match(r"\s*/-(.*?)-/", roh, re.S)
        if not kopf or not all(k in kopf.group(1) for k in ("Beweis:", "Kapitel:", "Baut auf:", "Aussage:")):
            bericht.add(pfad, 1, "HINWEIS", "K1", "Kopfblock mit Beweis, Kapitel, Baut auf, Aussage fehlt oder ist unvollständig (Pflicht in Forschungsprojekten).")
        else:
            kap = re.search(r"^Kapitel:\s*(.*)$", kopf.group(1), re.M)
            if kap and not re.fullmatch(r"\d+|[IVX]+", kap.group(1).strip()):
                bericht.add(pfad, 1, "HINWEIS", "K1", f"Kapitel ist keine Nummer: „{kap.group(1).strip()}“.")
        for m in re.finditer(r"^[ \t]*import[ \t]+(\S+)", code, re.M):
            if not re.fullmatch(r"(?:Mathlib|Std|Init)(?:\.[A-Za-z0-9_]+)*", m.group(1)):
                bericht.add(pfad, zeile(roh, m.start()), "FEHLER", "K2", f"Import {m.group(1)}: nur Mathlib, Std, Init erlaubt.")
        ohne_import = re.sub(r"(?m)^[ \t]*import[ \t]+[^\r\n]+$", "", roh)
        woerter = set(re.findall(r"[^\W]+", ohne_import, re.UNICODE))
        for w in sorted(woerter & VERBOTEN):
            pos = re.search(r"(?<![\w])" + re.escape(w) + r"(?![\w])", ohne_import)
            bericht.add(pfad, zeile(ohne_import, pos.start()) if pos else 1, "FEHLER", "K3",
                        f"Verbotenes Wort „{w}“ (auch in Kommentaren unzulässig).")
        if "#" in ohne_import:
            bericht.add(pfad, zeile(ohne_import, ohne_import.index("#")), "FEHLER", "K3", "Zeichen # ist unzulässig.")
    else:
        for w in sorted(set(re.findall(r"[^\W]+", code)) & IMMER_VERBOTEN):
            pos = re.search(r"(?<![\w])" + re.escape(w) + r"(?![\w])", code)
            bericht.add(pfad, zeile(code, pos.start()) if pos else 1, "FEHLER", "K3", f"„{w}“: Beweis unvollständig oder unsicher.")

    defs = {d["name"].split(".")[-1]: d for d in dekl if d["art"] in ("def", "abbrev")}
    saetze = [d for d in dekl if d["art"] in ("theorem", "lemma", "example")]
    kopfblock = re.match(r"\s*/-(.*?)-/", roh, re.S)
    aussagezeile = kopfblock.group(1)[kopfblock.group(1).find("Aussage:"):] if kopfblock and "Aussage:" in kopfblock.group(1) else ""
    for d in saetze:
        z = zeile(roh, d["start"])
        name = d["name"] or "example"
        schluss = norm(d["schluss"])
        beweis = d["beweis"]
        # T1 Schluss True
        if ohne_aussenklammern(schluss) == "True":
            bericht.add(pfad, z, "FEHLER", "T1", f"{name}: Schluss ist True – der Satz sagt nichts.")
        # T2 X = X
        g = gleichheitszeichen(ohne_aussenklammern(schluss))
        s0 = ohne_aussenklammern(schluss)
        if len(g) == 1 and norm(s0[:g[0]]) == norm(s0[g[0] + 1:]) and "∧" not in s0 and "↔" not in s0:
            bericht.add(pfad, z, "FEHLER", "T2", f"{name}: beide Seiten der Gleichung sind gleich (X = X).")
        elif norm(beweis) in ("rfl", "by rfl", "Iff.rfl", "by exact rfl", "by trivial"):
            bericht.add(pfad, z, "HINWEIS", "T2", f"{name}: Beweis nur per rfl/trivial – prüfen, ob der Satz mehr als eine Definitionsgleichheit aussagt.")
        hyps = dict(aussage_binder(d))
        # T3 Linter-Umgehung: Hypothese an einen Namen binden, der nie benutzt wird
        binder_namen = {n for _, ns, _, _, _ in d["binder"] for n in ns}
        for m in re.finditer(r"\b(?:have|let|obtain)\s+([A-Za-z_][\w']*)\s*(?::[^\n]*?)?:=\s*([A-Za-z_][\w'.]*)\s*(?=$|\n|;)", beweis, re.M):
            neu, alt = m.group(1), m.group(2)
            if alt not in hyps and alt not in binder_namen:
                continue
            spaeter = beweis[m.end():]
            genannt = re.search(r"(?<![\w.'])" + re.escape(neu) + r"(?![\w'])", spaeter)
            if neu.startswith("_") or not genannt and not KONTEXTTAKTIK.search(spaeter):
                bericht.add(pfad, zeile(roh, d["beweis_start"] + m.start()), "FEHLER", "T3",
                            f"{name}: „{norm(m.group(0))}“ bindet die Hypothese an einen Namen, der nie benutzt wird "
                            "(Linter-Umgehung). Hypothese wirklich verwenden oder aus der Aussage streichen.")
        # T4 unterstrichene Aussage-Hypothesen
        for art, namen, typ, s, e in d["binder"]:
            if art == "(" and ist_aussage(typ):
                for n in namen:
                    if n.startswith("_"):
                        bericht.add(pfad, z, "WARNUNG", "T4", f"{name}: Hypothese {n} ist als unbenutzt markiert – gehört sie in die Aussage?")
        # T5 Hypothese = Schluss
        for n, typ in hyps.items():
            if schluss and ohne_aussenklammern(norm(typ)) == ohne_aussenklammern(schluss):
                bericht.add(pfad, z, "FEHLER", "T5", f"{name}: Hypothese {n} ist wörtlich der Schluss (Zirkelschluss).")
        # T6 Ergebnis in einer eigenen Definition versteckt
        for dn, dd in defs.items():
            aufruf = re.search(r"(?<![\w.'])" + re.escape(dn) + r"(?![\w'])", d["schluss"])
            if not aufruf:
                continue
            andere = [x for x in saetze if x is not d and re.search(r"(?<![\w.'])" + re.escape(dn) + r"(?![\w'])", x["schluss"] + x["binder_text"])]
            auspacken = re.search(r"\b(?:unfold|delta|dsimp only|simp only|rw|simp)\b[^\n]*(?<![\w.'])" + re.escape(dn) + r"(?![\w'])", beweis)
            ohne_schein = re.sub(r"\b(?:have|let|obtain)\s+_\w*\s*(?::[^\n]*?)?:=\s*[A-Za-z_][\w'.]*", "", beweis)
            benutzt = [n for n in hyps if re.search(r"(?<![\w.'])" + re.escape(n) + r"(?![\w'])", ohne_schein)]
            if andere or not auspacken or benutzt:
                continue
            # Deckung: Besteht die eingesetzte Definition im Wesentlichen aus den Groessen des restlichen Schlusses?
            params = [n for art, ns, _, _, _ in dd["binder"] if art == "(" for n in ns]
            rest, args, j = d["schluss"][aufruf.end():], [], 0
            while len(args) < len(params):
                m_ws = re.match(r"\s*", rest[j:])
                j += m_ws.end()
                if j < len(rest) and rest[j] in "(⟨":
                    k = passende_klammer(rest, j)
                    if k < 0:
                        break
                    args.append(rest[j:k + 1]); j = k + 1
                else:
                    m_at = re.match(r"[A-Za-z_\d][\w'.]*", rest[j:])
                    if not m_at:
                        break
                    args.append(m_at.group(0)); j += m_at.end()
            koerper = dd["beweis"]
            for p_, a_ in zip(params, args):
                koerper = re.sub(r"(?<![\w.'])" + re.escape(p_) + r"(?![\w'])", lambda _m, a_=a_: a_, koerper)
            schluss_ohne = d["schluss"][:aufruf.start()] + " " + rest[j:]
            tk_def, tk_rest = token(koerper), token(schluss_ohne)
            aehnlich = difflib.SequenceMatcher(None, tk_def, tk_rest, autojunk=False).ratio() if tk_def and tk_rest else 0.0
            if len(tk_def) <= 40 and aehnlich >= 0.6:
                bericht.add(pfad, z, "WARNUNG", "T6",
                            f"{name}: packt nur die eigens eingeführte Definition {dn} aus, ohne eine Hypothese zu verwenden, "
                            "und deren Inhalt steht schon im Schluss – das Ergebnis steckt vermutlich in der Definition. "
                            "Mit lean_gegenprobe.py prüfen.")
        # T8 reine Skalaridentitaet: nur reelle/komplexe Variablen, keine Definition, keine Funktion, keine
        # Gleichungshypothese, und die Aussagezeile sagt nichts ueber abgeleitete Groessen
        variablen = [(n, typ) for art, ns, typ, _, _ in d["binder"] if not ist_aussage(typ) for n in ns]
        hyp_typen = [typ for art, ns, typ, _, _ in d["binder"] if ist_aussage(typ)]
        if (len(variablen) >= 2 and all(SKALAR.fullmatch(norm(typ)) for _, typ in variablen)
                and len(gleichheitszeichen(ohne_aussenklammern(schluss))) == 1
                and not any(gleichheitszeichen(norm(t)) for t in hyp_typen)
                and not re.search(r"[∃∀∑∫∏]|\bfun\b", d["schluss"])
                and set(BEZEICHNER.findall(d["schluss"] + " " + " ".join(hyp_typen))) <= {n for n, _ in variablen}
                and not ERKLAERT.search(aussagezeile)):
            bericht.add(pfad, z, "HINWEIS", "T8", f"{name}: Reine Skalaridentität: Steht eine Variable für eine abgeleitete Größe? "
                        "Beziehung in der Aussagezeile nennen (F11).")
        # T9 Existenzsatz, dessen Zeugen frei gewaehlte Zahlen ohne Bezug zu einer Definition sind
        gebunden, kern = existenz_variablen(d["schluss"])
        if gebunden and not hyp_typen:
            bezug = set(BEZEICHNER.findall(kern)) - set(gebunden) - {n for n, _ in variablen}
            angegeben = zeugen(beweis)[:len(gebunden)]
            if not bezug and len(angegeben) == len(gebunden) and all(re.fullmatch(ZAHL, a.strip()) for a in angegeben):
                bericht.add(pfad, z, "HINWEIS", "T9", f"{name}: Existenzsatz mit frei gewählten Zahlen. Als Erfüllbarkeits- oder Gegenbeispiel richtig, "
                            "aber kein Beleg für dein Modell (F12).")
        # T7 reine Zahlenrechnung
        if not d["binder"] and schluss and not re.search(r"[A-Za-z_][\w'.]*", re.sub(r"\(\s*[-\d.]+\s*:\s*[ℝℕℤℚℂ]\s*\)", "0", schluss)):
            bericht.add(pfad, z, "HINWEIS", "T7", f"{name}: reine Zahlenrechnung ohne Bezug zu definierten Objekten – als Beispiel kennzeichnen, nicht als Satz über das Modell.")
    return dekl


STOPP = {"propext", "all_pass", "phase", "KernelAccepted", "rfl", "ring", "simp", "field_simp", "linarith",
         "def", "theorem", "lemma", "sorry", "by", "fun", "example", "noncomputable", "trivial", "decide"}


def lean_dateien(ordner):
    """Alle .lean-Dateien unter ordner, sortiert. Ordner mit . oder _ am Anfang (.lake mit Mathlib, _archiv)
    werden gar nicht erst betreten: das Auflisten von .lake kostet auf einer Ordnerfreigabe Minuten."""
    gefunden = []
    for pfad, ordnernamen, dateinamen in os.walk(ordner):
        ordnernamen[:] = [o for o in ordnernamen if not o.startswith((".", "_"))]
        gefunden += [Path(pfad) / d for d in dateinamen if d.endswith(".lean")]
    return sorted(gefunden)


def pruefe_publikation(pub, wurzel, bericht):
    """P1: Im Text als Beleg genannte Satznamen gegen die genannte Lean-Datei abgleichen."""
    text = Path(pub).read_text(encoding="utf-8-sig")
    namen_cache, index = {}, {}
    for datei in lean_dateien(Path(wurzel) / "lean"):
        rel = datei.relative_to(Path(wurzel)).as_posix()
        _, dk = deklarationen(datei.read_text(encoding="utf-8-sig"))
        namen_cache[rel] = {d["name"].split(".")[-1] for d in dk if d["name"]}
        for n in namen_cache[rel]:
            index.setdefault(n, []).append(rel)
    for m in re.finditer(r"`(work/lean/[^`]+?\.lean)`", text):
        rel = m.group(1)[len("work/"):]
        datei = Path(wurzel) / rel
        if not datei.exists():
            bericht.add(pub, zeile(text, m.start()), "FEHLER", "P1", f"Zitierte Lean-Datei fehlt: {m.group(1)}")
            continue
        if rel not in namen_cache:
            _, dk = deklarationen(datei.read_text(encoding="utf-8-sig"))
            namen_cache[rel] = {d["name"].split(".")[-1] for d in dk if d["name"]}
        rest = text[m.end():m.end() + 1200]
        k = len(rest)
        for stop in ("\n\n", "`work/"):
            p = rest.find(stop)
            if p >= 0:
                k = min(k, p)
        if rest.lstrip().startswith("("):
            off = len(rest) - len(rest.lstrip())
            ende = passende_klammer(rest, off)
            if ende > 0:
                k = min(k, ende)
        for n in re.findall(r"`([a-z][A-Za-z0-9_']*)`", rest[:k]):
            if (n in STOPP or re.fullmatch(r"phase\d+\w*", n) or len(n) <= 3
                    or re.fullmatch(r"h[A-Za-z0-9_']{0,4}", n) or "_" not in n and len(n) <= 5):
                continue
            if n in namen_cache[rel]:
                continue
            if n in index:
                bericht.add(pub, zeile(text, m.start()), "WARNUNG", "P1",
                            f"Text nennt `{n}` als Beleg in {m.group(1)}; deklariert ist er in {', '.join('work/' + x for x in index[n])}.")
            else:
                bericht.add(pub, zeile(text, m.start()), "HINWEIS", "P1",
                            f"Text nennt `{n}` bei {m.group(1)}; im Projekt nicht deklariert (Mathlib-Name oder fehlender Satz?).")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("pfade", nargs="*")
    ap.add_argument("--json", action="store_true")
    ap.add_argument("--streng", action="store_true", help="auch WARNUNG fuehrt zu Exitcode 1")
    ap.add_argument("--ohne-missum", action="store_true", help="Kopfblock, Importliste und Wortverbote der Missum-Pruefumgebung nicht pruefen")
    ap.add_argument("--publikation", help="Markdown-Datei, deren Lean-Belege abgeglichen werden")
    ap.add_argument("--nur-publikation", action="store_true",
                    help="nur den Abgleich der Publikation (Regel P1); die Lean-Dateien werden nicht einzeln geprueft")
    ap.add_argument("--wurzel", default="work", help="Ordner, gegen den work/lean/... aufgeloest wird (Standard: work)")
    a = ap.parse_args()
    if a.nur_publikation and not a.publikation:
        ap.error("--nur-publikation braucht --publikation")
    if not a.pfade and not a.nur_publikation:
        ap.error("mindestens ein Pfad wird gebraucht")
    bericht = Bericht()
    dateien = []
    for p in ([] if a.nur_publikation else a.pfade):
        p = Path(p)
        if p.is_dir():
            dateien += lean_dateien(p)
        else:
            dateien.append(p)
    for d in dateien:
        pruefe_datei(d, bericht, missum=not a.ohne_missum)
    if a.publikation:
        pruefe_publikation(a.publikation, a.wurzel, bericht)
    if a.json:
        print(json.dumps(dict(dateien=len(dateien), funde=bericht.funde), ensure_ascii=False, indent=2))
    else:
        for f in bericht.funde:
            print(f"{f['datei']}:{f['zeile']}: {f['stufe']} {f['regel']}: {f['text']}")
        zaehl = {s: sum(1 for f in bericht.funde if f["stufe"] == s) for s in ("FEHLER", "WARNUNG", "HINWEIS")}
        print(f"{len(dateien)} Datei(en): {zaehl['FEHLER']} Fehler, {zaehl['WARNUNG']} Warnungen, {zaehl['HINWEIS']} Hinweise")
    schlecht = any(f["stufe"] == "FEHLER" or (a.streng and f["stufe"] == "WARNUNG") for f in bericht.funde)
    return 1 if schlecht else 0


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
