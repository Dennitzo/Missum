"""Live gateway gate: a real coding run reaches rolling compaction without re-evaluating its history.

Run only while Missum has no active generation. Creates one fresh session and one run with a
bounded context window, answers its read-only client tools (coding.read/list/search) from a
temporary workspace, and stops the run after the first turn that follows the compaction.
Checks the measured native counters of every model turn:

  * the compaction summary reuses everything the turn before it evaluated (cached >= 90 % of that
    turn's input; new tool results since then are evaluated in any case),
  * it keeps the reasoning setting of the turns before it,
  * no lossy planner trim rewrote the history before the compaction,
  * no turn before the compaction re-evaluated its history (each reuses >= 90 % of the previous input).

Python standard library only. Importing this module sends no requests.
"""
import argparse
import json
import os
from pathlib import Path
import sys
import tempfile
import time
import urllib.parse
import uuid

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from verify_run_steering import Gateway  # noqa: E402
from verify_kv_compaction import MODEL, file_text  # noqa: E402

TRIM_NOTICE = "Ältere Chat- und Werkzeugdaten wurden verdichtet"


def tool_result(workspace, name, arguments):
    if name == "coding.read":
        relative = str(arguments.get("path", "")).replace("\\", "/").lstrip("./")
        path = workspace / relative
        if not path.is_file():
            return "failed", {"error": "Datei nicht gefunden: " + relative}
        text = path.read_text(encoding="utf-8")
        lines = text.count("\n") + 1
        return "completed", {"path": relative, "totalLines": lines, "contentFormat": "source", "startLine": 1,
                             "endLine": lines, "nextLine": None, "truncated": False, "hint": None, "content": text}
    if name == "coding.list":
        return "completed", {"path": ".", "entries": [{"path": item.name, "kind": "file", "length": item.stat().st_size}
                                                      for item in sorted(workspace.iterdir())]}
    if name == "coding.search":
        return "completed", {"query": arguments.get("query"), "matches": []}
    return "failed", {"error": "Dieses Werkzeug steht in diesem Test nicht zur Verfügung: " + name}


def evaluate(report):
    rows = report["metrics"]
    summary = next((index for index, row in enumerate(rows) if row["phase"] == "summarization"), None)
    checks = {"compactionReached": summary is not None}
    if summary is None or summary == 0:
        return checks
    before, row = rows[summary - 1], rows[summary]
    checks["summaryReusesPrefix"] = (row["cached"] or 0) >= 0.9 * (before["input"] or 1)
    checks["summaryKeepsReasoning"] = row["effort"] == before["effort"]
    checks["noTrimBeforeCompaction"] = not any(TRIM_NOTICE in (item.get("detail") or "") for item in report["context_events"])
    checks["noReevaluationBeforeCompaction"] = all(
        (rows[index]["cached"] or 0) >= 0.9 * (rows[index - 1]["input"] or 1) for index in range(1, summary))
    return checks


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", default="http://127.0.0.1:8080")
    parser.add_argument("--control", default="http://127.0.0.1:8082")
    parser.add_argument("--model", default=MODEL)
    parser.add_argument("--effort", default="xhigh")
    parser.add_argument("--context", type=int, default=131072)
    parser.add_argument("--files", type=int, default=70)
    parser.add_argument("--timeout", type=int, default=3600)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    started = time.monotonic()
    gateway = Gateway(args.base, started + args.timeout)
    workspace = Path(tempfile.mkdtemp(prefix="missum-compaction-probe-"))
    for index in range(args.files):
        (workspace / f"part{index:02d}.cs").write_text(file_text(index, words=2400), encoding="utf-8")
    session = "live-compaction-" + uuid.uuid4().hex
    task = (f"Lies mit coding.read nacheinander jede Datei part00.cs bis part{args.files - 1:02d}.cs vollständig, "
            "jeweils mit einem eigenen Aufruf und ohne eine Datei zu überspringen. Ändere nichts und starte keine Befehle. "
            "Erst wenn alle Dateien gelesen sind, antworte mit einer Tabelle des jeweils ersten Werts jeder Datei.")
    body = {"protocolVersion": "1.0", "mode": "coding", "sessionId": session,
            "messages": [{"role": "user", "content": [{"type": "text", "text": task}]}],
            "clientCapabilities": ["coding", "coding.evidence", "workspace"], "allowedServerTools": [],
            "preferredCodingModelId": args.model, "reasoningEffort": args.effort,
            "limits": {"maximumContextTokens": args.context, "timeoutSeconds": 0},
            "codingOptions": {"useWorkingState": True, "reasoningPolicy": "maximum", "workspacePath": str(workspace)}}
    report = {"model": args.model, "context": args.context, "sessionId": session, "metrics": [], "context_events": [],
              "tools": 0, "checks": {}, "error": None, "passed": False}
    run_id = None
    try:
        created = gateway.json("POST", "/v1/runs", body, {"Idempotency-Key": "compaction-" + session})
        run_id = report["runId"] = created["runId"]
        path = "/v1/runs/" + urllib.parse.quote(run_id, safe="")
        summarized = False
        for event in gateway.events(path + "/events"):
            data = event.get("data", {})
            if data.get("agentId"):
                continue
            kind = event["type"]
            if kind == "client_tool.proposed":
                status, result = tool_result(workspace, data["name"], data.get("arguments") or {})
                gateway.json("POST", path + "/client-tool-results", {"proposalId": data["proposalId"], "status": status,
                             "result": result, "errorCode": None if status == "completed" else "unavailable",
                             "message": None if status == "completed" else result["error"]})
                report["tools"] += 1
            elif kind == "context.changed":
                report["context_events"].append({key: data.get(key) for key in ("estimatedInputTokens", "wasCompacted", "detail", "contextLimit")})
            elif kind == "coding.metrics":
                metrics = data.get("metrics") or {}
                row = {"round": data.get("round"), "phase": data.get("phase"), "effort": data.get("reasoningEffort"),
                       "input": metrics.get("inputTokens"), "cached": metrics.get("cachedPromptTokens"),
                       "evaluated": metrics.get("promptEvaluatedTokens"), "promptMs": metrics.get("promptMilliseconds")}
                report["metrics"].append(row)
                print(json.dumps(row), flush=True)
                if summarized and row["phase"] != "summarization":
                    break  # The first turn on the compacted context is measured; the gate ends here.
                summarized = summarized or row["phase"] == "summarization"
            elif kind in ("run.completed", "run.failed", "run.cancelled"):
                report["terminal"] = kind
                break
        report["checks"] = evaluate(report)
    except Exception as exception:
        report["error"] = str(exception)
    finally:
        if run_id is not None and report.get("terminal") is None:
            try:
                gateway.json("POST", "/v1/runs/" + urllib.parse.quote(run_id, safe="") + "/cancel", cleanup=True)
            except Exception:
                pass
        if run_id is not None:
            time.sleep(5)
            try:  # The probe session's native snapshot is test data only.
                from verify_kv_compaction import Native
                Native("http://127.0.0.1:8081", args.control).request("sessions/delete",
                    dict(sessionIds=[session], sessionKeys=[]), control=True)
            except Exception as error:
                report["cleanupError"] = str(error)
    failed = [name for name, passed in report["checks"].items() if not passed]
    report["passed"] = report["error"] is None and bool(report["checks"]) and not failed
    report["elapsedSeconds"] = round(time.monotonic() - started, 1)
    report["workspace"] = str(workspace)
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"passed": report["passed"], "checks": report["checks"], "error": report["error"]}))
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
