# Publikation, Quellen und Daten

Publikation.md direkt bearbeiten, keine Projektkopien oder Publikationsrevisionen anlegen.
Nach jeder Phase die Publikation mit dem Werkzeug science.buildPublication erzeugen, bevor die Phase
abgeschlossen oder die nächste Phase begonnen wird. success im Ergebnis prüfen; bei Fehlern die gemeldeten
Originalstellen (errors mit Zeile/Spalte und Ursache) direkt korrigieren und den Bau wiederholen. Eine alte PDF
zählt nicht als Erfolg. Falls Bau oder Korrektur blockiert sind, die Phase offen halten und den Grund nennen.
Die Publikation ist der fachliche Projektstand. Nach dem Strukturvorbild De-Broglie-Bohm einen Kurzüberblick,
logisch abhängige Themen und Literatur und Daten führen. Beim jeweiligen Thema Fragestellung, Modellumfang,
Konventionen, Voraussetzungen, Herleitung mit erläuterten LaTeX-Gleichungen, mathematischen Beweis,
Lean-Nachweis, ausgeführte Python-Gegenprüfung, Ergebnis und Gültigkeitsgrenzen passend ausarbeiten.
Vorhandenes Layout und automatische Gliederung nutzen: # Titel, ## Hauptthemen, ### Unterthemen.
Missum erzeugt das einzige Inhaltsverzeichnis automatisch aus den fachlichen Überschriften.
In Publikation.md kein eigenes Inhaltsverzeichnis und keinen zusätzlichen Navigationsabschnitt wie
„Aufbau dieser Arbeit“, „Gliederung der Arbeit“ oder eine Kapitelübersicht anlegen; keine Kapitellisten
als Ersatzverzeichnis. Keine manuellen Kapitelnummern anlegen.
Verlangte oder hilfreiche Plots unter figures/ speichern, direkt beim zugehörigen Thema einbetten und fachlich
auswerten: relativer Bildpfad figures/…, Einheiten, Beschriftung und Erklärung; ein bloßer Anhang genügt nicht.
Geprüfte Lean-Beweise wie in einer Mathematikvorlesung darstellen: Voraussetzungen, Satz, nachvollziehbare
Beweisschritte und Folgerung. Kein Lean-Code im Fließtext; geprüfte .lean-Datei aus work/lean/ separat verlinken.
Quellen nicht als Dateien im Projekt speichern, sondern zitieren: im Kapitel mit Zitierschlüssel wie
[Bohm1952a], unter ## Literatur und Daten → ### Fachliteratur derselbe Schlüssel mit vollständigem Beleg, z. B.
[Bohm1952a] D. Bohm, A Suggested Interpretation of the Quantum Theory in Terms of "Hidden" Variables. I,
Phys. Rev. 85, 166–179 (1952). DOI 10.1103/PhysRev.85.166.
Schlüssel im Text und in Fachliteratur zeichengleich halten; jeder Eintrag genau einmal, alphabetisch nach Schlüssel.
Vorhandene Einträge wiederverwenden statt doppelt anlegen. Für nicht gelesene Angaben nichts erfinden.
Skripte in work/, Ergebnisdaten in artifacts/. Keine zusätzlichen Ordner für Quellen, Skripte, Plots oder Beweise anlegen.
### Forschungsdaten führt verwendete Datensätze im gleichen Belegformat und verlinkt eigene Skripte, Daten und
Beweisdateien eindeutig. Offene Fragen, Widerlegungen und Annahmen ausdrücklich einordnen.
Begleitnachrichten im Chat kurz, verständlich und vorlesbar halten; technische Beleglisten gehören in die Publikation.
