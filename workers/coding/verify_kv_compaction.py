"""Native KV gate for context compaction on a real model (default: Qwen4-35B-A3B).

Run only while Missum has no active generation. Uses its own session keys; the
resident session of the user is saved by the regular prepare switch and is
restored by its next run. Measures llama.cpp cached_tokens, never infers a hit:

  prime            the agent history H with the run's reasoning setting
  residentSummary  H + summary instruction, same setting   -> must reuse ~all of H
  archiveEffort    H + summary instruction, reasoning off  -> the former summary path
  historyRewrite   H with an early tool argument rewritten -> cost of a rewrite in the middle
  otherSession     a different session in the same slot
  returnToSession  back to H: the snapshot must be restored and reused

Python standard library only. Importing this module sends no requests.
"""
import argparse
import hashlib
import json
from pathlib import Path
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

MODEL = "coding/Qwen4-35B-A3B-UD-Q8_K_XL~d6f11463bda2"
SUMMARY = ("MISSUM_CODING_CONTEXT_SUMMARY_REQUEST\nErstelle eine kompakte Arbeitszusammenfassung für die Fortsetzung "
           "desselben Coding-Auftrags. Antworte nur mit der Arbeitszusammenfassung. Führe keine Werkzeuge aus.")
TOOLS = [dict(type="function", function=dict(name=name, description=description, parameters=dict(
    type="object", properties=dict(path=dict(type="string")), required=["path"])))
    for name, description in (("coding_read", "Liest eine Datei des Projekts."),
                              ("coding_list", "Listet einen Ordner des Projekts."),
                              ("coding_search", "Durchsucht das Projekt."))]


class Native:
    def __init__(self, base, control):
        self.base, self.control = base.rstrip("/"), control.rstrip("/")

    def request(self, path, body=None, control=False, timeout=900):
        request = urllib.request.Request((self.control if control else self.base) + "/" + path,
            data=json.dumps(body).encode() if body is not None else None, headers={"Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(request, timeout=timeout) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            raise RuntimeError(path + ": HTTP " + str(error.code) + " " + error.read(4096).decode("utf-8", "replace")) from error

    def idle(self):
        for item in self.request("v1/models")["data"]:
            if item.get("status", {}).get("value") in ("loaded", "sleeping", "loading"):
                slots = self.request("slots?model=" + urllib.parse.quote(item["id"], safe=""))
                if any(slot.get("is_processing") for slot in slots):
                    raise RuntimeError("Runtime is busy; the gate never runs during a user turn")

    def ensure(self, model):
        state = next(item for item in self.request("v1/models")["data"] if item["id"] == model)
        if state.get("status", {}).get("value") in ("loaded", "sleeping"):
            return
        self.request("models/load", dict(model=model), control=True, timeout=900)
        deadline = time.monotonic() + 900
        while time.monotonic() < deadline:
            state = next(item for item in self.request("v1/models")["data"] if item["id"] == model)
            if state.get("status", {}).get("value") in ("loaded", "sleeping"):
                return
            time.sleep(1)
        raise RuntimeError("Model did not load within 15 minutes")


def file_text(index, words=900):
    seed = hashlib.sha256(str(index).encode()).hexdigest()
    lines = [f"// Datei part{index:02d}.cs, Abschnitt {line}: Wert {seed[line % 64]}{line * 7 + index}" for line in range(words // 9)]
    return "\n".join(lines)


def history(turns):
    messages = [dict(role="system", content="Du bist ein Coding-Agent. Antworte auf Deutsch. " + "Regel: Belege jede Aussage. " * 120),
                dict(role="user", content="Lies alle Dateien part00.cs bis part%02d.cs und fasse ihre Werte zusammen." % (turns - 1))]
    for index in range(turns):
        call = dict(id=f"call-{index}", type="function", function=dict(name="coding_read", arguments=json.dumps(dict(path=f"part{index:02d}.cs"))))
        messages.append(dict(role="assistant", content="", reasoning_content=f"Als Nächstes lese ich part{index:02d}.cs.", tool_calls=[call]))
        messages.append(dict(role="tool", tool_call_id=call["id"], content=json.dumps(dict(path=f"part{index:02d}.cs", content=file_text(index)))))
    return messages


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", default="http://127.0.0.1:8081")
    parser.add_argument("--control", default="http://127.0.0.1:8082")
    parser.add_argument("--model", default=MODEL)
    parser.add_argument("--effort", default="xhigh")
    parser.add_argument("--off", default="off", help="The template's word for no reasoning (Qwen4: off)")
    parser.add_argument("--turns", type=int, default=40)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    native, rows, error = Native(args.base, args.control), [], None
    nonce = uuid.uuid4().hex
    key, other = "missum-kv-compaction-gate/" + nonce, "missum-kv-compaction-gate/" + nonce + "/other"

    def turn(scenario, session, messages, effort, tool_choice="auto", expected_prepare=None):
        preparation = native.request("sessions/prepare", dict(model=args.model, sessionKey=session), control=True)
        started = time.monotonic()
        body = dict(model=args.model, messages=messages, tools=TOOLS, tool_choice=tool_choice, stream=False,
                    cache_prompt=True, temperature=0, max_tokens=16,
                    chat_template_kwargs=dict(reasoning_effort=effort), reasoning_effort=effort)
        response = native.request("v1/chat/completions", body)
        saved = native.request("sessions/save", dict(model=args.model, sessionKey=session), control=True)
        usage = response.get("usage", {})
        row = dict(scenario=scenario, effort=effort, prepare=preparation.get("status"), save=saved.get("status"),
                   promptTokens=usage.get("prompt_tokens"), cachedTokens=usage.get("prompt_tokens_details", {}).get("cached_tokens"),
                   evaluatedTokens=(response.get("timings") or {}).get("prompt_n"),
                   promptSeconds=round(((response.get("timings") or {}).get("prompt_ms") or 0) / 1000, 2),
                   elapsedSeconds=round(time.monotonic() - started, 2))
        if expected_prepare and row["prepare"] != expected_prepare:
            row["failure"] = "expected preparation " + expected_prepare
        rows.append(row)
        print(json.dumps(row, ensure_ascii=False), flush=True)
        return row

    try:
        native.idle()
        native.ensure(args.model)
        native.idle()
        base = history(args.turns)
        prime = turn("prime", key, base, args.effort)
        resident = turn("residentSummary", key, base + [dict(role="user", content=SUMMARY)], args.effort, "none", "resident")
        turn("reprime", key, base, args.effort, expected_prepare="resident")
        archive = turn("archiveEffort", key, base + [dict(role="user", content=SUMMARY)], args.off, "none", "resident")
        rewritten = [dict(message) for message in base]
        call = dict(rewritten[4]["tool_calls"][0])
        call["function"] = dict(call["function"], arguments=json.dumps(dict(path="part00.cs", note="verdichtet")))
        rewritten[4] = dict(rewritten[4], tool_calls=[call])
        turn("reprime2", key, base, args.effort, expected_prepare="resident")
        rewrite = turn("historyRewrite", key, rewritten, args.effort, expected_prepare="resident")
        turn("otherSession", other, history(2), args.effort, expected_prepare="miss")
        returned = turn("returnToSession", key, rewritten + [dict(role="user", content="Weiter.")], args.effort,
                        expected_prepare="restored")
        checks = {
            "residentSummaryReusesHistory": (resident["cachedTokens"] or 0) >= 0.95 * prime["promptTokens"],
            "archiveEffortReprocessesHistory": (archive["cachedTokens"] or 0) < 0.05 * prime["promptTokens"],
            "historyRewriteLosesTheTail": (rewrite["cachedTokens"] or 0) < 0.5 * prime["promptTokens"],
            "returnRestoresSnapshot": returned["prepare"] == "restored" and (returned["cachedTokens"] or 0) >= 0.95 * rewrite["promptTokens"],
        }
        failures = [name for name, passed in checks.items() if not passed] + [row["scenario"] for row in rows if row.get("failure")]
        if failures:
            error = "Failed checks: " + ", ".join(failures)
    except Exception as exception:
        checks, error = {}, str(exception)
    finally:
        try:
            native.request("sessions/delete", dict(sessionKeys=[key, other], sessionIds=[]), control=True)
        except Exception:
            pass
    report = dict(passed=error is None, model=args.model, scenarios=rows, checks=checks, error=error)
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(dict(passed=report["passed"], checks=checks, error=error)))
    return 0 if error is None else 1


if __name__ == "__main__":
    raise SystemExit(main())
