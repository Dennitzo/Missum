using System.Text.Json;

namespace Missum.Core.Coding;

/// <summary>One offline, source-bound Lean checker for native projects and the research runner.</summary>
public static class LeanProofHarness
{
    public const string LeanVersion = "4.30.0";

    /// <summary>Execute with Python and the selected research work directory as CWD.</summary>
    public static string CreateScript(JsonElement arguments) =>
        "CONFIG_JSON = " + JsonSerializer.Serialize(arguments.GetRawText()) + "\n" + Script;

    private const string Script = """"
        import hashlib, json, os, pathlib, re, shutil, signal, subprocess, sys, tempfile, time, uuid
        # Native Windows Python may inherit a legacy console encoding even though
        # the command bridge reads UTF-8. Compiler diagnostics and theorem types
        # contain Unicode; they must never turn a real failure into empty stdout.
        if hasattr(sys.stdout, "reconfigure"):
            sys.stdout.reconfigure(encoding="utf-8", errors="backslashreplace")
        if hasattr(sys.stderr, "reconfigure"):
            sys.stderr.reconfigure(encoding="utf-8", errors="backslashreplace")
        CONFIG = json.loads(CONFIG_JSON)
        PREPARE_ONLY = "--missum-prepare-only" in sys.argv[1:]
        VERSION = "4.30.0"
        CONTRACT = "declarative-lean-audited-v2"
        STARTED = time.monotonic()
        DEADLINE = STARTED + int(CONFIG.get("timeoutSeconds", 300))
        ROOT = pathlib.Path.cwd().resolve()
        PROOF_ROOT = ROOT / "lean"
        # Generated audit inputs, receipts and inline drafts stay out of the proof tree.
        MISSUM_ROOT = PROOF_ROOT / ".missum"
        AUDIT_ROOT = MISSUM_ROOT / "audit"
        RECEIPT_ROOT = MISSUM_ROOT / "receipts"
        DRAFT_ROOT = MISSUM_ROOT / "drafts"
        RESULT ={"success": False, "projectId": CONFIG["projectId"], "operation": CONFIG.get("operation", "check"),
                  "formalVerification": "NotEstablished", "sourceContract": CONTRACT, "leanVersion": VERSION,
                  "projectDirectory": "lean", "networkAccess": "not-required", "diagnostics": []}
        if isinstance(CONFIG.get("skill"), str):
            # Which version of the skill „Lean-Beweis“ guided the author: lets failure rates be compared later.
            RESULT["skill"] = CONFIG["skill"][:80]

        def atomic_write(path, text):
            path.parent.mkdir(parents=True, exist_ok=True)
            tmp = path.with_name(path.name + "." + uuid.uuid4().hex + ".tmp")
            try:
                tmp.write_text(text, encoding="utf-8", newline="\n")
                tmp.replace(path)
            finally:
                tmp.unlink(missing_ok=True)

        def safe_path(relative, must_exist=False):
            if not isinstance(relative, str) or not relative or len(relative) > 1024 or ":" in relative or "\\" in relative:
                raise ValueError("A relative project path using / is required.")
            path = ROOT / relative
            if pathlib.Path(relative).is_absolute() or any(p in ("..", ".git") for p in pathlib.Path(relative).parts):
                raise ValueError("The proof path must stay inside the selected project.")
            cursor = path
            while cursor != ROOT:
                if cursor.is_symlink():
                    raise ValueError("Linked proof paths are not accepted.")
                cursor = cursor.parent
            path = path.resolve(strict=must_exist)
            if ROOT not in path.parents:
                raise ValueError("The proof path leaves the selected project.")
            if path.suffix != ".lean":
                raise ValueError("A .lean source file is required.")
            return path

        def run(command, cwd, env):
            remaining = DEADLINE - time.monotonic()
            if remaining <= 0:
                raise subprocess.TimeoutExpired(command, 0)
            completed = subprocess.run(command, cwd=cwd, env=env, capture_output=True, text=True,
                                       encoding="utf-8", errors="replace", check=False, timeout=remaining)
            return {"command": command, "exitCode": completed.returncode,
                    "stdout": completed.stdout, "stderr": completed.stderr}

        def validate(source):
            if not source.strip() or len(source) > 64000:
                raise ValueError("Lean source must contain 1 to 64000 characters.")
            for number, text in enumerate(source.splitlines(), 1):
                column = next((i for i, c in enumerate(text) if c in "#«»"), -1)
                if column >= 0:
                    # Name the place: the character is rejected everywhere, also in comments and strings.
                    raise ValueError("Directives and escaped identifiers are not accepted in declarative proof sources: '"
                                     + text[column] + "' in line " + str(number) + ", column " + str(column + 1) + ": "
                                     + text.strip()[:160] + " -- The characters # « » are rejected everywhere, also in comments "
                                     "(write 'Nr. 3' instead of a number sign, no Markdown headings). Remove it and check again.")
            def trusted_import(match):
                modules = match.group(1).split()
                if not modules or any(re.fullmatch(r"(?:Mathlib|Std|Init)(?:\.[A-Za-z0-9_]+)*", m) is None for m in modules):
                    raise ValueError("Only installed Mathlib, Std and Init modules may be imported.")
                return ""
            stripped = re.sub(r"(?m)^[ \t]*import[ \t]+([^\r\n]+)[ \t]*\r?$", trusted_import, source)
            forbidden = {"sorry", "sorryAx", "admit", "axiom", "constant", "set_option", "import", "prelude",
                         "run_cmd", "run_tac", "run_elab", "elab", "elab_rules", "macro", "macro_rules", "syntax",
                         "initialize", "builtin_initialize", "attribute", "IO", "System", "Lean", "unsafe", "extern",
                         "implemented_by", "register_option", "simproc", "builtin_simproc", "native_decide", "ofReduceBool",
                         "ofReduceNat", "export", "notation", "infix", "infixl", "infixr", "prefix", "postfix"}
            bad = forbidden.intersection(re.findall(r"[^\W]+", stripped, re.UNICODE))
            if bad:
                places = []
                for word in sorted(bad):
                    number = next((n for n, text in enumerate(stripped.splitlines(), 1)
                                   if re.search(r"(?<![^\W])" + re.escape(word) + r"(?![^\W])", text, re.UNICODE)), 0)
                    places.append(word + " (line " + str(number) + ")")
                raise ValueError("Unsupported declaration or proof admission: " + ", ".join(places)
                                 + " -- These words are rejected everywhere, also in comments and names. Reword and check again.")
            return stripped

        MESSAGE = re.compile(r"^(.*?\.lean):(\d+):(\d+): (error|warning|info)(?:\([^)]*\))?: (.*)$")
        # Linters about the style of a proof script. They say nothing about what a theorem states or proves.
        STYLE_LINTERS = {"linter.unusedSimpArgs", "linter.unnecessarySeqFocus", "linter.unusedTactic",
                         "linter.unreachableTactic", "linter.unnecessarySimpa", "linter.deprecated"}

        def plain_messages(text, structured):
            # lean --json prints one object per message. They become the usual compiler lines (receipts, app and evidence
            # read those), and the exact linter name of each message is kept beside them.
            result = []
            for line in text.splitlines():
                try:
                    message = json.loads(line) if line.startswith("{") else None
                    place, data = message["pos"], message["data"]
                    linter = message.get("kind") if str(message.get("kind")).startswith("linter.") else None
                    severity = "info" if message["severity"] == "information" else message["severity"]
                    entry = {"line": place["line"], "column": place["column"], "severity": severity,
                             "message": data.rstrip(), "linter": linter}
                    name = message.get("fileName", "")
                    result.append(name + ":" + str(place["line"]) + ":" + str(place["column"]) + ": "
                                  + severity + ": " + data.rstrip())
                    structured.append(entry)
                except (ValueError, KeyError, TypeError):
                    result.append(line)
            return "\n".join(result)

        def compiler_messages(text, offset, structured=()):
            # One entry per compiler message, with the line of the checked source instead of the audit copy.
            if structured:
                return [{**entry, "line": max(1, entry["line"] - offset), "column": entry["column"] + 1,
                         "linter": entry["linter"] or ("linter.deprecated" if entry["severity"] == "warning"
                                                      and "has been deprecated: " in entry["message"].split("\n")[0] else None)}
                        for entry in structured if "MISSUM_AXIOM_AUDIT:" not in entry["message"]]
            blocks, current = [], None
            for line in text.splitlines():
                if "MISSUM_AXIOM_AUDIT:" in line:
                    current = None
                    continue
                match = MESSAGE.match(line)
                if match:
                    current = {"line": max(1, int(match.group(2)) - offset), "column": int(match.group(3)) + 1,
                               "severity": match.group(4), "lines": [match.group(5)]}
                    blocks.append(current)
                elif current is not None:
                    current["lines"].append(line)
            for block in blocks:
                message = "\n".join(block.pop("lines")).rstrip()
                linter = re.search(r"set_option (linter\.[A-Za-z0-9_.]+) false", message)
                block["message"] = message
                # A deprecated declaration name is linter.deprecated (its message has no note); a deprecated
                # tactic such as push_neg is not governed by that option and stays a plain warning.
                block["linter"] = linter.group(1) if linter else (
                    "linter.deprecated" if "has been deprecated: " in message.split("\n")[0] else None)
            return blocks

        def shorten(text, limit):
            # A goal state ends with the goal: keep the beginning (the error) and the end (the goal).
            if len(text) <= limit:
                return text
            head = limit * 2 // 5
            return text[:head].rstrip() + "\n  [...]\n" + text[-(limit - head - 9):].lstrip()

        DECLARATION = re.compile(r"\s*(?:@\[[^\]]*\]\s*)?(?:(?:private|protected|noncomputable|nonrec|partial)\s+)*"
                                 r"(theorem|lemma|def|abbrev|example|instance|structure|class|inductive)\b[ \t]*([^\s:({\[⦃]+)?")

        def owner_of(line, source):
            # The declaration a compiler message belongs to: the last one that starts at or above its line.
            owner = None
            for number, text in enumerate(source.splitlines(), 1):
                if number > line:
                    break
                match = DECLARATION.match(text)
                if match:
                    owner = match.group(2) or match.group(1)
            return owner

        def suggestions(blocks, source):
            # Answers of exact?, apply?, simp? and rw?, each with the theorem it belongs to.
            found = []
            for block in blocks:
                # `ring` prints "Try this: ring_nf" when it fails; that never closes the goal.
                if block["severity"] == "info" and "tactic failed to close the goal" not in block["message"]:
                    owner = owner_of(block["line"], source)
                    found.append("line " + str(block["line"]) + (" (" + owner + ")" if owner else "") + ": " + block["message"][:400])
            return found[:10]

        def skill_script(name):
            # Helper scripts of the skill, copied next to the proofs by the host. Their results are hints: acceptance
            # depends only on the compiler and the axiom audit above.
            folder = CONFIG.get("skillScripts")
            path = ROOT / folder / name if isinstance(folder, str) else None
            return path if path and path.is_file() else None

        def start_probes(source_file, env):
            script = skill_script("lean_gegenprobe.py")
            if script is None:
                return None
            output = tempfile.TemporaryFile()
            process = subprocess.Popen([sys.executable, "-B", "-X", "utf8", str(script), str(source_file), "--json"],
                                       cwd=ROOT, env=env, stdout=output, stderr=subprocess.DEVNULL, start_new_session=True)
            return process, output

        def stop_probes(probes):
            if probes and probes[0].poll() is None:
                try:
                    if hasattr(os, "killpg"): os.killpg(probes[0].pid, signal.SIGKILL)
                    else: probes[0].kill()
                except OSError:
                    pass
                probes[0].wait()

        def finish_probes(probes):
            # The probes run beside the check, so normally nothing is left to wait for.
            try:
                probes[0].wait(timeout=max(1, min(120, DEADLINE - time.monotonic())))
            except subprocess.TimeoutExpired:
                stop_probes(probes)
                return {"fazit": "Nicht geprüft: Die Gegenproben brauchten zu lange.", "zeitlimit": True}
            probes[1].seek(0)
            try:
                answer = json.loads(probes[1].read().decode("utf-8"))
            except ValueError:
                return {"fazit": "Nicht geprüft: Die Gegenproben lieferten kein Ergebnis."}
            found = [entry for entry in answer["befunde"] if entry["ergebnis"] == "befund"]
            unclear = [entry for entry in answer["befunde"] if entry["ergebnis"] == "nicht geprüft"]
            return {"saetze": len(answer["saetze"]), "befunde": found[:30], "anzahlBefunde": len(found),
                    "nichtGeprueft": [{key: entry[key] for key in ("satz", "probe", "hypothese") if key in entry} for entry in unclear[:20]],
                    "erfuellbar": answer.get("erfuellbar", [])[:40],
                    "fazit": str(len(found)) + " Befund(e). Beheben oder im Bericht nennen." if found else "Ohne Befund."}

        def similar_names(failing, env):
            # An unknown Mathlib name is the most common dead end: look up the nearest existing names at once.
            script, names = skill_script("lean_suche.py"), []
            for block in failing:
                for name in re.findall(r"(?:Unknown (?:identifier|constant)|environment does not contain) [`'‘]([^`'’\s]+)", block["message"]):
                    if ("_" in name or "." in name) and name not in names:
                        names.append(name)
            if script is None or not names or DEADLINE - time.monotonic() < 30:
                return None
            try:
                answer = subprocess.run([sys.executable, "-B", "-X", "utf8", str(script), "--anzahl", "3", "--", *names[:5]], cwd=ROOT, env=env,
                                        capture_output=True, text=True, encoding="utf-8", errors="replace",
                                        timeout=min(90, DEADLINE - time.monotonic()))
                return [entry for entry in json.loads(answer.stdout)["treffer"] if entry["namen"]]
            except (subprocess.TimeoutExpired, ValueError, KeyError, OSError):
                return None

        def error_report(blocks, source, budget=5200, first=2200, rest=520, maximum=10):
            lines = source.splitlines()
            report, used = [], 0
            for index, block in enumerate(blocks):
                if len(report) >= maximum or used >= budget:
                    break
                entry = {"line": block["line"], "column": block["column"]}
                if 1 <= block["line"] <= len(lines):
                    entry["source"] = lines[block["line"] - 1].strip()[:200]
                owner = owner_of(block["line"], source)
                if owner:
                    entry["theorem"] = owner
                if block["severity"] == "warning":
                    entry["warning"] = block["linter"] or "warning"
                entry["message"] = shorten(block["message"], min(first if index == 0 else rest, max(200, budget - used)))
                used += len(entry["message"]) + len(entry.get("source", "")) + 60
                report.append(entry)
            return report

        def name_examples(source):
            # Rename anonymous examples only outside comments and strings. Their kernel
            # declarations then remain available for transitive axiom inspection.
            result, index, depth, in_string, count = [], 0, 0, False, 0
            while index < len(source):
                if depth:
                    if source.startswith("/-", index): depth += 1; result.append("/-"); index += 2
                    elif source.startswith("-/", index): depth -= 1; result.append("-/"); index += 2
                    else: result.append(source[index]); index += 1
                elif in_string:
                    char = source[index]; result.append(char); index += 1
                    if char == "\\" and index < len(source): result.append(source[index]); index += 1
                    elif char == '"': in_string = False
                elif source.startswith("--", index):
                    end = source.find("\n", index)
                    if end < 0: end = len(source)
                    result.append(source[index:end]); index = end
                elif source.startswith("/-", index): depth = 1; result.append("/-"); index += 2
                elif source[index] == '"': in_string = True; result.append('"'); index += 1
                elif source.startswith("example", index) and (index == 0 or not (source[index-1].isalnum() or source[index-1] in "_'")) and (index+7 == len(source) or not (source[index+7].isalnum() or source[index+7] in "_'")):
                    count += 1; result.append("theorem missumExample" + str(count)); index += 7
                else: result.append(source[index]); index += 1
            return "".join(result)

        def main():
            operation = RESULT["operation"]
            if operation not in ("initialize", "check"):
                raise ValueError("operation must be initialize or check.")
            use_mathlib = CONFIG.get("useMathlib", True)
            if type(use_mathlib) is not bool:
                raise ValueError("useMathlib must be a boolean.")
            RESULT["useMathlib"] = use_mathlib
            # Never run a project's own Lake configuration. Only a fixed compiler and
            # provisioned standard-library roots participate in the trusted environment.
            compiler = os.environ.get("MISSUM_LEAN_COMPILER") or shutil.which("lean")
            if not compiler:
                RESULT.update(blocked=True, missingDependency="Lean 4.30.0", message="Install the pinned Lean toolchain before using the proof tool.")
                return 127
            env = os.environ.copy()
            env.pop("LEAN_PATH", None)
            env.pop("LEAN_SRC_PATH", None)
            env["ELAN_TOOLCHAIN"] = "leanprover/lean4:v" + VERSION
            version = run([compiler, "--version"], ROOT, env)
            RESULT.update(compiler=compiler, version=version["stdout"].strip())
            if version["exitCode"] != 0 or not re.search(r"\b" + re.escape(VERSION) + r"\b", version["stdout"]):
                RESULT.update(blocked=True, message="The installed compiler does not match pinned Lean " + VERSION, toolchainDiagnostic=version)
                return 127
            mathlib = None
            library_roots = []
            if use_mathlib:
                candidates = [os.environ.get("MISSUM_LEAN_MATHLIB_ROOT"), "/opt/mathlib",
                              str(pathlib.Path.home() / ".cache" / "Missum" / "lean" / ("mathlib-v" + VERSION))]
                mathlib = next((pathlib.Path(p).resolve() for p in candidates if p and (pathlib.Path(p)/".lake/build/lib/lean/Mathlib.olean").is_file()), None)
                if mathlib is None:
                    RESULT.update(blocked=True, missingDependency="precompiled Mathlib for Lean " + VERSION,
                                  message="Provision Mathlib once; set MISSUM_LEAN_MATHLIB_ROOT. Proof checks never download dependencies.")
                    return 127
                toolchain = (mathlib/"lean-toolchain").read_text(encoding="utf-8").strip()
                if toolchain != "leanprover/lean4:v" + VERSION:
                    raise ValueError("Mathlib and Lean toolchain versions do not match.")
                library_roots = [mathlib/".lake/build/lib/lean"]
                library_roots += sorted(p for p in (mathlib/".lake/packages").glob("*/.lake/build/lib/lean") if p.is_dir())
                env["LEAN_PATH"] = os.pathsep.join(str(p) for p in library_roots)
                RESULT["mathlibRoot"] = str(mathlib)
                manifest = mathlib/"lake-manifest.json"
                RESULT["mathlibManifestSha256"] = hashlib.sha256(manifest.read_bytes()).hexdigest() if manifest.is_file() else None
                revision = mathlib/"missum-mathlib-revision"
                if not revision.is_file(): revision = mathlib/"missum-revision"
                RESULT["mathlibRevision"] = revision.read_text(encoding="utf-8").strip() if revision.is_file() else None
            if PROOF_ROOT.is_symlink():
                raise ValueError("The Lean project directory must not be a link.")
            PROOF_ROOT.mkdir(parents=True, exist_ok=True)
            atomic_write(PROOF_ROOT/"lean-toolchain", "leanprover/lean4:v" + VERSION + "\n")
            lake_config = 'name = "missum_proofs"\nversion = "0.1.0"\n'
            if mathlib:
                lake_config += '\n[[require]]\nname = "mathlib"\npath = ' + json.dumps(str(mathlib).replace("\\", "/")) + '\n'
            atomic_write(PROOF_ROOT/"lakefile.toml", lake_config)
            atomic_write(PROOF_ROOT/"README.md", "# Missum Lean project\n\nPinned Lean " + VERSION + ". Proof sources remain in this project.\n"
                         "Use Missum's Lean check for offline compiler diagnostics and a transitive axiom audit.\n"
                         "Kernel acceptance verifies the written statement under its explicit hypotheses; it does not verify physical assumptions or experimental evidence.\n")
            if operation == "initialize":
                RESULT.update(success=True, initialized=True, prepared=PREPARE_ONLY, message="Lean project initialized; no mathematical statement has been proved.")
                return 0
            source_value, source_path = CONFIG.get("source"), CONFIG.get("path")
            if source_value is not None and source_path is not None:
                raise ValueError("Use either source or path, not both.")
            if source_path is not None:
                source_file = safe_path(source_path, must_exist=True)
                with source_file.open("rb") as source_stream:
                    source_bytes = source_stream.read(256001)
                if len(source_bytes) > 256000:
                    raise ValueError("Lean source is too large.")
                # Decode and bind exactly one byte snapshot. Reading the content
                # and its hash separately could certify a concurrent file edit.
                source = source_bytes.decode("utf-8-sig")
            elif isinstance(source_value, str):
                source = source_value
                source_bytes = source.encode("utf-8")
                # Validate before persisting untrusted source.
                validate(source)
                origin = CONFIG.get("origin")
                if origin is not None:
                    # The host read this project file and passed its text inline. Bind the
                    # receipt to that file instead of persisting an anonymous copy.
                    source_file = safe_path(origin, must_exist=True)
                    with source_file.open("rb") as origin_stream:
                        source_bytes = origin_stream.read(256001)
                    if len(source_bytes) > 256000 or source_bytes.decode("utf-8-sig") != source:
                        raise ValueError("The Lean file changed before the check; check the current file again.")
                else:
                    # A draft is a real check of these statements, but never the evidence for a file.
                    RESULT["draft"] = True
                    source_file = DRAFT_ROOT / ("Proof" + hashlib.sha256(source.encode("utf-8")).hexdigest()[:16] + ".lean")
                    atomic_write(source_file, source)
            else:
                raise ValueError("A source string or existing project-relative .lean path is required.")
            body = name_examples(validate(source))
            source_hash = hashlib.sha256(source.encode("utf-8")).hexdigest()
            file_hash = hashlib.sha256(source_bytes).hexdigest()
            RESULT.update(source=str(source_file.relative_to(ROOT)).replace("\\", "/"), sourceSha256=source_hash, sourceFileSha256=file_hash, sourceText=source)
            audit = '''
        run_cmd do
          let env ← Lean.getEnv
          let names := env.constants.foldStage2 (fun names name ci =>
            match ci with
            | .thmInfo _ => names.push name
            | _ => names) (#[] : Array Lean.Name)
          let mut proofs : Array Lean.Json := #[]
          let mut every : Array Lean.Name := #[]
          for name in names do
            let axioms ← Lean.collectAxioms name
            for entry in axioms do
              unless every.contains entry do every := every.push entry
            let some info := env.find? name | continue
            if (Lean.privateToUserName name).isInternalDetail then continue
            let some range ← Lean.findDeclarationRanges? name | continue
            let statement ← Lean.Elab.Command.liftTermElabM do
              return (← Lean.Meta.ppExpr info.type).pretty
            proofs := proofs.push (Lean.Json.mkObj [("declaration", Lean.toJson (Lean.privateToUserName name).toString), ("line", Lean.toJson range.selectionRange.pos.line), ("statement", Lean.toJson statement), ("axioms", Lean.toJson (axioms.map Lean.Name.toString))])
          Lean.logInfo ("MISSUM_AXIOM_AUDIT:" ++ (Lean.Json.mkObj [("proofs", Lean.toJson proofs), ("axioms", Lean.toJson (every.map Lean.Name.toString))]).compress)
        '''
            # Source line offsets are disclosed and diagnostics retain exact generated path.
            prefix = "import Lean\n" + ("import Mathlib\n" if use_mathlib else "import Std\n")
            audit_source = prefix + body + "\n" + audit
            audit_hash = hashlib.sha256(audit_source.encode("utf-8")).hexdigest()
            audit_file = AUDIT_ROOT / ("MissumAudit" + audit_hash[:24] + ".lean")
            atomic_write(audit_file, audit_source)
            RESULT.update(checkedSource=str(audit_file.relative_to(ROOT)).replace("\\", "/"),
                          checkedSourceSha256=audit_hash, sourceLineOffset=2)
            # First stage only materializes deterministic inputs. A sandbox run
            # can then freeze those files before the compiler reads them in the
            # second stage; no provenance exemption is needed for generated code.
            if PREPARE_ONLY:
                RESULT.update(success=True, prepared=True,
                              message="Lean sources prepared; the compiler has not checked the statement.")
                return 0
            # Warnings fail the check here instead of in the compiler, so that style hints can be told apart
            # from warnings about the statement (unused hypotheses and variables always fail).
            # autoImplicit=false: a misspelled name is an error instead of silently becoming a variable of the statement.
            probes = start_probes(source_file, env) if use_mathlib and not RESULT.get("draft") else None
            try:
                checked = run([compiler, "--json", "-DautoImplicit=false", "-DmaxErrors=0", str(audit_file)], ROOT, env)
            except BaseException:
                stop_probes(probes)
                raise
            structured = []
            checked["stdout"] = plain_messages(checked["stdout"], structured)
            RESULT.update(exitCode=checked["exitCode"], stdout=checked["stdout"], stderr=checked["stderr"])
            allow_style = CONFIG.get("allowStyleWarnings", False) is True
            RESULT["styleWarnings"] = "hints" if allow_style else "errors"
            blocks = compiler_messages(checked["stdout"] + "\n" + checked["stderr"], 2, structured)
            style = [b for b in blocks if b["severity"] == "warning" and allow_style and b["linter"] in STYLE_LINTERS]
            failing = [b for b in blocks if b["severity"] == "error" or (b["severity"] == "warning" and b not in style)]
            if style:
                # The first lines name the argument or tactic; the note about the linter option is left out.
                RESULT["styleHints"] = ["line " + str(b["line"]) + ": " + " ".join(
                    part.strip() for part in b["message"].split("\n")[:2] if part.strip())[:200] for b in style]
            marker = "MISSUM_AXIOM_AUDIT:"
            # Compiler messages without the audit line, also on success (e.g. "Try this:" of exact? in a draft).
            messages = "\n".join(line for line in (checked["stdout"] + "\n" + checked["stderr"]).splitlines()
                                  if marker not in line and line.strip())
            if messages:
                RESULT["compilerMessages"] = messages
            audits = [json.loads(line.split(marker, 1)[1]) for line in checked["stdout"].splitlines() if marker in line]
            answers = suggestions(blocks, source)
            if answers:
                RESULT["suggestions"] = answers
            if checked["exitCode"] != 0 or failing:
                stop_probes(probes)
                RESULT["diagnostics"] = (checked["stdout"] + "\n" + checked["stderr"]).strip().splitlines()
                RESULT["errorCount"] = len(failing)
                RESULT["errors"] = error_report(failing, source)
                near = similar_names(failing, env)
                if near:
                    RESULT["similarNames"] = near
                flawed = {entry.get("theorem") for entry in error_report(failing, source, budget=10**9, maximum=10**6)}
                # A theorem that uses a failed one is not proved either, although it has no error of its own.
                flawed |= {proof["declaration"].split(".")[-1] for audit_result in audits for proof in audit_result.get("proofs", [])
                           if "sorryAx" in proof["axioms"]}
                names = [match.group(2).split(".")[-1] for match in map(DECLARATION.match, source.splitlines())
                         if match and match.group(1) in ("theorem", "lemma") and match.group(2)]
                RESULT["theoremsWithoutErrors"] = [name for name in names if name not in flawed][:30]
                if checked["exitCode"] == 0:
                    RESULT["message"] = "Warnings count as errors in this check: remove what they name (see errors)."
                return checked["exitCode"] or 1
            if len(audits) != 1 or not audits[0].get("proofs"):
                stop_probes(probes)
                RESULT["message"] = "Compiler succeeded, but no theorem declaration was available for axiom inspection. Add a theorem or example."
                return 2
            # File order; helper lemmas that Lean generates are audited but not listed.
            proofs = sorted(audits[0]["proofs"], key=lambda proof: proof.pop("line", 0))
            allowed_axioms = {"propext", "Classical.choice", "Quot.sound"}
            unexpected = sorted(({axiom for proof in proofs for axiom in proof["axioms"]} | set(audits[0].get("axioms", []))) - allowed_axioms)
            RESULT.update(proofs=proofs, allowedFoundationalAxioms=sorted(allowed_axioms), unexpectedAxioms=unexpected,
                          axiomAudit="passed" if not unexpected else "failed")
            if unexpected:
                stop_probes(probes)
                RESULT["message"] = "The proof depends on unsupported axioms; kernel acceptance is withheld."
                return 2
            if probes:
                RESULT["gegenproben"] = finish_probes(probes)
            if hashlib.sha256(audit_file.read_bytes()).hexdigest() != audit_hash:
                RESULT.update(message="The checked Lean input changed during compilation; check again.", checkedSourceChanged=True)
                return 2
            # Recheck the original path after compilation so edits cannot receive stale acceptance.
            if hashlib.sha256(source_file.read_bytes()).hexdigest() != file_hash:
                RESULT.update(message="The source changed during compilation; check the current source again.", sourceChanged=True)
                return 2
            RESULT.update(success=True, formalVerification="KernelAccepted",
                          verificationScope="The exact formal statements, relative to explicit hypotheses and the reported foundational axioms.")
            return 0

        exit_code = 1
        try:
            exit_code = main()
        except subprocess.TimeoutExpired:
            RESULT.update(timedOut=True, message="Lean preparation or checking exceeded timeoutSeconds.")
            exit_code = 124
        except Exception as error:
            RESULT.update(error=type(error).__name__, message=str(error))
        RESULT["elapsedMilliseconds"] = round((time.monotonic()-STARTED)*1000)
        try:
            if PROOF_ROOT.is_dir() and not PROOF_ROOT.is_symlink():
                receipt_name = "receipt-" + uuid.uuid4().hex + ".json"
                RESULT["receipt"] = "lean/.missum/receipts/" + receipt_name
                atomic_write(RECEIPT_ROOT/receipt_name,json.dumps(RESULT, ensure_ascii=False, indent=2) + "\n")
        except OSError as receipt_error:
            RESULT.update(success=False, formalVerification="NotEstablished", receiptError=str(receipt_error))
            exit_code = 1
        # Keep the complete receipt on disk, including large compiler diagnostics.
        # The command bridge has a small response budget; do not let truncation erase
        # success/exit-code/audit fields or turn a compiler error into an unreadable blob.
        wire = dict(RESULT)
        wire.pop("sourceText", None)  # UI loads the immutable proof from the receipt, not the model context.
        for field in ("stdout", "stderr"):
            value = wire.get(field, "")
            if len(value) > 1800:
                wire[field] = value[:1800]
                wire[field + "Truncated"] = True
        if wire.get("errors"):
            # The error report carries every message with its source line and goal; the raw streams repeat it.
            for field in ("stdout", "stderr", "compilerMessages", "stdoutTruncated", "stderrTruncated"):
                wire.pop(field, None)
            wire["diagnostics"] = [line[:160] for line in wire.get("diagnostics", [])[:3]]
            wire["diagnosticsTruncated"] = True
            wire["errorsShown"] = len(wire["errors"])
        if len(wire.get("styleHints", [])) > 12:
            wire["styleHintCount"] = len(wire["styleHints"])
            wire["styleHints"] = wire["styleHints"][:12]
        if len(wire.get("diagnostics", [])) > 12:
            wire["diagnostics"] = wire["diagnostics"][:12]
            wire["diagnosticsTruncated"] = True
        if "diagnostics" in wire:
            wire["diagnostics"] = [line[:300] for line in wire["diagnostics"]]
        if "proofs" in wire:
            wire["proofs"] = [{**proof, "declaration": proof["declaration"][:256], "statement": proof["statement"][:600],
                               "declarationTruncated": len(proof["declaration"]) > 256,
                               "statementTruncated": len(proof["statement"]) > 600} for proof in wire["proofs"]]
        if len(wire.get("compilerMessages", "")) > 1800:
            wire["compilerMessages"] = wire["compilerMessages"][:1800]
            wire["compilerMessagesTruncated"] = True
        if len(json.dumps(wire, ensure_ascii=False)) > (9000 if wire.get("errors") else 5000):
            wire.pop("stdout", None)
            wire.pop("stderr", None)
            # Keep the compiler's own messages (Try this, errors with goals) within the small response budget.
            if "compilerMessages" in wire:
                wire["compilerMessages"] = wire["compilerMessages"][:1200]
            wire["diagnostics"] = [line[:160] for line in wire.get("diagnostics", [])[:6]]
            wire["detailsInReceipt"] = True
        # Every proved statement is shown: the author compares each one with the intended claim.
        while len(wire.get("proofs", [])) > 1 and len(json.dumps(wire, ensure_ascii=False)) > 16000:
            wire["proofCount"] = len(RESULT["proofs"])
            wire["proofs"] = wire["proofs"][:-1]
            wire["proofsTruncated"] = True
        print(json.dumps(wire, ensure_ascii=True))
        sys.exit(exit_code)
        """";
}
