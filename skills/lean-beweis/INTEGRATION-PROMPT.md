# Auftrag: Skill „lean-beweis“ in Missum einbinden

Der Skill liegt vollständig im Ordner `ai-skills/lean-beweis/` (Agent-Skills-Format: `SKILL.md` mit Kopf `name`
und `description`, dazu `referenzen/`, `scripts/`, `beispiele/`). Baue Missum so um, dass die lokale AI ihn wie
unten beschrieben nutzt. Ändere den Inhalt des Skills nicht stillschweigend; Abweichungen begründen.

## Wozu der Skill da ist

Die lokale AI hat Lean-Beweise geliefert, die die Kernprüfung bestanden (KernelAccepted, Axiomenaudit bestanden),
aber nichts oder weniger zeigten als behauptet:
- Sätze mit Schluss `True`;
- Ergebnisse, die in einer eigens eingeführten Definition steckten;
- Hypothesen, die mit `have _ := h` nur zum Schein benutzt wurden;
- „Gegenbeispiele“, die nur Zahlen ausrechnen;
- Aussagezeilen, die mehr behaupten als bewiesen;
- verlangte Sätze, die still durch triviale ersetzt wurden.

Der Kernel prüft nur, ob der Beweis zur geschriebenen Aussage passt, nicht ob die Aussage das Behauptete
ausdrückt. Der Skill schließt diese Lücke auf drei Wegen: eine Arbeitsweise (Aussage zuerst, Signatur einfrieren,
Namen prüfen, schrittweise beweisen), eine statische Prüfung auf verbotene Muster und Gegenproben, die
absichtlich falsche Varianten eines Satzes prüfen.

## Wie er geladen werden soll

1. **`SKILL.md` immer**, sobald ein Lauf das Lean-Prüfwerkzeug anbietet (`math.formalProof`), unabhängig vom
   Modus, als eigene Systemnachricht, einmal je Unterhaltung (Marker mit Versionsnummer gegen doppeltes Laden).
   Den YAML-Kopf (`---` … `---`) vor dem Einfügen abschneiden.
2. **`referenzen/*.md` bei Bedarf**: Die AI soll sie gezielt lesen können, wenn `SKILL.md` darauf verweist (etwa
   über ein Lesewerkzeug für Skill-Dateien). Nicht bei jedem Lauf voll einfügen; der Kontext lokaler Modelle ist knapp.
3. **`scripts/`** soll die AI ausführen können, oder Missum ruft sie selbst auf:
   - `lean_ehrlichkeit.py` (statisch, ohne Lean, Sekundenbruchteile je Datei) bei jedem Schreiben einer Lean-Datei.
     FEHLER gehen wie Compilerfehler an die AI zurück und verhindern den Abschluss der Etappe; WARNUNG verlangt
     eine Gegenprobe; HINWEIS wird nur angezeigt. Bei Arbeiten an einer Publikation zusätzlich
     `--publikation Publikation.md --wurzel work` (Abgleich der im Text genannten Satznamen, Regel P1).
   - `lean_gegenprobe.py` für jeden Hauptsatz: entweder mit einem Lean-Befehl in der Missum-Lean-Umgebung
     (`--pruefbefehl`, Warnungen als Fehler) oder mit `--nur-erzeugen`, dann prüft die AI jede Variante selbst als
     Entwurf. Erwartet: ORIGINAL besteht, alle anderen Varianten scheitern. Eine überlebende Variante ist ein
     Befund, den die AI beheben oder ausdrücklich melden muss.

## Was Missum dafür erlauben oder anpassen muss

- **Entwürfe über `source`:** Namensproben (`theorem namensprobe : True := by have _h := @Name; trivial`), Suchen
  mit `exact?`/`apply?` und Gegenproben laufen als Entwurf über `math.formalProof` mit `source`. Sie dürfen nie als
  Beleg zählen. Der Satz im Science-Skill „prüfe sie über path, nie über math.formalProof mit source“ muss
  entsprechend lauten: endgültige Sätze nur über `path`, Entwürfe, Proben und Gegenproben über `source`.
- **Ausgabe zurückgeben:** Bei Entwürfen muss die Compilerausgabe auch bei Erfolg an die AI gehen, damit sie
  `Try this: …` von `exact?` sieht. Bei Fehlern braucht sie die Meldungen mit Zeilennummer und Zielzustand.
- **Unverändert lassen:** Warnungen als Fehler, die Wortverbote (`#`, `sorry`, `axiom`, `Lean`, `System`, `IO` …),
  nur `import Mathlib`, Axiomenaudit mit `propext`, `Classical.choice`, `Quot.sound`, Kopfblock
  `Beweis`/`Kapitel`/`Baut auf`/`Aussage`. Der Skill ist darauf abgestimmt; er empfiehlt kein `sorry` und kein `#check`.

## Woran man erkennt, dass es funktioniert

- `python scripts/selbsttest.py` meldet „Selbsttest bestanden.“
- `python scripts/lean_ehrlichkeit.py beispiele` findet in `F1_F2_F5_inhaltsleer.lean` die Regeln T1, T2, T5, T7
  und in `F4_ergebnis_in_definition.lean` T3 und T6; `OK_berichtigt_GowdyBianchiBilanz.lean` bleibt ohne Befund.
- `lean_gegenprobe.py beispiele/F4_ergebnis_in_definition.lean --satz tor_ist_theta_bilanz` mit Lean: Die Variante
  B:hB überlebt (Befund). Für `beispiele/OK_berichtigt_GowdyBianchiBilanz.lean` scheitern alle sechs Varianten.
- Im Lauf: Die AI nennt bei jedem Hauptsatz die Gegenproben und ihr Ergebnis, nennt nur existierende Satznamen und
  bezeichnet nicht gelungene Beweise als „unbewiesen“.

## Nicht Teil des Skills

- Er macht aus einer falschen Herleitung keinen richtigen Satz (Fehlerkatalog F8): Ob eine Formel stimmt,
  entscheidet die Herleitung oder eine unabhängige Rechnung.
- Er ändert keine Sätze automatisch. Befunde gehen an die AI zurück, die Entscheidung bleibt beim Autor.
