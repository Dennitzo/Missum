namespace Missum.App.Services;

/// <summary>
/// Scripts the Missum browser runs in a web page. <see cref="Library"/> installs the shared helpers once per document
/// (stable element numbers, search, scrolling through lazily loaded content); every script that needs them starts
/// with it, so it works on any page and after any navigation.
/// </summary>
internal static class ComputerPageScripts
{
    /// <summary>
    /// window.__missumLib: element numbers that stay with their element (data-missum-id, also for pages that draw
    /// their elements anew), the search over the page with its shadow roots and same-origin frames, and the pass that
    /// scrolls through a page so that content it loads on scrolling appears.
    /// </summary>
    internal const string Library = """
        if (!window.__missumLib || window.__missumLib.v !== 2) window.__missumLib = (() => {
          const lib = { v: 2 };
          const clean = s => (s || '').replace(/\s+/g, ' ').trim();
          // Text to compare: one Unicode form, no soft hyphens or zero-width characters, single spaces, lower case.
          const norm = s => (s || '').normalize('NFKC').replace(/[\u00AD\u200B-\u200D\u2060\uFEFF]/g, '').replace(/\s+/g, ' ').trim().toLowerCase();
          const sleep = ms => new Promise(done => setTimeout(done, ms));
          const selector = 'a[href],button,input:not([type=hidden]),textarea,select,summary,[role=button],[role=link],[role=checkbox],'
            + '[role=radio],[role=tab],[role=menuitem],[role=option],[role=combobox],[role=textbox],[role=searchbox],[role=switch],'
            + '[contenteditable=""],[contenteditable=true],[onclick]';
          if (!window.__missumDoc) window.__missumDoc = Math.random().toString(36).slice(2);
          if (!window.__missumNext) window.__missumNext = 1;
          lib.base = n => { if (n && window.__missumNext < n) window.__missumNext = n; };

          // The document, its open shadow roots and the documents of same-origin frames; frames of other sites are counted.
          const roots = () => {
            const list = [document];
            let foreign = 0, seen = 0;
            for (let k = 0; k < list.length && k < 300 && seen < 80000; k++) {
              const all = list[k].querySelectorAll('*');
              for (let j = 0; j < all.length && seen < 80000; j++, seen++) {
                const e = all[j];
                if (e.shadowRoot) list.push(e.shadowRoot);
                if (e.tagName === 'IFRAME' || e.tagName === 'FRAME') {
                  let inner = null;
                  try { inner = e.contentDocument; } catch (error) { inner = null; }
                  if (inner && inner.documentElement) list.push(inner); else foreign++;
                }
              }
            }
            list.foreign = foreign;
            return list;
          };
          // The parent across shadow roots and frames.
          const up = n => {
            const p = n.parentNode;
            if (!p) return null;
            if (p.nodeType === 11) return p.host || null;
            if (p.nodeType === 9) { try { return p.defaultView ? p.defaultView.frameElement : null; } catch (error) { return null; } }
            return p;
          };
          const within = (outer, inner) => { for (let n = inner; n; n = up(n)) if (n === outer) return true; return false; };
          // Rectangles in the viewport of the top page (elements of frames are moved by their frames).
          const rectOf = e => {
            const r = e.getBoundingClientRect();
            let x = 0, y = 0, w = e.ownerDocument && e.ownerDocument.defaultView;
            try {
              while (w && w !== window && w.frameElement) {
                const f = w.frameElement, b = f.getBoundingClientRect();
                x += b.left + f.clientLeft; y += b.top + f.clientTop; w = f.ownerDocument.defaultView;
              }
            } catch (error) { }
            return { left: r.left + x, top: r.top + y, right: r.right + x, bottom: r.bottom + y, width: r.width, height: r.height };
          };
          const shown = e => e.checkVisibility ? e.checkVisibility({ visibilityProperty: true }) : e.getClientRects().length > 0;

          // Whether a person sees text of this element: not transparent, not cut away by a closed menu or by the 1-pixel box
          // of a text for screen readers. Scroll areas do not count as cutting: their text is reached by scrolling.
          const clips = new Map();
          const cut = (a, b) => a && b ? { left: Math.max(a.left, b.left), top: Math.max(a.top, b.top), right: Math.min(a.right, b.right), bottom: Math.min(a.bottom, b.bottom) } : a || b;
          const clipOf = e => {
            if (!e || e.nodeType !== 1 || e.tagName === 'BODY' || e.tagName === 'HTML') return null;
            if (clips.has(e)) return clips.get(e);
            clips.set(e, null);
            const s = getComputedStyle(e);
            let box = clipOf(s.position === 'fixed' ? null : s.position === 'absolute' ? e.offsetParent : e.parentElement);
            const own = e.getBoundingClientRect(), scrolls = /auto|scroll/.test(s.overflowX + s.overflowY);
            // A scroll area pushed out of the window (a closed menu) shows nothing, although its overflow reaches into the view.
            const away = scrolls && (Math.min(own.bottom, innerHeight) - Math.max(own.top, 0) < 40 || Math.min(own.right, innerWidth) - Math.max(own.left, 0) < 40);
            if (s.position === 'fixed' && (away || e.getAttribute('aria-hidden') === 'true')) box = { left: 0, top: 0, right: 0, bottom: 0 };
            const hides = v => v === 'hidden' || v === 'clip' || away && v !== 'visible';
            if ((hides(s.overflowX) || hides(s.overflowY)) && s.display !== 'inline' && s.display !== 'contents') {
              const r = own, far = 1e7;
              box = cut(box, { left: hides(s.overflowX) ? r.left : -far, right: hides(s.overflowX) ? r.right : far,
                top: hides(s.overflowY) ? r.top : -far, bottom: hides(s.overflowY) ? r.bottom : far });
            }
            clips.set(e, box);
            return box;
          };
          const seen = (e, r) => {
            if (e.checkVisibility && !e.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true, opacityProperty: true, visibilityProperty: true })) return false;
            const box = cut({ left: r.left, top: r.top, right: r.right, bottom: r.bottom }, clipOf(e));
            return box.right - box.left > 1 && box.bottom - box.top > 1;
          };
          lib.seen = seen;
          lib.freshClips = () => clips.clear();
          // The source of a formula (TeX, MathML for screen readers) is no text of the page: the drawn formula it belongs to.
          const formulaOf = e => {
            const source = e.closest && e.closest('.katex-mathml,mjx-assistive-mml,annotation,annotation-xml');
            return source ? source.closest('.katex,mjx-container') || source.closest('math') : null;
          };

          // Pages that draw elements anew (React and similar replace the nodes on every change) would lose the numbers:
          // an element keeps its number by identity (tag, label and place on the page; tag and label when it moved).
          const labelOf = e => {
            const tag = e.tagName.toLowerCase(), type = (e.getAttribute('type') || '').toLowerCase();
            let label = clean(e.getAttribute('aria-label') || (tag === 'select' ? '' : e.innerText) || e.getAttribute('title') || e.getAttribute('alt')
              || ((tag === 'input' && (type === 'submit' || type === 'button')) ? e.value : ''));
            if (!label) { const img = e.querySelector && e.querySelector('img[alt]'); if (img) label = clean(img.alt); }
            if (!label) { const data = [...e.attributes].find(a => a.name.startsWith('data-') && a.name !== 'data-missum-id' && a.value.length <= 40);
              if (data) label = data.name.slice(5) + '=' + data.value; }
            return label;
          };
          const keysOf = e => {
            const r = rectOf(e), name = e.tagName.toLowerCase() + '|' + labelOf(e).slice(0, 80);
            return [name + '|' + Math.round((r.left + scrollX) / 4) + ',' + Math.round((r.top + scrollY) / 4), name];
          };
          if (!window.__missumKeys) window.__missumKeys = new Map();
          const known = window.__missumKeys;
          const remember = (e, id) => { const [place, name] = keysOf(e); known.set(place, id);
            const ids = known.get('#' + name) || []; if (!ids.includes(id)) known.set('#' + name, [...ids, id].slice(-200)); };
          // The number an element without one gets: the number of the element it replaces, else a new one.
          const identify = (e, live) => {
            const [place, name] = keysOf(e);
            let id = known.get(place);
            if (id === undefined || live.has(id)) { const free = (known.get('#' + name) || []).filter(x => !live.has(x)); id = free.length === 1 ? free[0] : undefined; }
            if (id === undefined) id = String(window.__missumNext++);
            e.setAttribute('data-missum-id', id); live.add(id); remember(e, id);
            return id;
          };
          const number = (e, live) => { let id = e.getAttribute('data-missum-id'); if (id) remember(e, id); else id = identify(e, live); return Number(id); };
          const liveIds = list => {
            const ids = new Set();
            for (const root of list || roots()) for (const x of root.querySelectorAll('[data-missum-id]')) ids.add(x.getAttribute('data-missum-id'));
            return ids;
          };
          // An action names an element by its number; when the page drew it anew since, the node of the same identity
          // gets the number back (only controls the page shows; never a guess between several candidates).
          const find = n => {
            const want = String(n), list = roots();
            for (const root of list) { const found = root.querySelector('[data-missum-id="' + want + '"]'); if (found) return found; }
            const now = liveIds(list), candidates = new Set();
            for (const root of list) for (const e of root.querySelectorAll(selector + ',svg *')) candidates.add(e);
            let seen = 0;
            for (const e of document.body ? document.body.querySelectorAll('*') : []) {
              if (++seen > 8000) break;
              if (!e.hasAttribute('data-missum-id') && !candidates.has(e) && getComputedStyle(e).cursor === 'pointer') candidates.add(e);
            }
            for (const e of candidates) {
              if (e.hasAttribute('data-missum-id')) continue;
              const [place, name] = keysOf(e);
              const free = (known.get('#' + name) || []).filter(x => !now.has(x));
              if (known.get(place) === want || free.length === 1 && free[0] === want) { e.setAttribute('data-missum-id', want); remember(e, want); return e; }
            }
            return null;
          };
          window.__missumFind = find;
          Object.assign(lib, { clean, norm, sleep, selector, roots, up, within, rectOf, shown, labelOf, keysOf, remember, identify, number, liveIds, find });

          // ── Search ──────────────────────────────────────────────────────────────────────────────────────────────
          const SKIP = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'HEAD', 'TITLE']);
          // The text of an element without the code and styles in it (textContent includes the text of scripts).
          const textOf = e => {
            if (!e.querySelector || !e.querySelector('script,style,noscript')) return e.textContent;
            const walker = document.createTreeWalker(e, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT,
              { acceptNode: n => n.nodeType === 1 && SKIP.has(n.tagName) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_ACCEPT });
            let text = '';
            while (walker.nextNode()) if (walker.currentNode.nodeType === 3) text += walker.currentNode.nodeValue;
            return text;
          };
          const LABELS = '[aria-label],[title],[alt],[placeholder],input[type=button],input[type=submit],input[type=reset]';
          const labelText = e => norm([e.getAttribute('aria-label'), e.getAttribute('title'), e.getAttribute('alt'), e.getAttribute('placeholder'),
            /^(button|submit|reset)$/i.test(e.getAttribute('type') || '') ? e.value : ''].filter(Boolean).join(' '));
          // The innermost elements whose text holds the phrase (a phrase spread over inline parts counts for their
          // parent), visible or not, and the elements whose label (aria-label, title, alt, placeholder) holds it.
          // textContent is the quick test on the way down; an element is only taken when its text without scripts holds it.
          const holders = (want, list, limit) => {
            const out = [], seen = new Set();
            const add = e => { if (!seen.has(e)) { seen.add(e); out.push(e); } };
            const walk = node => {
              for (const child of node.children) {
                if (out.length >= limit) return;
                if (SKIP.has(child.tagName) || !norm(child.textContent).includes(want)) continue;
                const before = out.length; walk(child);
                if (out.length === before && norm(textOf(child)).includes(want)) add(child);
              }
            };
            for (const root of list) {
              if (out.length >= limit) break;
              const start = root.nodeType === 9 ? root.body : root;
              if (!start) continue;
              if (norm(start.textContent).includes(want)) {
                const before = out.length; walk(start);
                if (out.length === before && start.nodeType === 1 && norm(textOf(start)).includes(want)) add(start);
              }
              for (const e of root.querySelectorAll(LABELS)) { if (out.length >= limit) break; if (labelText(e).includes(want)) add(e); }
            }
            return out;
          };
          // The control a hit belongs to (the button around its text, the list of an option); not a page-wide wrapper.
          const control = e => {
            for (let n = e; n && n.nodeType === 1; n = n.parentElement) {
              if (!n.matches(selector)) continue;
              const r = rectOf(n);
              return r.width * r.height > innerWidth * innerHeight * 0.5 ? null : n;
            }
            return null;
          };
          const targetOf = e => control(e) || e;
          const CONTAINERS = 'figure,section,article,aside,fieldset,details,dialog,form,[role=region],[role=group],[role=tabpanel],[role=dialog],li,tr';
          // The name of the part of the page a hit is in: its caption, legend or heading, else the heading before it.
          const sectionOf = e => {
            const box = e.closest(CONTAINERS);
            if (box) {
              const own = box.tagName === 'DETAILS' ? box.querySelector(':scope > summary')
                : box.querySelector(':scope > figcaption, :scope > legend, h1, h2, h3, h4, h5, h6, [role=heading]');
              const label = clean(box.getAttribute('aria-label') || (own ? own.textContent : ''));
              if (label) return label.slice(0, 80);
            }
            for (let n = e; n && n.nodeType === 1 && n.tagName !== 'BODY'; n = n.parentElement)
              for (let s = n.previousElementSibling; s; s = s.previousElementSibling) {
                if (/^H[1-6]$/.test(s.tagName)) return clean(s.textContent).slice(0, 80);
                const inner = s.querySelectorAll('h1,h2,h3,h4,h5,h6');
                if (inner.length) return clean(inner[inner.length - 1].textContent).slice(0, 80);
              }
            return '';
          };
          const controlItem = (c, live) => ({ i: number(c, live), text: clean(labelOf(c)).slice(0, 60) });
          // The controls next to a hit: the nearest enclosing part of the page that has some (not a whole navigation).
          const nearOf = (e, live) => {
            for (let n = e.parentElement, depth = 0; n && depth < 6 && n.tagName !== 'BODY'; n = n.parentElement, depth++) {
              const found = [...n.querySelectorAll(selector)].filter(c => c !== e && !c.contains(e) && !e.contains(c) && shown(c));
              if (found.length > 24) return [];
              if (found.length) return found.slice(0, 8).map(c => controlItem(c, live));
            }
            return [];
          };
          // What shows a hidden hit: the summary of a closed details, the tab or button that controls its panel.
          const revealOf = e => {
            for (let n = e; n; n = up(n)) {
              if (n.nodeType !== 1) continue;
              if (n.tagName === 'DETAILS' && !n.open) { const s = n.querySelector(':scope > summary'); if (s) return s; }
              const root = n.getRootNode();
              if (n.id) {
                const c = root.querySelector('[aria-controls~="' + CSS.escape(n.id) + '"]');
                if (c && c !== n && shown(c)) return c;
              }
              const by = n.getAttribute('aria-labelledby');
              if (by && /tabpanel|region/.test(n.getAttribute('role') || '')) {
                const c = (root.getElementById ? root : document).getElementById(by.split(/\s+/)[0]);
                if (c && shown(c)) return c;
              }
              if (n.tagName === 'BODY') break;
            }
            return null;
          };
          const untilFound = e => { for (let n = e; n; n = up(n)) if (n.nodeType === 1 && n.getAttribute('hidden') === 'until-found') return n; return null; };
          const BLOCK = 'p,li,td,th,dd,dt,figcaption,blockquote,pre,h1,h2,h3,h4,h5,h6,label,legend,summary,button,a';
          const lineOf = e => { const b = (e.closest && e.closest(BLOCK)) || e; return clean(b.innerText || b.textContent).slice(0, 300); };
          const describe = (e, live) => {
            const c = control(e), target = c || e, r = rectOf(target);
            const item = { tag: target.tagName.toLowerCase(), text: clean(c ? labelOf(c) : (target.innerText || target.textContent)).slice(0, 120) };
            if (c && shown(c)) item.i = number(c, live);
            const section = sectionOf(target);
            if (section && section.toLowerCase() !== item.text.toLowerCase()) item.section = section;
            item.inView = r.width > 0 && r.bottom > 0 && r.top < innerHeight && r.right > 0 && r.left < innerWidth;
            return item;
          };
          // Several words that are not one phrase: the smallest part of the page that holds them all.
          const wordsBlock = (terms, list) => {
            const per = terms.map(t => holders(t, list, 40)).sort((a, b) => a.length - b.length);
            if (!per[0].length) return null;
            for (const h of per[0])
              for (let n = h, depth = 0; n && n.nodeType === 1 && depth < 10; n = n.parentElement, depth++) {
                const text = norm(textOf(n));
                if (text.length > 6000) break;
                const labels = [...n.querySelectorAll(LABELS)].map(labelText).join(' ') + ' ' + labelText(n);
                if (terms.every(t => text.includes(t) || labels.includes(t))) return n;
              }
            return null;
          };
          const similarLines = (terms, max) => {
            const lines = (document.body ? document.body.innerText : '').split('\n').map(clean).filter(Boolean), scored = [];
            lines.forEach((l, k) => { const low = norm(l), score = terms.filter(t => low.includes(t)).length; if (score) scored.push([score, k, l]); });
            scored.sort((a, b) => b[0] - a[0] || a[1] - b[1]);
            let text = '';
            for (const [, , l] of scored.slice(0, 12)) { if (text.length + l.length > max) break; text += (text ? '\n' : '') + l.slice(0, 200); }
            return text;
          };
          // Buttons that load more on a click (never pressed by the search itself).
          const MORE = /^(mehr|weitere|alle)\s+(laden|anzeigen|zeigen|ergebnisse|einträge|beiträge|artikel|kommentare|produkte)\b|^(load|show|see|view)\s+(more|all)\b|^(mehr|more|weiter|next|nächste|nächste seite|next page)$/i;
          const moreButtons = live => {
            const out = [];
            for (const c of document.querySelectorAll(selector)) {
              if (out.length >= 3) break;
              const label = clean(labelOf(c));
              if (label.length <= 40 && MORE.test(label) && shown(c)) out.push(controlItem(c, live));
            }
            return out;
          };
          // found: exact (visible), hidden (in the page but not shown), words (all words in one part) or none.
          lib.search = (raw, o) => {
            o = o || {};
            lib.base(o.base);
            const want = norm(raw), list = roots();
            if (!want) return o.quick ? false : { found: 'none' };
            const all = holders(want, list, o.quick ? 12 : 40);
            const whole = all.filter(e => norm(e.textContent) === want || labelText(e) === want);
            const ordered = [...whole, ...all.filter(e => !whole.includes(e))];
            // A hit in the source of a formula stands for the drawn formula, and only when the page shows no other hit.
            const plain = ordered.filter(e => !formulaOf(e)), formulas = [...new Set(ordered.map(formulaOf).filter(Boolean))].filter(shown);
            const direct = plain.filter(shown), hidden = plain.filter(e => !shown(e));
            const visible = direct.length ? direct : formulas;
            lib.hits = visible.length ? visible : hidden;
            if (o.quick) return visible.length > 0;
            const live = liveIds(list), max = o.maxText || 3000, result = { found: 'none' };
            if (visible.length) {
              result.found = 'exact';
              result.hits = visible.slice(0, 8).map(e => describe(e, live));
              const near = nearOf(targetOf(visible[0]), live);
              if (near.length) result.near = near;
              result.lines = [...new Set(visible.slice(0, 8).map(lineOf))].join('\n').slice(0, max);
            } else if (hidden.length) {
              result.found = 'hidden';
              result.hits = hidden.slice(0, 4).map(e => {
                const item = describe(e, live), by = revealOf(e);
                delete item.inView;
                if (by) item.revealBy = controlItem(by, live);
                else if (untilFound(e)) item.reveal = 'scroll';
                return item;
              });
              result.lines = [...new Set(hidden.slice(0, 4).map(lineOf))].join('\n').slice(0, max);
            } else {
              const terms = [...new Set(want.split(' ').filter(t => t.length > 1))];
              const block = terms.length > 1 ? wordsBlock(terms, list) : null;
              if (block && shown(block)) {
                result.found = 'words';
                lib.hits = [block];
                const section = sectionOf(block) || clean(labelOf(block)).slice(0, 80);
                if (section) result.section = section;
                const controls = [...block.querySelectorAll(selector)].filter(shown).slice(0, 8).map(c => controlItem(c, live));
                if (controls.length) result.near = controls;
                result.lines = clean(block.innerText || block.textContent).slice(0, Math.min(max, 600));
              } else {
                const similar = similarLines(terms.length ? terms : [want], Math.min(max, 2000));
                if (similar) result.similar = similar;
              }
              const more = moreButtons(live);
              if (more.length) result.more = more;
            }
            if (list.foreign) result.frames = list.foreign;
            return result;
          };
          // Brings a hit into view (start: at the top below a fixed header; center: in the middle).
          lib.scrollToHit = (k, where) => {
            const e = lib.hits && lib.hits[k];
            if (!e || !e.isConnected) return false;
            const target = targetOf(e);
            target.scrollIntoView({ block: where === 'center' ? 'center' : 'start', inline: 'nearest', behavior: 'instant' });
            if (where !== 'center') {
              const room = Math.round(Math.min(120, innerHeight * 0.15)), top = rectOf(target).top;
              if (top < room) window.scrollBy({ top: top - room, behavior: 'instant' });
            }
            return true;
          };
          // hidden="until-found" opens the way find-in-page opens it: beforematch, then the attribute goes.
          lib.reveal = k => {
            const e = lib.hits && lib.hits[k], box = e && untilFound(e);
            if (!box) return false;
            box.dispatchEvent(new Event('beforematch', { bubbles: true }));
            box.removeAttribute('hidden');
            return true;
          };

          // ── Scrolling through the page ──────────────────────────────────────────────────────────────────────────
          // Content that appears on scrolling (IntersectionObserver, scroll listeners, virtualized lists) is only there
          // once the page was scrolled to it: the page and its large scroll areas are scrolled through step by step.
          const sweep = {};
          const isMain = e => e === document.scrollingElement || e === document.documentElement;
          const scrollerList = () => {
            const list = [document.scrollingElement || document.documentElement];
            let seen = 0;
            if (document.body) for (const e of document.body.querySelectorAll('*')) {
              if (++seen > 30000 || list.length > 4) break;
              if (e.clientHeight < 150 || e.scrollHeight <= e.clientHeight + 40) continue;
              if (e.clientWidth * e.clientHeight < innerWidth * innerHeight * 0.15) continue;
              const overflow = getComputedStyle(e).overflowY;
              if (overflow === 'auto' || overflow === 'scroll' || overflow === 'overlay') list.push(e);
            }
            return list;
          };
          const at = k => { const e = sweep.scrollers && sweep.scrollers[k]; return e ? [Math.round(e.scrollTop), Math.round(e.scrollHeight), e.clientHeight] : null; };
          lib.at = at;
          lib.sweepStart = () => {
            if (sweep.observer) sweep.observer.disconnect();
            sweep.scrollers = scrollerList();
            sweep.start = sweep.scrollers.map(e => e.scrollTop);
            sweep.left = window.scrollX;
            sweep.last = performance.now(); sweep.added = 0; sweep.removed = 0;
            sweep.observer = new MutationObserver(records => {
              sweep.last = performance.now();
              for (const r of records) {
                for (const n of r.addedNodes) if (n.nodeType === 1) sweep.added++;
                for (const n of r.removedNodes) if (n.nodeType === 1 && clean(n.textContent)) sweep.removed++;
              }
            });
            sweep.observer.observe(document, { childList: true, subtree: true, characterData: true });
            return { scrollers: sweep.scrollers.map((e, k) => at(k)), visible: document.visibilityState === 'visible',
              width: innerWidth, height: innerHeight };
          };
          // One step down (about a screen), or to a position.
          lib.scrollStep = (k, top) => {
            const e = sweep.scrollers && sweep.scrollers[k];
            if (!e) return null;
            const target = top === null || top === undefined ? e.scrollTop + Math.round(e.clientHeight * 0.85) : top;
            if (isMain(e)) window.scrollTo({ top: target, left: window.scrollX, behavior: 'instant' });
            else e.scrollTo({ top: target, behavior: 'instant' });
            return at(k);
          };
          // Waits until the page stands still and has changed nothing for a moment; then looks for the text.
          lib.settle = async (raw, quiet, max) => {
            const start = performance.now(), where = () => sweep.scrollers.map(e => e.scrollTop).join(':');
            let position = where();
            await sleep(40);
            while (performance.now() - start < max) {
              const now = where();
              if (now === position && performance.now() - sweep.last >= quiet) break;
              position = now;
              await sleep(30);
            }
            return { found: lib.search(raw, { quick: true }), at: sweep.scrollers.map((e, k) => at(k)) };
          };
          lib.sweepEnd = (restore, complete) => {
            if (sweep.observer) { sweep.observer.disconnect(); sweep.observer = null; }
            if (restore && sweep.scrollers) sweep.scrollers.forEach((e, k) => {
              if (isMain(e)) window.scrollTo({ top: sweep.start[k], left: sweep.left, behavior: 'instant' });
              else e.scrollTo({ top: sweep.start[k], behavior: 'instant' });
            });
            // Lists that drop rows on scrolling must be scrolled through again for every search, and so must a page
            // that was not scrolled through to its end.
            const virtualized = sweep.removed > 20, height = (document.scrollingElement || document.documentElement).scrollHeight;
            if (restore && complete) window.__missumSwept = { height, virtualized };
            return { added: sweep.added || 0, removed: sweep.removed || 0, virtualized, height };
          };
          // A page scrolled through completely before (and not grown since) holds everything already.
          lib.swept = () => {
            const s = window.__missumSwept, h = (document.scrollingElement || document.documentElement).scrollHeight;
            return !!s && !s.virtualized && Math.abs(s.height - h) <= h * 0.05;
          };
          return lib;
        })();

        """;

    /// <summary>
    /// Reads the visible page: controls in the viewport with numbers that stay with their element (data-missum-id =
    /// elementIndex), headings, drawings, the visible text and the scroll position. Links open in the same tab.
    /// </summary>
    internal const string Snapshot = Library + """
        (() => {
          const o = __OPTIONS__, L = window.__missumLib;
          const { clean, selector, labelOf, remember, identify } = L;
          L.base(o.base);
          document.querySelectorAll('a[target]').forEach(a => { if (a.target !== '_self') a.target = '_self'; });
          const vw = innerWidth, vh = innerHeight, elements = [];
          // Widgets often make plain elements clickable (SVG cells, cards) with only a pointer cursor and a click
          // handler: the outermost such element in view counts as a control too.
          const pointer = [];
          { let seen = 0;
            for (const e of document.body ? document.body.querySelectorAll('*') : []) {
              if (++seen > 8000) break;
              if (e.matches(selector) || e.closest(selector)) continue;
              const r = e.getBoundingClientRect();
              if (r.width < 6 || r.height < 6 || r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw) continue;
              if (getComputedStyle(e).cursor !== 'pointer') continue;
              const parent = e.parentElement;
              if (parent && getComputedStyle(parent).cursor === 'pointer') continue;
              pointer.push(e);
            } }
          const pointerSet = new Set(pointer);
          const live = L.liveIds();
          for (const e of [...document.querySelectorAll(selector), ...pointer]) {
            if (elements.length >= o.maxElements) break;
            if (e.disabled) continue;
            const r = e.getBoundingClientRect();
            if (r.width < 2 || r.height < 2 || r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw) continue;
            const s = getComputedStyle(e);
            if (s.visibility === 'hidden' || s.display === 'none' || Number(s.opacity) === 0) continue;
            const hit = document.elementFromPoint(Math.min(Math.max(r.left + r.width / 2, 0), vw - 1), Math.min(Math.max(r.top + r.height / 2, 0), vh - 1));
            if (hit && hit !== e && !e.contains(hit) && !hit.contains(e)) continue;
            const tag = e.tagName.toLowerCase(), type = (e.getAttribute('type') || '').toLowerCase();
            let id = e.getAttribute('data-missum-id');
            if (id) remember(e, id); else id = identify(e, live);
            const item = { i: Number(id), tag };
            const role = e.getAttribute('role'); if (role) item.role = role;
            if (type) item.type = type;
            const label = labelOf(e);
            if (!label && tag !== 'a' || pointerSet.has(e)) item.at = [Math.round(r.left + r.width / 2), Math.round(r.top + r.height / 2)];
            if (tag === 'rect' || tag === 'circle' || tag === 'path' || tag === 'g') { const f = e.getAttribute('fill'); if (f) item.fill = f.slice(0, 20); }
            if (label) item.text = label.slice(0, 80);
            if (tag === 'a') { const h = e.getAttribute('href') || ''; if (h && !h.startsWith('javascript:')) item.href = e.href.slice(0, 120); }
            if ((tag === 'input' && !['submit', 'button', 'checkbox', 'radio'].includes(type)) || tag === 'textarea') {
              item.value = (e.value || '').slice(0, 80); if (e.placeholder) item.placeholder = e.placeholder.slice(0, 60);
              if (type === 'range') { item.min = e.min || '0'; item.max = e.max || '100'; if (e.step) item.step = e.step; }
            }
            if (type === 'checkbox' || type === 'radio') item.checked = e.checked;
            if (tag === 'select') { item.value = clean(e.options[e.selectedIndex] ? e.options[e.selectedIndex].text : '').slice(0, 60);
              item.options = [...e.options].slice(0, 15).map(x => clean(x.text).slice(0, 40)); }
            elements.push(item);
          }
          let text = '', truncated = false;
          if (document.body) {
            L.freshClips();
            const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
            const formulas = new Set(), parts = []; let length = 0, last = null, visited = 0;
            while (walker.nextNode() && visited++ < 30000) {
              const node = walker.currentNode; let value = clean(node.nodeValue);
              if (!value || !node.parentElement) continue;
              const p = node.parentElement, tagName = p.tagName;
              if (tagName === 'SCRIPT' || tagName === 'STYLE' || tagName === 'NOSCRIPT') continue;
              // A drawn formula falls apart into single signs; its source says it in one piece, once.
              const formula = p.closest('.katex'), source = formula && formula.querySelector('annotation');
              let r, box = p;
              if (source) {
                if (formulas.has(formula)) continue;
                formulas.add(formula);
                box = formula; r = formula.getBoundingClientRect(); value = '$' + clean(source.textContent) + '$';
              } else { const range = document.createRange(); range.selectNodeContents(node); r = range.getBoundingClientRect(); }
              if (r.width === 0 || r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw || !L.seen(box, r)) continue;
              const block = p.closest('p,li,h1,h2,h3,h4,h5,h6,td,th,div,section,article,dd,dt,pre,blockquote');
              parts.push((block !== last && parts.length ? '\n' : ' ') + value); last = block;
              length += value.length + 1;
              if (length >= o.maxText) { truncated = true; break; }
            }
            text = parts.join('').replace(/^ /gm, '').slice(0, o.maxText);
          }
          const height = Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0);
          // The page outline: an empty list means the page has no heading (its name is then only the title).
          // A long outline is shown around the current position, with the page's name first; closed menus and
          // navigation bars do not belong to it.
          const outline = [...document.querySelectorAll('h1,h2,h3,[role=heading]')]
            .filter(h => { const r = h.getBoundingClientRect(); return r.width > 0 && r.height > 0 && L.seen(h, r)
              && !h.closest('nav,[role=navigation],[role=menu],[role=menubar],[aria-hidden=true]') && clean(h.innerText); });
          let current = -1;
          outline.forEach((h, k) => { if (h.getBoundingClientRect().top < vh * 0.5) current = k; });
          const from = Math.max(0, Math.min(current - 4, outline.length - 12));
          let shownHeadings = outline.slice(from, from + 12);
          const name = outline.find(h => h.tagName === 'H1');
          if (name && !shownHeadings.includes(name)) shownHeadings = [name, ...outline.slice(from + 1, from + 12)];
          const headings = shownHeadings.map(h => ({ level: h.tagName.length === 2 ? Number(h.tagName[1]) : Number(h.getAttribute('aria-level') || 2),
              text: clean(h.innerText).slice(0, 120) }));
          // Drawings carry their meaning in shapes, not text: list the visible coloured shapes, lines and labels of
          // each SVG in view (centre in viewport pixels like elements[].at), skipping blank backgrounds.
          const blank = /^(none|transparent|#fff|#ffffff|white|rgb\(255, ?255, ?255\))$/i;
          const graphics = [];
          let shapes = 0;
          for (const svg of document.querySelectorAll('svg')) {
            const box = svg.getBoundingClientRect();
            if (box.width < 40 || box.height < 40 || box.bottom < 0 || box.top > vh || box.right < 0 || box.left > vw) continue;
            const items = [];
            for (const e of svg.querySelectorAll('rect,circle,ellipse,polygon,path,line,polyline,text')) {
              if (shapes >= 160) break;
              const r = e.getBoundingClientRect();
              if (r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw) continue;
              const tag = e.tagName.toLowerCase(), item = { shape: tag, at: [Math.round(r.left + r.width / 2), Math.round(r.top + r.height / 2)] };
              if (tag === 'text') { const t = clean(e.textContent); if (!t) continue; item.text = t.slice(0, 40); }
              else if (tag === 'line' || tag === 'polyline') {
                item.from = [Math.round(r.left), Math.round(r.top)]; item.to = [Math.round(r.right), Math.round(r.bottom)];
                item.stroke = e.getAttribute('stroke') || getComputedStyle(e).stroke;
              } else {
                const fill = e.getAttribute('fill') || getComputedStyle(e).fill;
                if (!fill || blank.test(fill.trim())) continue;
                item.fill = fill.slice(0, 24); item.size = [Math.round(r.width), Math.round(r.height)];
              }
              if (e.hasAttribute('data-missum-id')) item.i = Number(e.getAttribute('data-missum-id'));
              items.push(item); shapes++;
            }
            if (items.length) graphics.push({ label: clean(svg.getAttribute('aria-label') || '').slice(0, 80), box: [Math.round(box.left), Math.round(box.top), Math.round(box.width), Math.round(box.height)], items });
          }
          return { url: location.href, title: document.title, headings, elements, graphics, text, textTruncated: truncated,
            scroll: { y: Math.round(scrollY), viewport: vh, height: Math.round(height),
              ...(current >= 0 && outline.length > 12 ? { section: clean(outline[current].innerText).slice(0, 80) } : {}) },
            moreAbove: scrollY > 4, moreBelow: scrollY + vh < height - 4, doc: window.__missumDoc, next: window.__missumNext };
        })()
        """;
}
