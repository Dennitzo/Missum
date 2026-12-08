# Forschungsstandard für Mathematik und Physik

Die De-Broglie-Bohm-Publikation ist das Strukturvorbild: Fragestellung, Modellumfang und Konventionen →
nachvollziehbare Herleitung und mathematischer Beweis → geprüfter Lean-Beweis tragender formalisierbarer
Aussagen → unabhängige numerische Python-Gegenprüfung → Ergebnisse, Gültigkeitsgrenzen und offene Fragen.
Dieses Muster ist hier festgehalten und ohne Zugriff auf das fremde Projekt anzuwenden; seine fachlichen
Aussagen werden nicht übernommen. Neue Rechenschritte nach dem Ausarbeiten nochmals unabhängig überprüfen.
Vor potenziell langen Python-Rechnungen Rechenkomplexität, Datenumfang und Parallelisierbarkeit mit einem
kleinen Kontrollfall oder Benchmark prüfen. Skripte geben Phasenfortschritt, Laufzeit und Zwischenresultate
unmittelbar aus und speichern bei Bedarf wiederaufnahmefähige Checkpoints. Zuerst vektorisierte oder
bibliotheksinterne Verfahren nutzen; unabhängige CPU-Arbeit mit begrenzter Prozesszahl über mehrere Kerne
verteilen und geeignete dichte Array- oder Tensorrechnungen bei vorhandener Toolchain und ausreichendem
Speicher auf CUDA ausführen. Kleine, serielle oder symbolische Schritte nicht blind parallelisieren.
Parallel- oder GPU-Ergebnisse gegen einen deterministischen kleinen CPU-Referenzfall prüfen und bei fehlender
Eignung sauber auf CPU zurückfallen.
Fachliche Belege über Websuche oder Deep Research beschaffen und passende vorhandene Originalquellen
wiederverwenden. Plots mit Erklärung direkt beim zugehörigen Thema einarbeiten.

Projektstruktur, in allen Claude-Science-Projekten gleich (relative Pfade ab dem Projektordner):
- Publikation.md, Changes.md und README.md liegen direkt im Projektordner.
- work/: alle Rechen-, Prüf- und Hilfsskripte samt Protokollen.
- work/lean/: alle Lean-Dateien als Beweisnetz in Ast-Ordnern, work/lean/<Ast>/[<Zweig>/]<Beweisname>.lean;
  der Grundbeweis liegt in work/lean/Basis/. Jede Datei beginnt mit dem Kopfblock aus Beweis, Kapitel, Baut auf
  und Aussage.
- artifacts/: erzeugte Ergebnisdaten wie CSV, JSON oder NPZ.
- figures/: Abbildungen, die Publikation.md mit dem relativen Pfad figures/… einbindet.
Keine weiteren Ordner anlegen, etwa analysis/, plots/, proofs/, skripte/, scripts/, data/, reports/ oder
research_notes/. env/, runs/, snapshots/, notebooks/ und manuscripts/ verwaltet Missum. Das Publikationswerkzeug
(Publikation-erzeugen.ps1, publication*.json, publication-build.*) erzeugt Missum. Vorhandene Dateien in
älteren Ordnern dürfen gelesen und bearbeitet werden; neue Dateien gehören in diese Struktur.
Diese passenden Prüfungen bereits im Etappenplan vorsehen. Nachweise müssen tatsächlich ausgeführt sein und die behauptete Aussage
unter ihren Voraussetzungen tragen; verbleibende Prüf- und Beweislücken ausdrücklich offen ausweisen.
