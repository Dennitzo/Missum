# Native Windows model runtime

Missum runs `llama-server.exe` directly on Windows for General, Coding, vision and
embedding requests, reading existing Unsloth model files in place.
The gateway and other Missum services continue to run in Docker; the gateway connects
to Windows through `http://host.docker.internal:8081`.

The native settings card **AI-Modellordner** accepts local folders and Windows
UNC shares such as `\\server\share\Huggingface`. The Hugging Face cache parent
or its `hub` folder can both be selected: discovery uses the actual `hub` folder
when it contains `models--…` repositories, preserving relative model IDs and
skipping unrelated `datasets`/`xet` caches. Models are read in place; presets,
templates, logs and KV files remain in the local native runtime directory.
Changing physical model files/locations still changes their cache fingerprint;
existing conversations remain authoritative when a disposable KV file is no
longer compatible. Incomplete split GGUF files and multi-token prediction
companions are not offered as chat models: a companion is recognised from its
tensor layout and attached to its target model instead of being listed alone.

The native control port exposes read-only `GET /runtime` with `modelRoot` (the
selected folder) and `discoveryRoot` (the effective GGUF hub). These values are
captured at supervisor startup, so querying the active path does not scan the
NAS. A missing/unreachable folder reports a path/access error rather than
silently switching to a different local model cache. First startup permits up
to 120 seconds for UNC discovery (30 seconds for local storage), returning as
soon as the endpoint is ready; this does not limit a model inference run.
GGUF files on a UNC share advertise `missum-model-storage:network`. Their actual
model load has no fixed wall-clock deadline: a large transfer still responds to
an explicit stop of the owning native runtime and reports native allocation/file errors. Local model
loads have no fixed wall-clock deadline either: the supervisor watches its Windows job accounting (page
faults of the memory-mapped GGUF and read bytes) and gives up only after 10 minutes without load progress,
so a large model on a slow HDD may take as long as reading it needs. Without job accounting (non-Windows)
the former 280-second local ceiling applies. The gateway keeps no own limit for these managed loads.

## Speculative decoding with a prediction companion

A multi-token prediction companion (files such as `mtp-<model>-Q8_0.gguf`) is
detected from its tensor layout, not from arithmetic on its header counters.
A block that carries `blk.N.nextn.*` weights including `nextn.eh_proj.weight`
is a prediction head; the block indices without any prediction weight are the
base layers. This matters because real exports disagree: the companion of
`Qwen3.8-Flash-Next` declares the full target depth plus one (`block_count` 49
for a 48 layer model), other exports declare only their own single layer, and a
target whose head was split out declares `nextn_predict_layers` not at all. A
measured head is therefore never rejected by a declared number, and a file that
only declares a prediction layer without carrying the projection tensor is
never treated as a predictor.

Pairing stays strict: same architecture, same Hugging Face scope, and equal
embedding width and vocabulary size whenever both files declare them. The
companion may carry no base layer, the full base stack, or the base stack minus
its prediction layer. A companion is found in the snapshot itself, in an `MTP`
subfolder, in a quantization folder such as `UD-Q4_K_XL`, and in a flat
repository layout without a `snapshots` level. Among several matching variants
the exact model family wins over a generic one, and inside the same specificity
the smallest file wins so the draft costs as little GPU memory as possible;
the remaining variants stay available as ordered alternatives.

Before the first load the supervisor asks the installed `llama-server` once
(`--help`) whether it advertises `--spec-type`, `--spec-draft-model` and
`--spec-draft-n-max`. Only then does a preset request speculation; a router
without those switches simply loads the model without a draft. The companion's
file size is counted into the memory admission, and if that is exactly what
does not fit, the draft is dropped instead of spilling the main model. On a load
error the next candidate is tried, and only afterwards does the existing fallback
without speculation apply, keeping the previous placement behaviour and the
requested context limit untouched. Every decision is recorded in
`gpu-placement.jsonl` as `mtp-applied`, `mtp-avoided`, `mtp-skipped-memory`,
`mtp-fallback`, `mtp-unsupported` or `mtp-disabled`.

Two tokens are speculated per turn by default. `MISSUM_MTP_DRAFT_TOKENS` raises
that value (1 to 64) and `MISSUM_MTP_DISABLED=1` turns speculation off entirely;
both are read per preset write. The session cache fingerprint includes the
effective draft configuration. Switching drafts keeps the model's context limit.

Speculation is always on for every model the catalog found a head or draft for
(embedded MTP head, external MTP head, DSpark or DFlash draft), independent of
model names; there is no per-model switch. An older `mtp-switch.json` in the
state directory is ignored.

For CUDA MoE models, the managed load path selects larger prefill batches and
can combine MTP with exact prompt matches for speculative decoding. With a
vision projector, the logical batch stays within the physical microbatch.
If host RAM can hold the weights and the model exceeds the available VRAM,
Missum can budget llama.cpp's GPU expert cache alongside its normal layer
fitting. Qwen's file-backed PLE table does not count against that VRAM estimate.
`moe-performance-loaded` records the selected budget in `gpu-placement.jsonl`;
llama.cpp reports the actual allocation and hit rate at log verbosity 4.
A failed optimized load retries the original placement with the same context
and MTP companion before considering a draft fallback.

GPU placement is negotiated through the supervisor on port 8082 (router port
plus one), advertised with the `missum-gpu-policy:single-preferred-v1` catalog tag.
Before loading an unloaded model, Missum reads current physical GPU free memory.
Weights (all GGUF shards and any projector, without lookup tables that llama.cpp
keeps in host memory, such as Qwen4's lazy PLE) plus the configured VRAM reserve
must fit before attempting physical GPU0 for the main agent. CUDA device indices are
mapped using PCI bus order, independently of physical NVIDIA indices.

Before a main model is loaded, a pre-check decides its placement from the
configured context limit. `llama-fit-params` (shipped next to `llama-server`)
projects weights, KV cache and compute buffers for exactly that context, batch
and cache type on GPU0 without allocating anything. The projector file, 512 MiB
for the process' CUDA context and, for MTP models, a second context of the same
window are added. When this plus the reserve fits GPU0, the main agent loads on
GPU0 and an equal GPU1 holds its subagent replica; otherwise the model loads
across all GPUs at once instead of failing on GPU0 first. The decision is
recorded as `placement-precheck` with the projected and free bytes. Without
`llama-fit-params` the allocation trial below decides as before.

`POST /placement/plan` (`{"model": "<id>", "contextLength": <n|null>}`) answers the
same question without loading anything: `placement` (`single-gpu`, `multi-gpu`,
`not-applicable`, `unknown`), `subagentExpected`, `requiredBytes` and the free
bytes per GPU. While a model is resident, the free memory measured before the
last main-model load stands in for the current one, because Missum unloads its
models before loading another. Projections are cached per load policy.

The plan also names `maxSingleGpuContext`: the largest window (1024-token steps)
at which one instance plus the reserve fits the smaller of GPU0 and GPU1, so the
other GPU holds a second instance too (`contextCapped` when the model maximum
fits). Projections at the model maximum and at 4096 tokens bracket it, and the
Illinois variant of regula falsi closes in, since KV, an MTP draft and attention
compute grow slightly faster than linearly. The growth per token near the answer
(`bytesPerToken` with `contextBytesPerToken`, `draftBytesPerToken`,
`computeBytesPerToken`), the part that does not grow (`fixedBytes`) and the free
bytes (`capacityBytes`, `capacityGpu`) let the Model Hub scale the result to
other quantizations of the model. Results are kept in `context-capacity.json`.
This is display information only; loading decides as described above. The
gateway exposes the plan as `POST /v1/models/placement`; the Model Hub shows the
value in its "Max. Kontext" column.

The single-GPU trial uses the full training context, all GPU layers, one device
and no automatic CPU offloading. llama itself validates the KV/cache/compute
allocation. A confirmed allocation failure allows exactly one retry using the
existing multi-GPU fitting policy after the failed child has exited. Other
errors are not disguised as VRAM failures. No running model's placement is
changed by catalog refresh. Decisions and failures are recorded in
`%USERPROFILE%/.missum/native-runtime/gpu-placement.jsonl`.

GPUs bridged into one linked WDDM adapter (NVLink/SLI) all report the same free
memory through NVML and CUDA, that of one of them, whatever the others hold.
There, the free memory of each GPU comes only from Windows' `GPU Adapter Memory`
counter of its own physical node. The PCI bus shows which node belongs to which
GPU, or else the first single-GPU load; until then every GPU is charged with the
fullest node.

Subagents use a separate router preset `<exact-native-model-id>@subagent` and
one native slot on physical GPU1. The main agent keeps its GPU0 model and slot.
The replica uses the same GGUF files, template, cache types and actual loaded
context as its parent. Before loading the replica the supervisor checks the actual
parent placement, other resident models, measured free memory and the replica
allocation estimate. GGUF attention intervals distinguish recurrent layers
from full-attention KV allocations. With a multi-GPU parent, insufficient GPU1 VRAM
or a failed secondary allocation there is no replica, without a model-name
blacklist. A secondary allocation never retries across both GPUs, and no other
model is ever placed next to the main model on GPU1.
After the main model has loaded, the supervisor loads the replica in the background, so a
subagent finds it ready and the main agent's first answer does not wait for it. The response of
`/models/load` keeps the main model's `success`/`reused` fields and includes a `subagent`
object with admission and load status. The replica stays resident while its main model is
selected; the gateway does not unload it after a delegation, and selecting another model unloads
both. A blocked or failed secondary load leaves the main model available. A native secondary
allocation failure is retained until an actual main-model load; ordinary insufficient free VRAM
is checked again when the next subagent starts. A main model that is loaded again with the same
context (its agent has drawn an image on GPU0) returns beside its replica; with another context
or on both GPUs the replica goes first and comes back with it. An already resident replica with a
different actual context is rejected without changing its placement, context or cache. Model
refresh alone loads nothing.

A subagent is a session of its own with its own KV cache, not a branch of the main
conversation. `POST /agents/status` (`{"model": "<id>"}`) names the instance it would use:

| `executionMode` | When | `instanceId`, `gpuIndex` |
| --- | --- | --- |
| `parallel` | the replica is resident on GPU1 with its context and free reserve (also while its main model is away for an image), or fits there (`resident` is false) | `<id>@subagent`, 1 |
| `sequential` | the main model is loaded and there is no room for a replica; `reason` says why (for example `subagent.primary_uses_multiple_gpus`) | `<id>`, 0 |
| `unavailable` | neither the main model nor its replica is loaded (`subagent.primary_not_loaded`) | null |

`allowed` is true only for `parallel`. This call loads nothing; `/agents/prepare` waits for the
replica and loads it when it is missing.
In sequential mode the gateway runs the subagent's turns while the main agent waits; the
main session is saved before the subagent takes the slot and restored afterwards.

`POST /agents/prepare` takes `model`, `childSessionCacheKey`, `childSessionId`,
`parentSessionId` and optionally `prefixKey` with `prefixRequest`, the body of the child's
first inference. `instanceId` names the instance whose turn the caller holds, `contextLength` the
context it asked `/agents/status` with; if the child belongs on the other instance by now, only the
current status is returned and no slot is touched. It answers with the status fields plus `cacheStatus` and `cachedTokens`.
A child with a snapshot continues from it. If that exists only on the other instance of the
model (same fingerprint apart from the placement), it moves here. A new child starts from
the prefix it shares with all children of its kind (system prompt, tools, project context):
the supervisor renders the request with different task texts, evaluates the common tokens
once, keeps them as a snapshot under `prefixKey` and copies that for every further child.
Hybrid, recurrent and SWA caches cannot be cut back, so the base must be an exact token prefix
of the child's prompt. If it is not, for example because a message before the task holds an
agent ID, it is replaced by the tokens both really share. Prefixes below 1,024 tokens are
skipped. `prefixStatus` (`created`, `reused`, `skipped`, `unavailable`) and `prefixTokens`
report the outcome; any failure only means a cold first prompt. Prefix snapshots are evicted
like all others.

`POST /sessions/discard` (`{"model", "sessionKey"}`) ends a finished child: its slot
ownership and its snapshots on both instances go without a save. It leaves no tombstone and
can be repeated.

Each instance has its own lock in the supervisor. Preparing, saving, prefilling, releasing or
discarding a session holds only the lock of its instance, so a long prefill on GPU1 does not
delay the main agent, and a `/models/load` for the model that is already loaded returns
meanwhile. Loading, unloading, `/sessions/delete`, `/sessions/reset-epoch` and changed presets
need both instances. They take both locks in one step and hold none while they wait. While the
weights of the replica are read, only its own lock stays held; a main model that returns beside its
replica needs only the main lock. A stop saves the main session first and cancels a subagent
preparation that is still running.

`POST /images/plan` (`{"model", "instance"}`) names the GPU of the next images and the language
model instances that make room for them (`unload`): always the own instance of the agent that
orders them, given as `instance` for a subagent. The other agent keeps working. `POST
/images/generate` draws there, waits until the memory of the drawing program is free again, and
loads the replica again if it had to go.

Run the real replica gate only after selecting a model on GPU0 with no active
gateway/native generation:

```powershell
python workers/coding/verify_dual_gpu_subagents.py --model '<exact-native-model-id>' --report artifacts/dual-gpu-native.json
```

It requires equal loaded context, physical GPU0/GPU1 placement, a second child that
reuses the first one's prefix, measured cached tokens in both requests, both native
slots observed processing concurrently, and discarded child sessions afterwards.

The gateway offers `subagent.spawn` and `subagent.wait` in every main session of a client
that supports subagents. A child gets its task, workspace, model and reasoning setting, but not
the parent's conversation, and a fixed tool list for its access (`read`, `read+run`, `edit`).
Without `access` it is `edit`: the child works like the parent. In plan mode it is always `read`.
Children cannot start subagents. The GPU1 slot belongs to one child at a time. In parallel mode
the parent continues its own work; in sequential mode it waits. Either way it incorporates work
the child carried out without repeating it, and weighs the findings of a review before applying them.

Child checkpoints and events survive gateway restarts. Original proposal IDs
route local operations through the parent's ordinary client executor; reads may
use absolute system paths and file writes stay within the inherited workspace.
Native child tabs reuse the chat renderer and remain scoped to their parent
session. Closing a tab preserves its transcript and its reopening entry above
sources in the output overlay.

The opt-in `SubagentLiveTests` gate submits a real public run, executes actual
file tools, requires direct result reuse and checks native cache counters from
the first child inference. Set `MISSUM_SUBAGENT_LIVE=1`,
`MISSUM_AI_LIVE_GENERAL_MODEL=<exact-native-model-id>`,
`MISSUM_AI_SERVER_URL=http://127.0.0.1:8080` and
`MISSUM_SUBAGENT_EVIDENCE_DIRECTORY=<absolute-evidence-directory>`, then run:

```powershell
dotnet test tests/Missum.Tests/Missum.Tests.csproj -p:Platform=x64 --filter FullyQualifiedName~SubagentLiveTests
```

The gate writes `native-subagent-live-input.json`. Supply its absolute path as
`MISSUM_SMOKE_SUBAGENT_INPUT` for `windows/build.ps1` or `windows/smoke.ps1` to
render the real transcript in native controls and preserve its screenshots.
Unset `MISSUM_SUBAGENT_LIVE` before the ordinary full release regression suite.

`ClaudeScienceSubagentLiveTests` exercises automatic delegation through the real
Science coordinator, local SearXNG, Python sandbox, numerical figure and PDF.
Use the same model/server/evidence variables with `MISSUM_SCIENCE_SUBAGENT_LIVE=1`
and filter `FullyQualifiedName~ClaudeScienceSubagentLiveTests`. Its caller deadline
is configurable through `MISSUM_SCIENCE_SUBAGENT_TIMEOUT_MINUTES`; it does not
introduce a research-run deadline. The gate requires measured cache reuse in the
first child inference, concurrent GPU0/GPU1 processing, successful scientific
deliverables and direct reuse without parent repetition. Its native fixture
preserves the Science publication and simulation tabs alongside the child tab.

Multi-GPU loads use an explicit `layer` split by default. Layers and their KV
cache reside on their respective GPUs; single-token decoding traverses those
layers sequentially, so both GPUs need not show equal utilization at the same
instant. Utilization alone does not establish token-generation performance.

`MISSUM_NATIVE_MULTI_GPU_SPLIT` (`layer`, `row`, `tensor`) is an optional manual
override, resolved only before an actual multi-GPU model load. The loaded split,
context configuration, cache formats, fitting and GPU-layer settings remain
fixed through catalog refresh, model reuse and session snapshot save/restore.
Changing the environment takes effect on the next model load and changes the
cache fingerprint; it cannot relabel an active model's KV snapshot. Placement
events include these resolved settings without conversation text.

There is no application-wide context ceiling. New loads use the individual
GGUF training maximum, subject to actual native fitting or an explicit measured
load policy. The gateway displays and budgets with the resident process's
reported `n_ctx`; Science compaction uses that same window. A resident model
keeps its already resolved context and cache identity until it is unloaded,
so a catalog refresh or UI history paging cannot expand or invalidate its KV
slot. Session snapshots from different physical context configurations remain
separate and are never restored under an incompatible fingerprint.

Experimental `tensor` mode requires
`MISSUM_NATIVE_MULTI_GPU_CONTEXT_LIMIT`, an explicit integer token maximum from
4096 to 2147483647 chosen after measuring available VRAM and output correctness.
The effective context is the smaller of that explicit limit and the GGUF's
training maximum. Missing or invalid limits produce a configuration error before
the multi-GPU load. Tensor mode uses `fit = off`, all GPU layers and an explicit
context; unsupported llama automatic fitting is never used, and Missum does not
invent a smaller context on allocation failure. Current installed native builds
must support the model architecture and the configured `q8_0` KV cache; verify
the executable rather than assuming support from a split-mode flag. Single-GPU
trials and embedding cache/context settings remain unchanged. Historical split
measurements from other executables do not establish current tensor behavior.

A separately benchmarked configuration can be stored locally in
`<state-directory>/model-load-policy.json` (schema version 1, `profiles` array).
This optional file is shared by repository and portable launches using the same
native state directory; it is not a machine-wide environment setting and is not
created automatically. Each profile must specify `architecture: deepseek4`,
`split: layer` or `split: tensor`, `context: model-maximum` and
`cacheK/cacheV: q8_0`. Tensor profiles also require `allReduce: none`; layer
profiles leave that field unset. Exact `modelFiles` identities include every shard and the
projector; `runtimeFiles` identities include the executable and DLLs. Each file
identity is `[absolute resolved path, bytes, modification time in nanoseconds]`.
`gpuIdentities` contains exactly two PCI-ordered objects with `pciBusId`, `uuid`,
`name` and `memoryTotalMiB`; `gpuPciBusIds` repeats their ordered PCI addresses.
The catalog helpers `model_file_identity`, `runtime_file_identity` and
`gpu_profile_inventory` produce these values.

Optional profile parameters are `mmprojDevice` (`CUDA0`/`CUDA1`), `batchSize` and
`ubatchSize` (1–8192, microbatch no larger than batch). They are frozen with the
load policy and included in profiled snapshot compatibility. Profiles always use
the complete GGUF context maximum, `fit = off` and all GPU layers. Their exactly
two validated GPUs are selected explicitly as `CUDA0,CUDA1` in PCI order, with
`tensor-split = 1,1`, matching the measured equal allocation instead of selecting
a free-memory-dependent ratio. Both settings are frozen in the profile's cache
identity. Unprofiled and manual split settings retain automatic allocation.
Profiles do not
require the manual context-limit environment variable. Model aliases with the
same weights/projector can match; different models, changed files and replaced
GPUs cannot inherit the tuning. Missing, malformed or stale profiles retain the
normal placement policy and record a concise diagnostic.

The supervisor sets `GGML_CUDA_ALLREDUCE=none` only in its native child process
environment and only for an exact matching local profile. An explicit human
AllReduce or CUDA-graphs override is preserved. An incompatible AllReduce value
or any CUDA-graphs-disable override skips the automatic tensor profile; CUDA
graphs otherwise keep their native default. Adding a tensor profile after startup
may require a supervisor restart to apply its process-wide collective setting.
Layer profiles do not alter collective settings and can match on the next model
load without a process-environment restart. Existing human AllReduce/graphs
overrides remain unchanged for layer profiles. Changing a loaded profile's batch
or projector configuration takes effect only on the next load and changes its
cache identity; ordinary layer loads without a profile retain their legacy cache
identity. Profile selection remains a local, measured choice, not a claim that a
split mode is faster on every model or machine.
An explicit `MISSUM_NATIVE_MULTI_GPU_SPLIT` overrides automatic profile choice.

A confirmed tensor allocation failure or explicit unsupported tensor-mode error
allows one layer retry with the same full context, projector placement and batch
configuration. Other errors are not retried. If full-context layer allocation
also fails, loading fails visibly instead of cutting the context or retrying
indefinitely. The existing default layer/single-GPU cache identity is preserved.

Missum starts the shared native runtime when connecting to its local gateway or
refreshing the local model catalog. The portable package includes the launcher
and scanner in `Assets/NativeRuntime`, so this does not require a repository
checkout. `windows/start-ai-stack.ps1` also starts the same runtime from the
server user's fixed `%USERPROFILE%/.cache/huggingface` cache (models reside in
`hub`). The native supervisor
uses Missum's own managed CPython interpreter and an official llama.cpp server.
The runtimes are installed when needed; model files remain in the
Hugging Face cache and are neither converted nor moved.

Reasoning uses each model's own template and selected effort, without a Missum
language instruction or assistant-prefilled heading. Visible answers remain
subject to the user's requested language. Qwen and unknown templates are used
unchanged from the GGUF. For supported DeepSeek templates, an external template
copy preserves each historical turn's stored reasoning across thinking-level
changes; the generation prompt and model files are unchanged. Template identity
is part of the native session fingerprint, so a previously localized template
cannot restore an incompatible KV snapshot.

```powershell
.\windows\manage-coding-llama.ps1 -Action Start
.\windows\manage-coding-llama.ps1 -Action Status
.\windows\manage-coding-llama.ps1 -Action Stop
# Another existing model directory or binary:
.\windows\manage-coding-llama.ps1 -Action Start -ModelRoot D:\Models -BinaryPath D:\Llama\llama-server.exe
```

Start is idempotent and rejects a port occupied by an unrelated process. Stop
checks the saved supervisor PID, process start time, and command line. A Windows
Job Object binds only this supervisor's server and router children to its
lifetime. Other applications and their installations are not stopped or
reconfigured. Processes are launched hidden.

The scanner refreshes `%USERPROFILE%/.missum/native-runtime/models.ini` every ten seconds
and reloads the router (`v1/models?reload=1`) only when the file changed. A reload re-reads
every preset's GGUF, about 3 s for 45 models on a USB hard disk, and parallel reloads queue.
This user-profile path remains the same when launching Missum from a normal Windows
process or an MSIX application. A Windows restart ends the native processes;
opening Missum starts them again. No scheduled task or Windows service is installed.
Refreshing the Coding dropdown calls `/v1/models/coding`; the gateway reads the native
router's `v1/models` and forces a reload at most every five minutes, never in its 5 s status
probe. After a change of the AI model folder the app restarts the runtime on the new folder
and then the gateway container once, so it drops the old folder's model list. Stable path-derived IDs distinguish
quantizations and snapshots. Unloaded models load when their role is requested. The
router keeps at most one model resident. Idle sleep is explicitly disabled
(`--sleep-idle-seconds -1`, also inherited by every child preset). The installed
Unsloth build crashed with `0xC0000005` in `llama.dll` during a sleep/wake reload
triggered by native input-token counting on 2026-09-12. The manager continues to
unload models on actual model/workload switches; an idle model otherwise retains
its allocation. Changes to this process argument take effect at the next managed
runtime restart.
General and Coding share text-model IDs. Dedicated vision presets attach the
matching projector from the same snapshot; dedicated embedding presets use the
GGUF pooling metadata. Model switches remain within this single native runtime.

Only GGUF models with valid metadata are included. Tokenizer-only GGUFs, ASR,
adapters, standalone projectors, and incomplete split sets are excluded.
Unsloth's metadata-only first shard is supported when all tensor shards
exist. Safetensors are not converted or offered as llama.cpp models. Discovery
validates metadata and shard presence; llama.cpp validates tensor contents when
loading. All model accesses are reads.

Text and vision presets start from the GGUF training context maximum; native
memory fitting may reduce the allocated context to fit available GPU memory.
The loaded model's `/props` reports the actual allocation. Embedding presets
use their GGUF context maximum. Supported thinking models use the highest effort
declared by their chat template and no fixed reasoning-token cap. The runtime uses one
slot, Jinja native tool calling, prompt caching and streamed prefill progress.
Automatic GPU fitting reserves
2,048 MiB per GPU for existing workers. `-FitTargetMiB` and `-GpuLayers` adjust
these settings when starting the native supervisor. Large models may require CPU
offloading; model availability does not imply they fit in the available RAM or
generate quickly. Model load errors and the five-minute load limit are explicit.

The Coding loop emits a heartbeat and applies a 20-minute model-turn limit.
Prefill counts, text, tool selection, execution, and failures are distinct events.
No fixed random seed is sent. Complete native tool payloads are validated before
execution. Logs and ownership metadata are in `%USERPROFILE%/.missum/native-runtime`.
Ownership checks use the saved process start time and exact script/state
arguments, allowing repository and portable launchers to reuse the same process.
The app launches PowerShell without redirected output pipes, because the
long-lived supervisor can inherit those pipe handles. It passes a fresh
`-ErrorFile` path for each start; a failed launch writes the original exception
message there and exits with code 1. Normal CLI output remains available.

Coding runs default to 96 model rounds and 96 tool calls. The gateway environment
variables `MISSUM_AI_CODING_MAXIMUM_MODEL_ROUNDS` (2–120) and
`MISSUM_AI_CODING_MAXIMUM_TOOL_CALLS` (1–120) configure those budgets. Independent
reads can share one model round, while tool execution remains sequential.
The last eight rounds warn the model to finish; the last round reserves a
tool-free summary of findings, changes, validation and unfinished work. Reaching
the budget records `agent.run_limit` with that summary instead of claiming the
task was completed. Already emitted tool calls are processed before checking the
next model-round budget. The run duration includes client-tool resume periods.
Every five seconds, a bounded deadline check queues overdue unanswered client
proposals or waiting runs for the same single processor to end with `run.timeout`.
Terminal runs ignore stale queue entries, so a repeated result cannot restart a
completed task or repeat its file changes.

Validation:

Native Coding and General sessions also keep optional KV snapshots under
`%USERPROFILE%/.missum/native-runtime/session-cache`. The gateway prepares a
session before inference and checkpoints a completed response; switching to a
different session or an auxiliary General request first saves the outgoing slot.
Model unload and graceful supervisor shutdown also checkpoint tracked slots.
After a restart, llama.cpp restores the compatible snapshot and compares the
actual prompt prefix before reusing tokens. The database conversation remains
authoritative when a snapshot is missing or incompatible.

Snapshots use hashed model/session keys and model-file, native-binary, template,
and GPU-configuration fingerprints.
A snapshot may move between a model's two instances: only the physical placement
may differ, while every model, binary, template and KV geometry component must match.
The copy has its own filename, so later snapshots of one instance cannot replace the other's.

The evaluation of a shared subagent prefix streams native prompt progress. It may run for
up to two hours while tokens advance; until the first batch has advanced it may stay silent
for 30 minutes, afterwards several times the slowest batch and at least five minutes. The
exact saved token vector must match the prefix: the native preparation samples one terminal
token but evaluates zero generated tokens into the saved KV state. Closing the caller
connection also closes the native inference stream. A failed preparation drains and empties
the slot, whose previous session was saved before, and the child starts with a cold prompt.

Stop and follow-up prompts: the DeepSeek chat template is rewritten so historical
assistant turns replay by their stored `reasoning_content`, not by the current
thinking flag. Switching the reasoning level between two runs of one session
(`none` -> `on`) therefore keeps the whole native KV prefix; only the generation
prompt changes. An interrupted save waits up to 90 s for llama to leave its
current prompt batch (`INTERRUPTED_SAVE_IDLE_SECONDS`), because large models take
tens of seconds per 2048-token batch and the slot cannot serve the follow-up earlier. Cache storage is bounded to 64 GiB with a
4 GiB free-space reserve; the oldest inactive snapshots may be evicted. Cache
failures are recorded in `session-cache/events.jsonl` and fall back to normal
prompt processing without failing the user request. Snapshotting does not load
additional models, create extra inference slots, or shorten the conversation.

General continuation restores the native transcript only when the client's
visible history still exactly matches the preceding request and its published
answer. Edited, removed, compacted or differently scoped history falls back to
the current client transcript. Model selection does not erase conversation
content, but KV tensors are never shared between different models. Returning to
a compatible model can restore that model's own snapshot.

The required cache regression matrix is:

| Scenario | Deterministic regression | Native evidence |
| --- | --- | --- |
| Successive prompts, reasoning and tools | `CodingSessionContextTests`, `GeneralSessionContextTests`, `ModelRuntimeClientTests` | `full`: `follow-up` |
| General/Coding and workspace/session isolation | `SessionCacheIdentityTests`, `test_session_cache.py` | `full`: `return-to-session` |
| Model A to B to A | `GeneralSessionContextTests`, `test_session_cache.py` | `full --other-model`: B is content replay; returning to A must report cached tokens |
| App reconnect, persisted history | `GeneralSessionContextTests`, `test_session_cache.py` | `full`: `new-client` (native process remains alive) |
| Native runtime restart | `test_session_cache.py` | `seed-restart`, actual supervised restart, `verify-restart` |
| Cache failure, incompatible model/template, disk limit, cancellation | `test_session_cache.py`, `ModelRuntimeClientTests` | Failed scenarios make the gate exit nonzero |
| Measured reuse versus requested cache or restored file | `SessionCacheIdentityTests`, `CodingModelRuntimeTests` | Every reuse assertion reads native `usage.prompt_tokens_details.cached_tokens` |

`verify_session_cache.py` produces a JSON report and exits nonzero for missing
measurements or insufficient reuse. A snapshot restore alone is not accepted as
proof. Its native test does not validate the UI or gateway; tab-state and full
conversation-path regressions must also pass. Run the test while no Missum generation
is active. `--other-model` intentionally changes model residency.

```powershell
python workers/coding/verify_session_cache.py --model '<native-id>' --other-model '<other-native-id>' --report artifacts/cache-native.json
python workers/coding/verify_session_cache.py --model '<native-id>' --stage seed-restart --state artifacts/cache-restart-state.json --report artifacts/cache-seed.json
# Restart Missum's native runtime with the normal supervised launcher, then:
python workers/coding/verify_session_cache.py --model '<native-id>' --stage verify-restart --state artifacts/cache-restart-state.json --report artifacts/cache-restart.json
python workers/coding/verify_reasoning_language.py --model '<Qwen-native-id>' --report artifacts/reasoning-language.json
```

The native probe uses an English code prompt with a German visible-answer
request, verifies exact historical reasoning-prefix replay, and requires
measured reuse of the previous generated tail. It makes no assertion about the
language of the model's reasoning.

```powershell
python -m unittest discover -s workers/coding -p 'test_*.py' -v
powershell -NoProfile -File workers/coding/test_launcher.ps1
python workers/coding/catalog.py --model-root C:\Users\AMD\.cache\huggingface\hub --list-models
dotnet test tests/Missum.Ai.Server.Tests/Missum.Ai.Server.Tests.csproj --filter CodingModelRuntimeTests
```

The exact prefix snapshots were first accepted with native `b11146`, commit
`7fe450e19`. An earlier inspected SM75/CUDA13 build was Unsloth
`b10840-mix-d5c17a0`, commit `58670d128`. Model architecture, quantization and
snapshot semantics must be checked against the chosen installed binary.
See the [llama.cpp server protocol](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md).
