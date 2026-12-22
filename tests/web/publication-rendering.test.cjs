const assert = require("node:assert/strict");
const path = require("node:path");
const test = require("node:test");
require(path.resolve(__dirname, "../../src/Missum.App/Assets/DocumentRendering/publication.js"));
const { referenceEdits, residues } = globalThis.missumPublication;

const numbers = { "1.1": "1.1", "2": "3", "2.1": "3.1", "3": "4", "2a.1": "3.2" };
const renumber = text => referenceEdits(text, number => numbers[number] ?? null)
  .reduceRight((result, edit) => result.slice(0, edit.start) + edit.value + result.slice(edit.end), text);
const kinds = text => residues(text).map(item => `${item.kind} ${text.slice(item.start, item.end)}`);

test("section signs, ranges and lists follow the new numbers like written section names", () => {
  assert.equal(renumber("Kapitel 2, Abschnitt 2.1, §2.1, §§1.1–2.1."), "Kapitel 3, Abschnitt 3.1, §3.1, §§1.1–3.1.");
  assert.equal(renumber("§§ 2.1, 2 und 3; Kap. 2a.1"), "§§ 3.1, 3 und 4; Kap. 3.2");
  assert.equal(renumber("Abschnitte 2.1 bis 3 (Abschn. 2.1)"), "Abschnitte 3.1 bis 4 (Abschn. 3.1)");
});

test("citations, laws, quantities and unknown numbers stay unchanged", () => {
  for (const text of ["[Autor2001, Abschn. 2.1]", "[vgl. Bell 1964, §2]", "[12, Kap. 2]", "[Bell, Kap. 2]", "§ 2 Abs. 1 und § 2 BGB",
    "Kapitel 20, Abschnitt 2.1.7", "Unterkapitel 2"]) assert.equal(renumber(text), text);
  assert.equal(renumber("[siehe Abschnitt 2.1]"), "[siehe Abschnitt 3.1]");
  assert.equal(renumber("Abschnitt 2.1 und 3 Beispiele"), "Abschnitt 3.1 und 3 Beispiele");
  assert.equal(renumber("Kapitel 2, 2.1 eV"), "Kapitel 3, 2.1 eV");
});

test("every kind of leftover markup is found", () => {
  assert.deepEqual(kinds("Rest * bleibt"), ["emphasis *"]);
  assert.deepEqual(kinds("offen $x = 1"), ["math $"]);
  assert.deepEqual(kinds("ein `Rest"), ["code `"]);
  assert.deepEqual(kinds(String.raw`x\cdot y und n\_W`), [String.raw`latex \cdot`, String.raw`latex \_`]);
  assert.deepEqual(kinds("![Bild [a](work/a.png)"), ["image ![Bild [a](work/a.png)"]);
  assert.deepEqual(kinds("_kursiv_ und __fett__"), ["emphasis _kursiv_", "emphasis __fett__"]);
});

test("ordinary text, prices, identifiers and Windows paths are no leftovers", () => {
  for (const text of ["Ein Satz [1] mit (Klammern).", "Index b_* bleibt", "Es kostet 100 $ oder $5.", "foo_bar_baz", String.raw`C:\Users\tmp\_x`])
    assert.deepEqual(kinds(text), [], text);
});
