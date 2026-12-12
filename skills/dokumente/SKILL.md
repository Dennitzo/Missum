---
name: dokumente
description: Word, PDF, Tabellen und Präsentationen mit document.create abschnittsweise erstellen und bearbeiten und vorhandene Dokumente mit document.read gezielt lesen. Verwenden, sobald das Werkzeug document.create angeboten wird (Werkzeug „Dokumente erstellen“).
---
# Dokumente (Werkzeug „Dokumente erstellen“)

Lies, bearbeite oder erstelle die angeforderten Dokumente direkt mit document.read und document.create, ergänzt um
die Werkzeuge des Projekts. Prüfe das Ergebnis, bevor du es meldest.

Lesen:
- document.read zuerst mit mode=list oder outline, danach nur die benötigten Abschnitte (read), Fortsetzungen
  (startUnit, characterOffset) oder Suchtreffer (search). Nicht das ganze Dokument auf einmal laden.
- Angehängte Dokumente der Sitzung findest du mit documents.list, documents.search und documents.readPages.
  Dateinamen allein belegen keine Inhalte.

Erstellen und bearbeiten:
- Neues Dokument: operation=create mit Dateiname in reference, format (markdown, text, docx, pdf, xlsx, pptx), einer
  stabilen sectionId, heading und content als Markdown.
- Weitere Abschnitte mit appendSection, Änderungen mit replaceSection und der documentId aus dem Ergebnis. Schreibe
  immer nur den neuen oder geänderten Abschnitt, nie das ganze Dokument erneut.
- XLSX: ein Arbeitsblatt je Abschnitt; Zahlen im invarianten Format; =Formeln bleiben erhalten, externe
  Datenformeln sind nicht erlaubt.
- PPTX: eine Folie je Abschnitt mit kurzen Absätzen, Listen oder einer Tabelle; große Inhalte auf mehrere Folien.
- PDF rendert Missum deterministisch mit KaTeX; Formeln als LaTeX schreiben. Importierte Binärdateien sind nur lesbar.

Prüfen: Lies das erzeugte Dokument mit document.read (outline, dann die geänderten Abschnitte) und gleiche es mit dem
Auftrag ab. Melde Dateiname und Inhalt in eigenen Worten; nenne offen, was fehlt.
