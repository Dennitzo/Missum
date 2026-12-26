# Build and operations scripts

## Missum client

The standard client build restores dependencies, builds the Release configuration,
and publishes a win-x64 single-file package. Test and smoke scripts run separately.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\build.ps1
```

Run tests with `windows/test.ps1`, `windows/test-agent-context.ps1`, or
`windows/smoke.ps1`. The build script has no test calls or test options.
Publishing creates the manifest and verifies the SHA-256 hash of `Missum Labs.exe`.

A single UI smoke runs with `windows/smoke-part.ps1 -Scenario <name>` (or `-Variable NAME=value`; without either,
the whole UI smoke). It starts the Debug build (`-Build` builds it first) in an isolated instance under
`%TEMP%\Missum-Smoke`, leaves the running Missum, its data and the AI stack untouched, copies reports and previews
to `artifacts/validation/smoke-part/<name>` and exits with 1 on failure. The scenarios are listed in
`skills/selbstverbesserung/referenzen/smokes.md`.

Full portable tool validation uses an existing published `Missum Labs.exe`
verified against its manifest and SHA-256 hash. It runs the native contract
checks and the live gateway, media, speech, document, Coding, and Claude Science
suites in sequence. The media suite lists real Windows windows, captures a
desktop screenshot, and records a short screen clip.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\test-portable-tools.ps1 `
  -Configuration Release `
  -PortableExecutable ".\artifacts\portable\win-x64\Missum Labs.exe"
```

Prerequisites include a healthy Missum AI stack at `http://127.0.0.1:8080`, a
reachable native model runtime, Docker Desktop for the real worker paths, and
downloaded DeepSeek profiles for General, Coding, and Vision that support tools.
General and Coding must advertise the explicit `none` level in model status.
Validation applies this level to each model run. Vision media calls have no
reasoning parameter, so the script verifies them against the selected DeepSeek
Vision profile. Missing DeepSeek identity, a different reasoning level, or
incomplete model status causes the preflight to fail.

The script selects installed DeepSeek profiles by default. To target a specific
installation and a different gateway, pass their model IDs and server URL.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\windows\test-portable-tools.ps1 `
  -Configuration Release `
  -PortableExecutable ".\artifacts\portable\win-x64\Missum Labs.exe" `
  -ServerUrl 'http://127.0.0.1:8080' `
  -DeepSeekModelId 'coding/DeepSeek-...~revision' `
  -DeepSeekVisionModelId 'vision/DeepSeek-...~revision'
```

Run the separate test and smoke scripts in sequence for full validation. Live
validation can take longer because it runs local inference, image and speech
generation, and Deep Research. Run it with exclusive access to the model runtime
and without a concurrent build.

Each run writes evidence to `artifacts\validation\portable-tools\<UTC-timestamp>`
by default. `summary.json` records the portable executable path and SHA-256 hash,
DeepSeek model IDs, `reasoningEffort: none`, the coverage matrix for all built-in
actions, and each suite's status. Each suite also produces a console log and TRX
file. Tool evidence goes in the same run directory. A failed preflight still
writes `summary.json`. Use `-EvidenceDirectory` to choose a directory under
`artifacts`.

## Native models and Docker gateway

General, Coding, Vision, and Embedding run on Windows using Unsloth's
`llama-server.exe` from `unslothai/llama.cpp` (upstream llama.cpp plus Unsloth's
model support, published as prebuilt releases) that Missum manages. The runtime
reads GGUF files directly from the local Hugging Face cache. Docker runs the
Missum gateway and the speech, media, and research workers. The gateway connects
to the native model runtime at `http://host.docker.internal:8081`. The Missum
client connects to the gateway on port 8080.

The installer carries no llama.cpp build. During installation it downloads the
newest Unsloth build that fits the PC (`manage-llama-server.ps1 -Action Setup`),
checks the GPUs and pins it, so Missum starts without a further download. Without a
pinned build, the portable `Missum Labs.exe` checks the latest Unsloth release
when it starts a native runtime that is not already running. It reads the release's `llama-prebuilt-manifest.json`, picks the Windows
build for this PC's GPUs and driver (for example `cuda13-older` for sm_75 to
sm_89 with a CUDA 13 driver), and verifies the SHA-256 digests published by GitHub.
Completed installations remain in separate version directories. If GitHub is
temporarily unavailable, Missum uses the last fully verified version. A running
model instance stays active during an update, and the new version takes effect
the next time the runtime starts. The executable includes the required support
files and can start from outside the repository and after a Windows restart.
Opening Settings loads the model catalogs and reuses any running server.

Images and videos are drawn on Windows as well: `manage-image-runtime.ps1` installs a pinned
stable-diffusion.cpp build (length and SHA-256 checked). The installer runs it for the
component "Bild- und Videogenerierung"; otherwise the native supervisor runs it as soon as a complete
Text-to-Image or Text-to-Video model from the Model Hub is installed. The supervisor starts one `sd-server.exe`
per order (it draws everything of the order with one load of the model), so such a model occupies a GPU only while it
draws. The media service turns a drawn video into an MP4 file and joins several into one film. Videos need an NVIDIA GPU
of the Turing generation or newer, because only their attention in whole numbers (`--attn-type int8`) stays exact with
many frames at a high resolution.

The first time Missum needs the model catalog, it installs an embedded CPython
runtime from python.org and verifies its SHA-256 hash. Initial setup needs an
internet connection. The installed runtime can then operate offline. GGUF
models remain in their existing directories, including models from Unsloth
repositories.

Run the following commands from the repository directory. Docker Desktop is
required, and builds require the .NET SDK version used by Missum. Missum
provides the model catalog's Python interpreter and manages llama.cpp.

| Setting | Default |
|---|---|
| Native model directory | `%USERPROFILE%\.cache\huggingface\hub` |
| Native server executable | `<assistant-data-directory>\NativeRuntime\llama.cpp\versions\<tag>-<variant>\llama-server.exe` (e.g. `b13019-mix-d3b4684-cuda13-older`) |
| Image and video program | `%LOCALAPPDATA%\Missum\NativeRuntime\stable-diffusion.cpp\versions\<release>\sd-server.exe` |
| Python for the model catalog | `%LOCALAPPDATA%\Missum\NativeRuntime\Python\versions\3.14.10\python.exe` |
| Native process data and logs | `%USERPROFILE%\.missum\native-runtime` |
| Stack data (`DataRoot`) | `%PROGRAMDATA%\Missum-AI-Stack` |
| Speech models (`ModelRoot`) | `<DataRoot>\Models` |
| Compose environment | `<DataRoot>\stack.env` |

Use `ASSISTANT_LLAMA_INSTALL_ROOT` to choose a different managed installation
directory. `ASSISTANT_NATIVE_BINARY_PATH` is an explicit administrator override
that bypasses the automatic GitHub update.

To update the server used by Missum, open Settings: the card **Unsloth llama.cpp**
(below Memory) shows whether the pinned build is the newest Unsloth release. **Update now**
installs the newest build, checks the GPUs, pins it, restarts the runtime and checks it; if
the new build fails, the previous one is pinned and started again. It waits while an AI job
is running. To update from a terminal instead, run the following command.

```powershell
.\windows\update-llama-server.ps1
```

The script installs the latest Unsloth Windows x64 build for this PC (`-Variant`
selects another build such as `cuda13-portable`, `cuda12-older` or `vulkan`;
`-ReleaseTag` an older release). It checks CUDA devices and briefly starts the
Missum model router on a separate local port. After a successful check, the desktop app and
the stack startup script use the new version the next time the runtime starts.
The running runtime and previous installations remain available.
Use `-ProbeModelRoot` to choose the model directory for the check and
`-ProbePort` to select a different free port pair.

Missum uses Unsloth's prebuilt llama.cpp releases (`unslothai/llama.cpp`);
self-built llama.cpp binaries are not supported.

The production stack uses `%USERPROFILE%\.cache\huggingface\hub` by default.
`-NativeModelRoot` names another Hugging Face cache (the folder or its `hub`
subdirectory, e.g. on another drive); it is saved in `stack.env` and used from
then on while the folder exists. In stack scripts, `-ModelRoot` still
refers to the separate worker models. A directly launched native manager
accepts `-ModelRoot` for isolated checks. The app starts it with the AI model
folder of its settings.

The native manager retains the name `manage-coding-llama.ps1` for compatibility
and manages all four model roles. The **General AI Model** (`General AI Modell`)
and **Coding AI Model** (`Coding AI Modell`) dropdowns let users select text
models independently. Vision requires a matching `mmproj` GGUF. The catalog
detects Embedding models as a distinct role. Missum derives native context
windows from GGUF metadata and adjusts them to the available GPU memory.

## Migrate existing models

`migrate-local-models-to-unsloth.ps1` imports existing files listed in the
[model manifest](../deploy/missum-ai/models.manifest.json) into the Hugging Face
model cache. The script retains its historical name for compatibility. The source
must follow the manifest layout `<publisher>\<repository>\<file>`. Source and
destination must be on the same Windows drive. The script rejects symbolic
links and other reparse points.

First, generate the full validation plan. This step leaves the model files in
place.

```powershell
.\windows\migrate-local-models-to-unsloth.ps1 -SourceRoot 'C:\AI\Modelle'
```

The script checks file sizes, SHA-256 hashes, and NTFS file identities. By
default, it writes `artifacts\coding-validation\model-migration.json`.
Unknown files, mismatched hashes, or existing destination files cause validation
to stop before the first move. Close any process holding source files open
before applying the migration.

Apply the validated migration with the following command.

```powershell
.\windows\migrate-local-models-to-unsloth.ps1 -SourceRoot 'C:\AI\Modelle' -Apply
```

Use `-DestinationRoot`, `-ManifestPath`, and `-ReportPath` to override the
corresponding defaults. The migration moves files within the drive without
downloading them again or overwriting existing files. The resulting layout is
`models--<publisher>--<repository>\snapshots\<revision>\<file>`. `refs\main`
contains the exact revision with no trailing newline. If an error occurs, the
script attempts to move any migrated files back to their original paths and
records the outcome in the report.

## Download models

For a new installation, the general download script fetches pinned GGUFs and
separate worker models and verifies their integrity. Optionally downloading the
worker models requires a standalone Python installation with `venv` and `pip` on
the `PATH`. Missum uses its own embedded Python runtime for model operation.

```powershell
.\windows\download-ai-models.ps1
```

Use `-SkipWorkerModels` to download only native GGUFs or `-SkipLlmModels` to
download only worker models. Native downloads use the Hugging Face snapshot
layout. Incomplete downloads stay in the staging directory. The script
publishes the snapshot reference after verifying all associated files, including
shards and projectors. It verifies and reuses existing files.

Qwen3-Coder-Next Q8_0 is a separate optional download with four shards totaling
about 79 GiB.

```powershell
.\windows\download-qwen3-coder-next-q8.ps1 -PlanOnly
.\windows\download-qwen3-coder-next-q8.ps1
```

`-PlanOnly` shows paths, sizes, and checksums without changing the filesystem.
Refresh the model list in Missum Settings after downloading. Upstream publisher
names in the manifest and cache identify the source of the GGUF files.

## Build, start, and stop the stack

The server build runs the server tests and validates the Compose configuration
before building the Docker images.

```powershell
.\windows\build-ai-stack.ps1
```

The build leaves running containers alone. Deployment checks local models,
prepares stack data and firewall rules, then builds and starts the stack by
default.

```powershell
.\windows\deploy-ai-stack.ps1
```

The firewall rule requires an elevated PowerShell session. `-SkipBuild` and
`-SkipStart` skip the corresponding steps. The integrity check verifies pinned
files already present, and historical alternatives in the manifest are optional.
Complete native models for General, Vision, and Embedding and the worker
resources are required. When the destination database is absent,
`-LegacyDatabasePath` imports an existing SQLite database and saves a backup
under `<DataRoot>\migration-backups`.

Use the following commands during normal operation.

```powershell
.\windows\start-ai-stack.ps1
.\windows\manage-coding-llama.ps1 -Action Status
.\windows\smoke-ai-stack.ps1
.\windows\smoke-ai-stack.ps1 -IncludeInference
.\windows\stop-ai-stack.ps1
```

Start launches the native model manager and Docker services. Stop shuts down the
Compose services and the native process managed by Missum. The status command
checks the manager and local model catalog. The smoke test checks the gateway,
model roles, Coding catalog, and published Docker ports. `-IncludeInference`
also runs a General test prompt.

The native manager also runs independently with `-Action Start`,
`-Action Status`, or `-Action Stop`. Use `-BinaryPath` and `-PythonPath` to
select custom installations. To change runtime paths, stop the managed process
and start it again.

`update-ai-stack.ps1` rebuilds the images with server tests and then starts
the stack. `-Pull` refreshes the base images. An already running native manager
continues with its existing configuration.

## Other active scripts

| Script | Purpose |
|---|---|
| `remove-obsolete-artifacts.ps1` | Remove reproducible old build artifacts and previous model test outputs while retaining diagnostic traces. |
| `remove-legacy-ai-server-autostart.ps1` | Remove startup registration for the former Windows server app. |
| `remove-legacy-ai-server-installation.ps1` | Clean up the migrated server installation while preserving active Docker data and the migration backup. |
| `common.ps1` | Provide shared path, cache, Compose, and .NET functions. |

See [Missum-AI-SERVER.md](../Missum-AI-SERVER.md) for gateway, tool, and protocol
details.
