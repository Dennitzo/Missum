(function () {
  "use strict";

  // Scientific publications (export-document.ps1): section references after renumbering and the search for markup
  // that reached the typeset text. The functions on plain strings know nothing about the DOM.

  const opaque = "\uFFFC"; // stands for a formula or code
  const number = String.raw`\d+[a-z]?(?:\.\d+[a-z]?)*`;
  const numberEnd = String.raw`(?![\p{L}\p{N}_]|\.\d)`;
  const label = String.raw`(?<![\p{L}\p{N}_])(?:(?:Unterabschnitt|Abschnitt)(?:e[ns]?|s)?|Kapiteln?|Kapitels|Kap\.|Abschn\.)\s+|§§?\s*`;
  const separator = String.raw`\s*(?:[-\u2010-\u2015,;/&]|(?<![\p{L}\p{N}])(?:bis|und|oder|sowie)(?![\p{L}\p{N}]))\s*(?:(?:und|oder|sowie|bis)\s+)?(?:§§?\s*)?`;
  const referencePattern = new RegExp(`(?:${label})(${number})${numberEnd}(?:${separator}${number}${numberEnd})*`, "gu");
  const unit = String.raw`(?:(?:[kMGTmunpμµ]?(?:eV|Hz|W|V|A|J|s|m)|K|Pa|kg|cm|mm|km)(?![\p{L}\p{N}])|[%°])`;
  const quantityFollows = new RegExp(String.raw`^\s*${unit}`, "u");
  const nounFollows = /^\s+\p{Lu}/u;
  // "§ 5 Abs. 2" and "§ 433 BGB" cite a law.
  const lawFollows = /^\s*(?:Abs(?:\.|atz)|Satz|Nr\.|Ziff\.|[A-ZÄÖÜ][\p{L}]*[A-ZÄÖÜ](?![\p{L}]))/u;

  function enclosingBracket(text, index) {
    let depth = 0;
    for (let cursor = index - 1; cursor >= 0; cursor -= 1) {
      if (text[cursor] === "]") depth += 1;
      else if (text[cursor] === "[" && depth-- === 0) {
        depth = 0;
        for (let end = index; end < text.length; end += 1) {
          if (text[end] === "[") depth += 1;
          else if (text[end] === "]" && depth-- === 0) return { start: cursor, end };
        }
        return null;
      }
    }
    return null;
  }

  // [Autor2001, Abschn. 2.1] or [12, Kap. 3] names a place in another work; [siehe Abschnitt 2.1] does not.
  function isCitation(text, index) {
    const bracket = enclosingBracket(text, index);
    if (!bracket) return false;
    const content = text.slice(bracket.start + 1, bracket.end);
    const before = text.slice(bracket.start + 1, index);
    return /\p{L}[\p{L}'’.&+:-]*[\s_:-]*\d{4}[a-z]?(?![\p{L}\p{N}])/u.test(content)
      || /^\s*(?:(?:vgl\.|siehe|s\.)\s*)?(?:\d+|\p{Lu}[^,;]*)[,;:]/u.test(before);
  }

  /** The numbers to replace, in text order: [{ start, end, value }]. "renumbered" returns the new number or null. */
  function referenceEdits(text, renumbered) {
    const edits = [];
    for (const match of text.matchAll(referencePattern)) {
      if (isCitation(text, match.index)) continue;
      if (match[0].startsWith("§") && lawFollows.test(text.slice(match.index + match[0].length))) continue;
      const numbers = new RegExp(`(?<![\\p{L}\\p{N}.])${number}`, "gu");
      let first = true;
      for (const item of match[0].matchAll(numbers)) {
        const start = match.index + item.index, end = start + item[0].length;
        const rest = text.slice(end);
        // "Abschnitt 2.1 und 3 Beispiele", "Kapitel 2, 1.5 eV": this number belongs to the following word.
        if (!first && (quantityFollows.test(rest) || !item[0].includes(".") && nounFollows.test(rest))) break;
        first = false;
        const value = renumbered(item[0]);
        if (value && value !== item[0]) edits.push({ start, end, value });
      }
    }
    return edits;
  }

  const residuePatterns = [
    { kind: "image", pattern: /!\[[^\r\n]*?\]\([^\r\n]*?\)|!\[/g, reason: "Eine Abbildung wurde nicht als Bild erkannt." },
    { kind: "link", pattern: /\]\([^()\s][^()\r\n]*\)/g, reason: "Ein Verweis steht als Markdown-Code im Text." },
    { kind: "code", pattern: /`+/g, reason: "Ein Backtick steht im Text; der Code wurde nicht erkannt oder ein schließendes Zeichen fehlt." },
    { kind: "math", pattern: /\$+/g, reason: "Ein Dollarzeichen steht im Text; die Formel wurde nicht erkannt." },
    { kind: "latex", pattern: /\\(?:[A-Za-z]+|[()[\]{},;:!_*$%&#^~|`<>.+-]|\\)/g, reason: "Ein LaTeX-Befehl oder eine Maskierung mit Backslash steht im Text." },
    // The star of an index ("b_*") is no emphasis.
    { kind: "emphasis", pattern: /(?<![\p{L}\p{N}]_)\*+|\*{2,}|(?<![\p{L}\p{N}_])__?(?=[^\s_])[^_\r\n]*[^\s_]__?(?![\p{L}\p{N}_])/gu, reason: "Ein Auszeichnungszeichen (* oder _) steht im Text statt Kursiv- oder Fettschrift." }
  ];

  function isPrice(text, index) {
    return /\d\s?$/.test(text.slice(0, index)) && !/^\$+[^\s.,;:)]/.test(text.slice(index))
      || /^\$\d[\d.,]*(?![^\s.,;:)\u2013-])/.test(text.slice(index)) && !text.slice(index + 1).includes("$");
  }

  function isPath(text, index) {
    const start = text.slice(0, index).search(/\S+$/);
    return /^["'(„»]*(?:[A-Za-z]:\\|\\\\[\p{L}\p{N}]|\.\.?\\)/u.test(text.slice(start < 0 ? index : start));
  }

  /** Markup left in typeset text: [{ kind, start, end, reason }], in text order without overlaps. */
  function residues(text) {
    const found = [];
    for (const { kind, pattern, reason } of residuePatterns) {
      for (const match of text.matchAll(pattern)) {
        const start = match.index, end = start + match[0].length;
        if (kind === "math" && isPrice(text, start) || kind === "latex" && isPath(text, start)) continue;
        if (found.some(item => start < item.end && end > item.start)) continue;
        found.push({ kind, start, end, reason });
      }
    }
    return found.sort((left, right) => left.start - right.start);
  }

  const blockSelector = "h1,h2,h3,h4,h5,h6,p,li,th,td,blockquote,figcaption";
  // An escaped character ("\\*") is intended and never leftover markup.
  const opaqueSelector = ".markdown-escape,code,pre,.math-selectable,.katex,script,style";

  // The text of a block with the text node of every part; formulas and code count as one character.
  function flatten(block) {
    const parts = [];
    let text = "";
    const visit = node => {
      for (const child of node.childNodes) {
        if (child.nodeType === 3) {
          parts.push({ node: child, start: text.length });
          text += child.data;
        } else if (child.nodeType === 1) {
          if (child.matches(opaqueSelector)) {
            const math = child.matches(".math-selectable") ? child.dataset.mathSource : null;
            const source = math ?? (child.matches(".markdown-escape") ? "\\" + child.textContent : "`" + child.textContent + "`");
            parts.push({ source, start: text.length });
            text += opaque;
          } else if (!child.matches(blockSelector)) visit(child);
        }
      }
    };
    visit(block);
    return { text, parts };
  }

  const partAt = (parts, index) => parts.findLast(part => part.start <= index);

  /** Changes section references in the text to the numbers of the typeset headings. */
  function updateReferences(root, renumbered) {
    for (const block of root.querySelectorAll("p,li,th,td,blockquote,figcaption")) {
      const { text, parts } = flatten(block);
      // A bibliography entry (list item or "[1] …") names sections of the cited work.
      if (block.closest(".publication-reference-entry")
        || block.closest("[data-missum-bibliography]") && /^\s*\[[^\]]+\]/.test(text)) continue;
      for (const edit of referenceEdits(text, renumbered).reverse()) {
        const part = partAt(parts, edit.start);
        if (!part.node || part.node.parentElement.closest("a") || edit.end > part.start + part.node.data.length) continue;
        part.node.replaceData(edit.start - part.start, edit.end - edit.start, edit.value);
      }
    }
  }

  // Formulas and code as they were written, so the author recognises the place.
  function originalText(text, parts, start, end) {
    let result = "";
    for (let index = start; index < end; index += 1) {
      const part = text[index] === opaque ? partAt(parts, index) : null;
      result += part && !part.node ? part.source : text[index];
    }
    return result;
  }

  /**
   * All leftover markup in document order. "needle" is text that stands unchanged in the manuscript around the finding,
   * "heading" the index of the heading above it; from both the source line follows.
   */
  function findResidues(root) {
    const result = [];
    let heading = null;
    for (const block of root.querySelectorAll(blockSelector)) {
      if (block.closest(".publication-toc,pre,.math-selectable")) continue;
      if (/^H[1-6]$/.test(block.tagName)) heading = block;
      const { text, parts } = flatten(block);
      let previous = null;
      for (const item of residues(text)) {
        const part = partAt(parts, item.start);
        if (!part?.node) continue;
        const data = part.node.data, offset = item.start - part.start;
        const lineStart = Math.max(data.lastIndexOf("\n", offset - 1) + 1, offset - 60);
        const newline = data.indexOf("\n", offset);
        const lineEnd = Math.min(newline < 0 ? data.length : newline, offset + 60);
        // One warning for "**" … "**" or several commands in the same place.
        if (previous && previous.kind === item.kind && previous.block === block && item.start - previous.end < 40 && item.kind !== "image") {
          previous.end = item.end;
          continue;
        }
        const image = item.kind === "image";
        const target = image ? /\]\(\s*<?([^\r\n]*?)>?\s*\)$/.exec(text.slice(item.start, item.end))?.[1] : null;
        previous = {
          kind: item.kind, block, end: item.end,
          local: Boolean(target) && !/^https?:/i.test(target),
          heading: heading?.dataset.missumHeadingIndex ? Number(heading.dataset.missumHeadingIndex) : -1,
          section: heading ? heading.dataset.missumOriginalHeading || heading.textContent.trim() : "",
          source: image ? originalText(text, parts, item.start, item.end)
            : originalText(text, parts, Math.max(0, item.start - 40), Math.min(text.length, item.end + 40)).replace(/\s+/g, " ").trim(),
          needle: data.slice(lineStart, lineEnd), needleOffset: offset - lineStart, reason: item.reason
        };
        result.push(previous);
      }
    }
    return result.map(({ block, end, ...item }) => item);
  }

  const closingPunctuation = /^[.,;:!?…%)\]}»“”"’']+/, openingPunctuation = /[([{„«»“"‚‘']+$/;

  /**
   * Keeps punctuation on the line of the formula it touches; otherwise the browser may break between both. A long
   * formula still breaks at its own operators.
   */
  function keepPunctuation(root) {
    for (const math of root.querySelectorAll(".math-selectable:not(.display)")) {
      const before = math.previousSibling, after = math.nextSibling;
      const opening = before?.nodeType === 3 ? openingPunctuation.exec(before.data)?.[0] : null;
      const closing = after?.nodeType === 3 ? closingPunctuation.exec(after.data)?.[0] : null;
      if (!opening && !closing) continue;
      const group = document.createElement("span");
      group.className = "publication-math-group";
      math.before(group);
      if (opening) {
        before.data = before.data.slice(0, -opening.length);
        group.append(opening);
      }
      group.append(math);
      // The group itself does not break (nowrap); these are the breaks a long formula still has.
      for (const base of math.querySelectorAll(".katex-html > .base"))
        if (base.nextElementSibling) base.after(document.createElement("wbr"));
      if (closing) {
        after.data = after.data.slice(closing.length);
        group.append(closing);
      }
    }
  }

  /** Allows line breaks in long paths and identifiers after "/", "\\" and "_", so the line before is not stretched. */
  function breakLongPaths(root) {
    for (const element of root.querySelectorAll("code,a")) {
      if (element.closest("pre")) continue;
      for (const node of Array.from(element.childNodes)) {
        if (node.nodeType !== 3) continue;
        const pieces = node.data.split(/(\s+)/).flatMap(word => word.length < 12 ? [word]
          : word.split(/(?<=[/\\_])(?=[^/\\_])/).flatMap((piece, index) => index ? [document.createElement("wbr"), piece] : [piece]));
        if (pieces.length > 1) node.replaceWith(...pieces);
      }
    }
  }

  globalThis.missumPublication = Object.freeze({ referenceEdits, residues, updateReferences, findResidues, keepPunctuation, breakLongPaths });
})();
