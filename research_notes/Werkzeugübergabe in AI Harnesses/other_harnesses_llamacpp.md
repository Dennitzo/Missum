# Tool passing in other AI harnesses and its consequences for llama.cpp KV caching (as of Dec 2026)

## Gemini CLI: registration, ordering, filtering, caching, limits

### Takeaway
Gemini CLI discovers MCP tools when it starts. Each tool is registered under an unconditional `mcp_{server}_{tool}` name, and `includeTools`/`excludeTools` filter tools during discovery, before they are registered. Context caching is server-side (Gemini API implicit or explicit caching), where the cached content is a prompt prefix. It only works with API-key or Vertex authentication. No tool-count cap is documented for the CLI.

### Cited Findings
- `discoverMcpTools()` connects to each configured server, fetches tool definitions, sanitizes their schemas, and registers them in a global tool registry "with conflict resolution". Servers with no usable tools are disconnected. — [gemini-cli mcp-server.md](https://raw.githubusercontent.com/google-gemini/gemini-cli/main/docs/tools/mcp-server.md)
- MCP tools always get an FQN `mcp_{serverName}_{toolName}`. Invalid characters become `_`, and names over 63 chars are truncated with a middle `...`. The docs say both that "the last registered tool overwrites the previous one" and that conflicts are "resolved through automatic prefixing", which is inconsistent. — [same](https://raw.githubusercontent.com/google-gemini/gemini-cli/main/docs/tools/mcp-server.md)
- `includeTools` is an allowlist and `excludeTools` a denylist. Exclude wins when a tool is in both. With extensions, exclusions are unioned and inclusions intersected. Filtering happens at discovery, before registration. — [same](https://raw.githubusercontent.com/google-gemini/gemini-cli/main/docs/tools/mcp-server.md)
- The MCP doc does not cover tool ordering, maximum tool counts, `notifications/tools/list_changed` handling, or tool search/deferred loading. — [same](https://raw.githubusercontent.com/google-gemini/gemini-cli/main/docs/tools/mcp-server.md)
- Token caching: Gemini CLI "automatically optimizes API costs through token caching" with an API key (Gemini API or Vertex), reusing previous system instructions and context. It is not available to OAuth users because the Code Assist API does not support cached content creation. The page reportedly carries a banner saying Gemini CLI will be replaced by Antigravity CLI on "June 18th" (year not stated). — [geminicli.com token-caching](https://geminicli.com/docs/cli/token-caching/)
- Gemini API: implicit caching is enabled automatically on Gemini 2.5+ models, with no guaranteed savings. Explicit caches have a default TTL of 1 h, and cached content acts as a prompt prefix. — [Gemini API context caching](https://ai.google.dev/gemini-api/docs/caching?lang=rest)
- A forum post says Antigravity IDE (not Gemini CLI) enforces a hard limit of 100 tools per MCP server, and that Gemini CLI loads servers with more than 100 or more than 300 tools. This is a user report. — [discuss.ai.google.dev](https://discuss.ai.google.dev/t/critical-dx-issue-antigravity-ide-hardcoded-mcp-tool-limit-100-configuration-fragmentation-with-gemini-cli/143969)

### Inferences
- Gemini sends tools as native `functionDeclarations`. On the Gemini API, these form part of the cacheable prefix together with the system instruction. Because filtering is static (config at startup), the tool set stays stable for a session, which suits prefix caching. This is inferred from the design; I found no doc that states it.

### Gaps
- I found no documentation on whether Gemini CLI sorts tools deterministically, or whether tool declarations are part of the explicit `cachedContent` it creates. The source code would need checking.

## Cursor, Cline/Roo Code, Continue, OpenCode, Goose: native vs text tools and handling of many MCP tools

### Takeaway
The industry has largely moved from XML tool descriptions in the system prompt (old Cline/Roo) to native JSON-schema tool definitions. For large MCP sets, the trend is away from "send all schemas" toward hard caps (old Cursor: 40), static per-agent toggles (OpenCode, Gemini CLI), or deferred loading where only tool names sit in the prompt and schemas are looked up on demand (Cursor since Jan 2026, Goose `GOOSE_TOOL_DEFERRAL=lookup`, Anthropic tool search).

### Cited Findings
**Cursor**
- Older behaviour (2025 forum): a hard cap where Cursor "will only send the first 40 tools" to the agent. Staff told users to disable unneeded tools manually. — [forum: Tools limited to 40 total](https://forum.cursor.com/t/tools-limited-to-40-total/67976); [forum: about limitation](https://forum.cursor.com/t/about-limitation-of-the-number-of-mcp-tools/107844)
- "Dynamic context discovery" (blog, Jan 6, 2026):
  - Cursor syncs MCP tool descriptions to the local filesystem, one folder per server.
  - Only a small static context, including the tool names, stays in the prompt. The agent reads full descriptions with `rg`/`jq` when needed.
  - In an A/B test, runs that called an MCP tool used 46.9% fewer total agent tokens.
  - Cursor rejected a flat "tool search" index.
  - The post does not mention the 40-tool cap or prompt caching.
  — [cursor.com blog](https://cursor.com/blog/dynamic-context-discovery); [InfoQ](https://www.infoq.com/news/2026/01/cursor-dynamic-context-discovery)
- Whether the 40-tool cap still applies is unclear. A March 2026 forum user infers that it no longer matters, but that is not an official statement. — [forum 153432](https://forum.cursor.com/t/regarding-the-quantity-limit-of-mcp-tools/153432)
- Community workaround: MCP "hubs" or proxies (e.g. mcpproxy-go) that expose about 2 meta-tools in front of many servers. — [forum: Increase the MCP tool](https://forum.cursor.com/t/increase-the-mcp-tool/69194/2)

**Cline**
- Historically, tools were described in the system prompt and called with XML-style tags. — [Roo Code blog, Apr 2025](https://roo-code-website-3lbno5tr4-roo-code.vercel.app/blog/xml-tags-may-be-more-reliable-than-native-function-calling); [Cline system prompt blog](https://cline.bot/blog/system-prompt)
- Cline v3.35 (Oct 31, 2025):
  - Tools moved from the system prompt to native tool-calling APIs as JSON schemas.
  - Native mode is the default for Claude 4+, Gemini 2.5, Grok 4, Grok Code and GPT-5. Other models keep the XML text protocol.
  - The smaller system prompt reduces tokens by "approximately 15% per request".
  - The release notes do not mention MCP or caching.
  — [cline.bot v3.35](https://cline.bot/blog/cline-v3-35)
- MCP tools are exposed through a generic `use_mcp_tool` tool (a server/tool/arguments dispatcher). This is a de facto meta-tool pattern. — [Cline tools reference](https://docs.cline.bot/tools-reference/all-cline-tools)

**Roo Code**
- Roo Code's April 2025 blog argued that XML tags may be more reliable than native function calling. A later "native tool calling protocol" exists, according to DeepWiki, but I could not fetch it (HTTP 429). — [Roo blog](https://roo-code-website-3lbno5tr4-roo-code.vercel.app/blog/xml-tags-may-be-more-reliable-than-native-function-calling); [DeepWiki (unverified)](https://deepwiki.com/RooCodeInc/Roo-Code/6.2-native-tool-calling-protocol)

**OpenCode**
- MCP tools are registered with the server name as prefix (`servername_*`).
- `tools` in `opencode.json` takes glob patterns (`"my-mcp*": false`), and tools can be disabled globally and re-enabled per agent. The docs recommend this "if you have a large number of MCP servers".
- `enabled: false` turns off a whole server.
— [opencode.ai MCP docs](https://opencode.ai/docs/en/mcp-servers)

**Goose**
- Default: all tools from enabled extensions are loaded into context.
- Optional strategies: an LLM-based router (`GOOSE_ENABLE_ROUTER`) and a vector-based "Tool Router (preview)" that indexes tools.
— [Goose tool selection](https://block.github.io/goose/docs/guides/managing-tools/tool-router); [Goose tool router](https://block.github.io/goose/docs/guides/tool-router)
- `GOOSE_TOOL_DEFERRAL=lookup` (opt-in) lists MCP tool names in the system prompt and withholds schemas until needed. This is a secondary news source. — [forkast.news](https://forkast.news/goose-implements-deferred-mcp-tool-schema-loading/)
- A third-party article says Goose recommends fewer than 25 enabled tools. I could not verify this in the primary docs. — [parallel.ai](https://parallel.ai/articles/best-mcp-servers-for-goose)

**Other harnesses / general**
- GitHub Copilot CLI documents its own "tool search" feature to save context. — [GitHub docs](https://docs.github.com/en/copilot/concepts/agents/copilot-cli/tool-search)
- One practitioner reports that with small or quantized models, too many tools cause confusion (invented tool names) rather than context exhaustion. This is a blog opinion. — [dev.to](https://dev.to/deathsaber/too-many-mcp-tools-make-agents-worse-heres-how-i-fixed-it-44n2); [composio](https://composio.dev/content/mcp-with-opencode)

### Inferences
- Static toggles (OpenCode, Gemini CLI, Cursor's manual disabling) change the tool list, and so the rendered prompt prefix, only when configuration changes. Prefix caches therefore survive within a session.
- Deferred or name-only designs (Cursor, Goose lookup, Anthropic tool search) go further. The schemas the model reads later arrive as tool results or file reads, which are appended at the end, so the cached prefix is never invalidated.
- The Cline `use_mcp_tool` and MCP-hub patterns are effectively the "call_tool(name, args)" meta-tool approach.

### Gaps
- Continue.dev: I found no sources in this pass on how it passes tools (native vs system-prompt) or handles many MCP tools.
- None of the sources say whether toggling a tool mid-session rebuilds the prompt (e.g. Cline's per-tool auto-approve vs enable toggles). Cursor's current hard cap is unconfirmed.

## llama.cpp: template rendering of tools, prompt-cache invalidation, avoiding reprocessing

### Takeaway
With `--jinja`, llama-server renders the OpenAI `tools` array through the model's chat template. For Qwen3, and the Hermes-style handler used for Qwen 2.5, tools are rendered as JSON lines inside `<tools>…</tools>` in a system block at the very start of the prompt. llama.cpp reuses only the longest common token prefix, so any change to the tool set (add, remove, reorder, change a description) invalidates nearly the whole KV cache and forces full reprocessing.

### Cited Findings
- `--jinja` enables OpenAI-style function calling. Native handlers exist for Llama 3.x, Functionary, Hermes 2/3, Qwen 2.5 (mapped to the Hermes 2 Pro handler), Mistral Nemo, Firefunction, Command R7B, GPT-OSS, and DeepSeek R1 (work in progress). Unrecognized templates fall back to "Generic", which "may consume more tokens".
- `parallel_tool_calls` is off by default.
- The docs warn that extreme KV quantization (e.g. `-ctk q4_0`) degrades tool calling.
- The function-calling doc says nothing about prompt caching.
— [llama.cpp function-calling.md](https://github.com/ggml-org/llama.cpp/blob/master/docs/function-calling.md)
- Qwen3 chat template:
  - When `tools` is set, the template emits a system turn at the start of the prompt. It contains the user's system content (if any), then `# Tools`, each tool as `tojson` on its own line inside `<tools></tools>`, and instructions to answer with `<tool_call>{"name":…, "arguments":…}</tool_call>`.
  - Tool results become a `user` turn wrapped in `<tool_response>`.
  - Assistant turns after the last user query keep `<think>` content.
  — [Qwen3-8B tokenizer_config.json](https://huggingface.co/Qwen/Qwen3-8B/raw/main/tokenizer_config.json)
- `cache_prompt` is on by default, and the slot reuses the common prefix. With identical prompts, only the last token is re-evaluated. With no match, the slot's KV cache is fully cleared. A change after a shared system prompt reuses the shared tokens and processes only the rest. — [llama.cpp discussion #13606](https://github.com/ggml-org/llama.cpp/discussions/13606)
- Slot selection:
  - The server picks a slot by prompt similarity. `-sps` defaults to 0.5, meaning at least 50% of the prompt must match. `-sps 0.0` disables automatic selection, and `id_slot` pins a slot.
  - The author notes `-sps` "doesn't always behave predictably". Users report LRU-style eviction when clients outnumber slots.
  — [#13606](https://github.com/ggml-org/llama.cpp/discussions/13606)
- `--cache-reuse N` means "min chunk size to attempt reusing from the cache via KV shifting". The default is 0 (disabled) and the env var is `LLAMA_ARG_CACHE_REUSE`. It lets cached chunks behind a divergence be shifted into place instead of recomputed. The source for this is an older code commit. — [llama.cpp commit mirror](https://cdn04132025.gitlink.org.cn/replica/llama.cpp/commit/c7181bd294757dd80a7904e3dd0fea2d0be914e7)
- A report shows `--cache-reuse 128` not working on Qwen3-Next (hybrid). Logs say "cache_reuse is not supported by this context". — [issue #18497](https://github.com/ggml-org/llama.cpp/issues/18497); [search summary of issues](https://github.com/ggml-org/llama.cpp/issues/21383)
- Current server options (README, master):
  - `--cache-ram N` is a host-RAM prompt cache, default 8192 MiB.
  - `--cache-disk PATH` is an experimental disk prompt cache.
  - `--cache-idle-slots` saves idle slots to the prompt cache.
  - `--kv-unified` is a shared KV buffer.
  - `--ctx-checkpoints N` sets context checkpoints per slot (default 32), and `--checkpoint-min-step` (default 8192 tokens) sets their spacing.
  - `--swa-full` enables a full-size SWA cache.
  - The README excerpt I received did not include the `cache_prompt` or `--cache-reuse` text.
  — [llama.cpp server README](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md)
- Blog (Nov 10, 2026):
  - llama.cpp reuses state only for the unchanged start of the rendered prompt. Changes to system instructions, tool declarations, template output, or serialization of earlier messages force reprocessing from the earliest difference. Appending a tool result at the end does not break the prefix.
  - Other causes it names: lost or reassigned slots, and invalid recurrent/hybrid checkpoints (issue #24055; PR #25592 still open at the time).
  - Advice: diff rendered prompts or token IDs between turns, keep tool declarations stable, and put changing content late. `--cache-ram` and `--cache-idle-slots` do not fix a changed prefix.
  — [vincentschmalbach.com](https://www.vincentschmalbach.com/why-llamacpp-reprocesses-the-whole-prompt-after-every-tool-call-and-how-to-keep-the-kv-cache-warm/) (secondary source)
- SWA models (Gemma) need `--swa-full` for some reuse techniques once the context exceeds the sliding window. — [#13606](https://github.com/ggml-org/llama.cpp/discussions/13606)

### Inferences
- With Qwen/Hermes-style templates, the tool block sits right after the system text and before every conversation turn. Adding one MCP tool mid-session therefore costs a full re-prefill of the whole conversation.
- `--cache-reuse` could in principle shift the unchanged turns that follow, but it is off by default and unsupported on hybrid/recurrent models such as Qwen3-Next. KV shifting with RoPE re-rotation may also slightly change outputs. I have not measured this.
- Practical local strategies, in order of cache-friendliness:
  1. A stable, deterministically sorted superset of tools, fixed per session. Enable or disable tools via harness-side rejection instead of removing them from `tools`.
  2. A small fixed set of meta-tools, e.g. `search_tools(query)` plus `call_tool(name, args)` (as Cline's `use_mcp_tool` or MCP hubs do). Specific schemas are returned as tool results at the end of the prompt, which is append-only and cache-safe.
  3. Name-only lists in the system prompt with lazy schema lookup (Cursor/Goose style).
  4. Tool RAG that changes the tool list per turn. This is the worst for llama.cpp caching unless retrieval happens only once per session.
- A cost of meta-tools on local models: native grammar-constrained `<tool_call>` parsing then validates only the `call_tool` wrapper. The inner `args` schema is not enforced by the template or grammar, so smaller models may produce more argument errors.

### Gaps
- I found no official llama.cpp docs or maintainer statement specifically on "tools changing causes full reprocessing". The evidence is mechanical (prefix matching plus template position) and comes from a secondary blog.
- I could not verify the current `--cache-reuse` text and semantics in the README on master.

## Research on tool retrieval, dynamic loading and meta-tools

### Takeaway
Retrieval or deferral of tools consistently cuts prompt tokens and often improves selection accuracy once there are dozens of tools. Anthropic says accuracy degrades past about 30–50 tools. The costs are an extra search step (latency) and the risk that retrieval misses the right tool.

### Cited Findings
- Anthropic Tool Search Tool:
  - Tools are marked `defer_loading`, and Claude searches a catalog of names and descriptions, typically loading 3–5 tools.
  - It typically cuts tool-definition tokens by more than 85%.
  - Selection accuracy "degrades significantly" past 30–50 tools.
  - It is best when definitions exceed about 10K tokens or there are 10+ tools, because the search step adds latency.
  - For the MCP connector, deferral is set per server via `mcp_toolset.default_config`.
  — [Claude docs: tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool); [Anthropic engineering: advanced tool use](https://anthropic.com/engineering/advanced-tool-use)
- VentureBeat reports MCP-eval accuracy rising from 49% to 74% (Opus 4) and from 79.5% to 88.1% (Opus 4.5) with tool search. These are secondary figures. — [VentureBeat](https://venturebeat.com/orchestration/claude-code-just-got-updated-with-one-of-the-most-requested-user-features)
- RAG-MCP (arXiv 2505.03275, May 2025): semantic retrieval of relevant MCPs before the LLM call. It cut prompt tokens by more than 50% and more than tripled selection accuracy (43.13% vs 13.62% baseline) in an MCP stress test. — [arXiv 2505.03275](https://arxiv.org/abs/2505.03275)
- MCP-Zero (arXiv 2506.01056, later titled "Active Tool Discovery for Autonomous LLM Agents"): the LLM itself requests tools when it needs them. It selected correctly from about 3,000 candidates (248.1k tokens) and reduced tokens by 98% on APIBank. — [arXiv 2506.01056](https://arxiv.org/abs/2506.01056)
- The GitHub MCP server alone needs more than 4,600 tokens of tool definitions. — [arXiv 2506.01056 v2 html](https://arxiv.org/html/2506.01056v2)
- Red Hat calls "Tool RAG" the next step for scalable agents. — [Red Hat Next](https://next.redhat.com/2025/11/26/tool-rag-the-next-breakthrough-in-scalable-ai-agents/)

### Inferences
- For local llama.cpp, the MCP-Zero and Anthropic "agent asks for tools" pattern fits better than the RAG-MCP "pre-filter tools per query" pattern. The first appends discovered schemas at the end of the prompt. The second rewrites the tools block at the start of the prompt every turn and destroys the KV prefix.

### Gaps
- I did not fetch Gorilla, ToolLLM retrievers, or the ETOM benchmark (arXiv 2510.19423) in this pass. I found no published numbers on accuracy versus context for meta-tool dispatch on small local models (e.g. Qwen3 8–30B).
