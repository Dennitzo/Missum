# Claude Science skill v1

Claude Science selects `WorkflowProfile=claude-science-v1`. Other modes keep their
existing tool schemas, instructions and plan lifecycle. The skill is embedded in
the gateway assembly from `Skills/claude-science/`, without a skill installer or
a second planning tool. Its core and stage instructions load at run start;
verification/publication modules load only when needed. Focus messages append
only when the active stage, pending steps or an observed repeated failure changes.
Existing evaluated prompt prefixes are never rewritten during a run.
Retired forced-startup instructions are removed when an old Science context is
resumed. This targeted cleanup preserves conversation text and evidence; it does
not reset session caches or reintroduce an introductory model turn.

`coding.updatePlan` accepts `scienceStages` only in this profile. Each stage uses
the same ID as its ordinary plan step, plus question, strategy, dependencies,
checks, open questions, blockers and outcome (`open`, `clarified`, `refuted`).
No update is refused: everything usable is stored, omitted fields remain unchanged,
checks merge by ID, required checks cannot be weakened, and `notes` names what was
adjusted or is still missing (see `WORKING-STATE-CONTRACT.md`). Only the completion of
a stage has conditions: question, strategy and a settled outcome, completed
prerequisites, no open blocker and checked Lean files. While one is missing, the
reported stage stays in progress and is completed by the update that brings it.
A counterexample/refutation can be a valid result. An unresolved question remains
open, independent tasks may proceed. A completed stage keeps its question/strategy
until it is reopened; reopening sets dependent completed stages back to pending.

Methods are selected for the claim: sources, analytic checks, Lean, numerical
validation, plots or publication. There is no mandatory universal sequence.
Lean initialization, printed success strings, successful reads and failed commands
cannot satisfy a Lean/numeric check. Lean requires KernelAccepted, a passed axiom
audit and its checked source-file hash. The mathematical relevance of a theorem,
adequacy of physical assumptions and genuine independence of a calculation still
require scientific judgement; the gate does not certify these semantically.

New, unevaluated tool responses include host-owned evidence IDs and file bindings.
Successful delegated evidence is imported from the authorized subagent's actual
completion receipts, not from claims in its prose. It is noted in the parent's
working state; the parent's model itself only receives the subagent's report, never
its single tool steps. The parent confirms bound files before using these receipts. Explicit `paths` bind numerical scripts/data and the
publication; checked Lean sources and read sources bind automatically.

Before a stage closes, the host refreshes only its bound paths through ordinary
readonly client operations (one displayed line plus the actual whole-file SHA).
Before the final stage closes, all checked paths are refreshed. These operations
use durable deterministic proposal IDs and a checkpoint flag, survive restart,
do not require extra model turns, and never scan the project tree. File observations
persist independently of plan updates.
Subsequent uncertain file activity prevents a false final success. Source changes
after the final snapshot remain ordinary concurrent filesystem changes, not an
atomic workspace lock.

The structured state survives context compaction and continuation of the same
session. A fully settled Science plan remains in its historical checkpoint;
the next task gets empty plan lists while retaining findings and evidence, so
successive tasks cannot exhaust the bounded stage list. Normal Codex plans retain their run-local lifecycle. Entering the new
profile from an older session changes the policy/schema prefix once and therefore
may require a normal KV prefill. No shared project context or cache is introduced.

Run completion includes optional `scientificOutcome`. Open work adds a visible
partial-completion note to the ordinary assistant message; it does not force a
reasoning/retry loop. Publication.md remains the directly edited project document
with the existing numbering/TOC/layout, readable mathematical proofs, contextual
plots and `Literatur und Daten`. Used sources belong in the existing `inputs/` directory; do not create a separate sources folder. Missing
access or downloads must be reported, not invented.

Tests remain separate from `windows/build.ps1`. Live acceptance uses the existing
native tools, a real selected model and an isolated gateway data volume.
