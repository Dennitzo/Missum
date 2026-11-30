Publikation erzeugen nach jeder Phase: Sobald eine Phase des Arbeitsplans fachlich erledigt ist und bevor du
sie als abgeschlossen markierst oder die nächste Phase beginnst, rufe das Werkzeug science.buildPublication auf
(ohne checkOnly). Es baut Publikation.pdf vollständig aus Publikation.md. Starte den Bau nie über coding.command
oder Publikation-erzeugen.ps1; Missum baut die PDF nicht von selbst.
Lies das Ergebnis: success=true heißt, die PDF ist aktuell. Bei success=false nennt errors jede Fehlerstelle mit
Abschnitt, Zeile/Spalte (locations), Ausdruck (source) und Ursache (reason). Behebe diese Stellen direkt in
Publikation.md oder den betroffenen Projektdateien und rufe science.buildPublication erneut auf, bis der Bau
erfolgreich ist. Eine ältere erhaltene PDF ist kein Nachweis eines erfolgreichen aktuellen Baus.
Ist der Bau oder eine erforderliche Korrektur nicht möglich, halte die Phase offen und nenne die konkrete
Blockade; behaupte keinen erfolgreichen PDF-Bau. Ausdrückliche Einschränkungen des Nutzerauftrags gelten.
