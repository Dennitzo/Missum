# Claude Code / Anthropic API: how tools reach the model (prompt caching, large tool sets, deferred loading)

Research date: 2026-12-20. Sources are the current Anthropic docs (platform.claude.com, code.claude.com), Anthropic engineering/blog posts, and GitHub issues on anthropics/claude-code. Where behavior changed by version, the version is noted.

## 1. Messages API: where tool definitions sit in the cached prefix, and what invalidates the cache

### Takeaway
The cached prefix is strictly `tools` -> `system` -> `messages`. Tools come first, so any edit to the `tools` array (name, description, schema, order, adding or removing a tool) invalidates the whole cache. `tool_choice`, `disable_parallel_tool_use` and images invalidate only the messages level. Deferred tools (`defer_loading: true`) are the exception: they are not rendered into the prefix.

### Cited Findings
- "Prompt caching covers the full prefix: `tools`, `system`, and `messages` (in that order), up to and including the block designated with `cache_control`." Each level builds on the one before it, and "Changes at each level invalidate that level and all subsequent levels." — [Prompt caching](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)
- Invalidation table on the prompt caching page:
  - tool definitions (names, descriptions, parameters) invalidate tools, system and messages.
  - Web search, citations and speed (fast mode) toggles invalidate system and messages, because "Enabling/disabling web search modifies the system prompt".
  - `tool_choice` and adding or removing images invalidate messages only.
  - Thinking parameters always invalidate messages, and on some models the tools and system levels too.
  — [Prompt caching](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)
- The tool-specific table adds: "Changing `disable_parallel_tool_use` — Messages cache". It also advises: "If you need to vary `tool_choice` mid-conversation, consider placing cache breakpoints before the variation point." — [Tool use with prompt caching](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-use-with-prompt-caching)
- Breakpoint mechanics:
  - Up to 4 `cache_control` breakpoints are allowed. Automatic caching uses one of the 4 slots.
  - The lookback checks at most 20 positions per breakpoint. A run of consecutive `tool_use` or `tool_result` blocks counts as one position.
  - Default TTL is 5 min, refreshed on each use. A 1h TTL is available via `"ttl": "1h"`, and longer-TTL entries must come before shorter ones.
  - Minimum cacheable length is 512 tokens on Opus 5.5, Sonnet 5.5 and Haiku 5.5, and 1,024 to 4,096 tokens on older models. A shorter prompt is silently not cached.
  — [Prompt caching](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)
- To cache all tool definitions, put `cache_control` on the last tool. For `mcp_toolset`, "place the breakpoint on the `mcp_toolset` entry itself and the API applies it to the final expanded tool". — [Tool use with prompt caching](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-use-with-prompt-caching)
- On models with preserved thinking (Opus 5.5, Sonnet 5.5, Haiku 5.5, Fable/Mythos 5.x), editing tools, the system prompt or an earlier message does more than miss the cache. It invalidates later thinking blocks and can return a **400** prefix-check error. The documented remedy is to "change tools or instructions by appending a message". — [Tool use with prompt caching](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-use-with-prompt-caching); [Change tools or instructions](https://platform.claude.com/docs/en/build-with-claude/preserved-thinking/change-tools-or-instructions)
- Server tool results such as web search or code execution get an automatic 5-minute cache breakpoint inside the agentic loop. This happens only when the request already has at least one `cache_control`. — [Tool use with prompt caching](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-use-with-prompt-caching)

### Inferences
- A harness that adds or removes entries in `tools` mid-conversation always pays a full cache rewrite. On newer models with preserved thinking it can also hit a hard 400. Since 2026, "keep `tools` byte-identical for the whole conversation" is a correctness rule, not only a cost optimization.
- Tool order must be deterministic. Non-deterministic ordering is one of the cache breaks Anthropic reports in Claude Code itself (see section 5).

### Gaps
- The docs do not say whether the `tools` level is hashed per tool or as one block. Behavior is described only as an exact prefix match.

## 2. Tool Search tool, `defer_loading`, `tool_reference`: what the model sees and why the prefix stays stable

### Takeaway
You send every tool definition on every request. Tools marked `defer_loading: true` are kept out of the rendered prefix. Claude sees only the search tool and any non-deferred tools. It calls a server-side search (regex or BM25), and the results come back as `tool_reference` blocks that the API expands inline into full definitions in the message history. The prefix is untouched, so the cache hits. Since late 2026, the API can also add or remove tools mid-conversation through `tool_addition` / `tool_removal` blocks in `role: "system"` messages, which also keeps the prefix cached.

### Cited Findings
- Feature status and history:
  - Introduced Nov 24, 2025 as beta (header `advanced-tool-use-2025-11-20`), together with Programmatic Tool Calling and Tool Use Examples. — [Advanced tool use (Anthropic Engineering)](https://www.anthropic.com/engineering/advanced-tool-use)
  - Now **stable** on the Claude API, Bedrock (InvokeModel only, not Converse), Google Cloud, Foundry and Claude Platform on AWS, for Claude 4.5 and later models. Not available in Managed Agents. — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- Two variants: `tool_search_tool_regex_20251119` (Claude writes Python `re.search` patterns, case-insensitive, max 200 chars) and `tool_search_tool_bm25_20251119` (natural-language query, max 500 chars). Both search tool names, descriptions, argument names and argument descriptions. — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- How it works:
  - "Initially, Claude's context contains only the tool search tool and any non-deferred tools."
  - The search returns `tool_reference` blocks, 5 by default; Claude can set `limit` from 1 to 10,000.
  - "The API automatically expands these references into full tool definitions."
  — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- "`defer_loading` controls what enters the context window, not what you send in the request." Every full definition is sent on every request, because the API needs them to run the search and to expand references. — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- Cache mechanism:
  - "Internally, the API excludes deferred tools from the system-prompt prefix. When Claude discovers a deferred tool through tool search, the API appends a `tool_reference` block inline in the conversation, then expands it into the full tool definition." — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
  - "The prefix is untouched, so prompt caching is preserved." — [Tool use with prompt caching](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-use-with-prompt-caching)
  - "Tool Search Tool doesn't break prompt caching because deferred tools are excluded from the initial prompt entirely." — [Advanced tool use](https://www.anthropic.com/engineering/advanced-tool-use)
- Constraints:
  - At least one tool must be non-deferred; otherwise the API returns 400 ("All tools cannot be deferred").
  - Never defer the search tool itself.
  - A deferred tool cannot carry `cache_control` (400). Put the breakpoint on a non-deferred tool.
  - Maximum 10,000 deferred tools per request.
  - Discovered tools stay usable in later turns, because "The API expands `tool_reference` blocks throughout the conversation history".
  - Tool search is not metered separately. Expanded definitions count as normal input tokens.
  — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- Custom client-side search: your own tool can return a standard `tool_result` whose content is `[{"type":"tool_reference","tool_name":"..."}]`. It is expanded the same way, for example for embedding-based retrieval. — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- Guidance:
  - Use tool search at 10 or more tools, more than 10k tokens of definitions, or 200+ MCP tools.
  - Keep the "3–5 most frequently used tools non-deferred".
  - Namespace names (`github_`, `slack_`).
  - Add a system-prompt line naming the tool categories that can be searched.
  - Claude's tool-selection accuracy "degrades once you exceed 30–50 available tools".
  — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- Numbers:
  - A 5-server MCP setup uses about 55K tokens of definitions; tool search typically cuts this by more than 85% (about 77K down to 8.7K in the example). — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool); [Advanced tool use](https://www.anthropic.com/engineering/advanced-tool-use)
  - MCP-eval accuracy with tool search: Opus 4 went from 49% to 74%, Opus 4.5 from 79.5% to 88.1%. — [Advanced tool use](https://www.anthropic.com/engineering/advanced-tool-use)
- MCP connector: set `defer_loading` on the `mcp_toolset`'s `default_config` or per tool in `configs`, not on individual definitions. — [Tool search tool](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-search-tool)
- Strict mode: the grammar is built from the full tool list, so deferred loading does not force a grammar recompile. — [Tool use with prompt caching](https://platform.claude.com/docs/en/agents-and-tools/tool-use/tool-use-with-prompt-caching)
- **Mid-conversation tool changes (beta, late 2026):**
  - Mechanism: put `tool_addition` / `tool_removal` blocks in a `role: "system"` message. The tool is either a reference (`tool_reference`, `mcp_tool_reference`, `mcp_toolset_reference`) or a full `tool_definition` by value.
  - Beta headers: `inline-tools-2026-09-15` (preferred) or `mid-conversation-tool-changes-2026-07-01`.
  - Effect on the cache: "Editing the `tools` array invalidates the prompt cache for the entire conversation". With changes by reference, "earlier turns stay byte-identical and the cache still hits". With definitions by value, "only the appended message is processed as new input". The exception is a `tools` array with no non-deferred tool, where the first tool defined by value costs one full cache miss.
  - Limits: 10,000 deferred tools, 10,000 tools defined after the first user message, 4 MB of definitions.
  - Supported models: Opus 5.5, Opus 5, Sonnet 5.5, Haiku 5.5, Fable/Mythos 5.x, Opus 4.8.
  — [Mid-conversation system messages and tool changes](https://platform.claude.com/docs/en/build-with-claude/mid-conversation-system-messages)
- Rule for deferred tools: "A tool with `defer_loading: true` stays out of Claude's context and the prefix check until a message or tool search result refers to it. Until then, adding, updating, or removing it isn't a change. Afterward it is. Turning `defer_loading` on or off counts as changing `tools`, too." On platforms without inline-tools: "Add the tool to the end of `tools` with `defer_loading: true`, which isn't a change, then offer it by name." Connecting an MCP server late: define its `mcp_toolset` in a `tool_addition`. — [Change tools or instructions](https://platform.claude.com/docs/en/build-with-claude/preserved-thinking/change-tools-or-instructions)
- Disabling tools for one turn: "set `tool_choice: {"type": "none"}`, and keep `tools` as it was." — [Change tools or instructions](https://platform.claude.com/docs/en/build-with-claude/preserved-thinking/change-tools-or-instructions)

### Inferences
- The API itself does not tell the model the names of deferred tools; it sees only the search tool. Name-level awareness (as in Claude Code, section 3) is a harness choice, made by injecting names into a message or by the search tool's description.
- For a non-Anthropic harness, the cache-safe design follows from these sources:
  - fixed core tool set in the prefix;
  - everything else deferred or appended as messages;
  - search results that put schemas inline in history, never in the prefix.

### Gaps
- Not documented: exactly where in the rendered context the expanded `tool_reference` definitions appear (inline at the result position, according to the docs), and whether they are re-rendered on every turn from `tools`.

## 3. Claude Code with many MCP tools: tool search, `ENABLE_TOOL_SEARCH`, thresholds, mid-session connect/disconnect

### Takeaway
In current Claude Code, MCP tool search is **on by default**. All MCP tools are deferred, and only tool names plus server instructions load at session start. Claude Code keeps the tool list of the conversation's first request fixed for the whole conversation. A server that connects later contributes deferred definitions and is announced by name in a message, so connecting or disconnecting servers does not break the cache. With tool search off, adding definitions or deliberately removing them invalidates the cache. `ENABLE_TOOL_SEARCH=auto[:N]` restores the older percentage-threshold behavior (default 10% of the context window).

### Cited Findings
- "Only tool names and server instructions load at session start, so adding more MCP servers has minimal impact on your context window. Claude Code doesn't impose a fixed per-server tool cap". — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- `ENABLE_TOOL_SEARCH` values:
  - unset or `true`: all MCP tools deferred.
  - `auto`: tools load upfront while their definitions total under 10% of the context window; at 10% or more, tool search turns on and stays on.
  - `auto:N`: a custom percentage from 0 to 100.
  - `false`: all tools loaded upfront.
  — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- The tool is named `ToolSearch` and can be denied via `permissions.deny: ["ToolSearch"]`, which loads MCP tools upfront. — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Model support: tool search runs on Opus 4, Sonnet 4, Haiku 4.5 and later. On Google Agent Platform it needs Opus 4.5, Sonnet 4.5, Haiku 4.5 or later. Older models load tools upfront, and `ENABLE_TOOL_SEARCH=true` doesn't override this. — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Tool search is forced off by:
  - `CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS`, unless managed settings override it on v2.1.227 or later;
  - HIPAA configuration;
  - Azure-hosted Foundry, which rejects it server-side.
  — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Older behavior behind a gateway:
  - Before v2.1.304, tool search was off behind an `ANTHROPIC_BASE_URL` gateway unless `ENABLE_TOOL_SEARCH` was set. It is now on by default there.
  - On v2.1.305 or later, Claude Code retries without tool search after a 400 or 422 from the gateway.
  - The gateway must forward `defer_loading` fields, `tool_reference` blocks and the `anthropic-beta` header.
  — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Per-server and per-tool opt-out:
  - The `"alwaysLoad": true` server setting loads that server's tools upfront regardless of `ENABLE_TOOL_SEARCH`; `"alwaysLoad": false` keeps every tool deferred (v2.1.287+).
  - Server authors can set `_meta["anthropic/alwaysLoad"]` per tool (v2.1.285+).
  — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Description truncation:
  - Server instructions and upfront tool descriptions are cut at 4,096 characters; descriptions of tools loaded via tool search at 16,384 characters.
  - Tool search matches only within the shorter limit.
  - Override with `CLAUDE_CODE_MAX_MCP_DESCRIPTION_LENGTH`.
  - Before v2.1.296 the short limit was 2,048 characters.
  — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Server instructions "help Claude understand when to search for your tools, similar to how skills work". — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- **Mid-session connect, with tool search on:**
  - "when a server finishes connecting while Claude is working, Claude Code lists the server's tool names to Claude on its next request in the same turn. Claude can then search for and call those tools without waiting for your next message."
  - With tool search, Claude Code also tells Claude which server failed to connect and the connection error.
  - Without tool search, Claude uses a `WaitForMcpServers` tool instead, and failures are not reported to Claude.
  — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- **Cache behavior (official):**
  - "Tool definitions sit in the system prompt layer, so the cache invalidates when the set of tool definitions in the request changes between turns."
  - With tools deferred: "Claude Code keeps the tool list from the conversation's first request for the whole conversation, so a server connecting or disconnecting mid-session doesn't disturb anything already cached. A server that finishes connecting after the first request supplies its tools as deferred definitions that Claude loads on demand."
  - Without tool search:
    - A server connecting, or a `list_changed` notification adding tools, invalidates the cache.
    - A server dropping out on its own keeps the cache, and its definitions stay in the request.
    - Deliberate removal (deny rule, disabling in `/mcp`) invalidates the cache.
    - `WaitForMcpServers` being added during reconnect invalidates the cache once.
  — [How Claude Code uses prompt caching](https://code.claude.com/docs/en/prompt-caching)
- Deny rules: with tool search active, a bare-name deny rule (e.g. `Bash`) does not change the request's tool definitions and the cache survives. Without tool search, the definition is removed and the cache is invalidated. Scoped rules such as `Bash(rm *)` are checked at call time and never change the prefix. — [How Claude Code uses prompt caching](https://code.claude.com/docs/en/prompt-caching)
- Dynamic updates: on `list_changed`, interactive Claude Code fetches the updated list. In `-p` / Agent SDK mode it refreshes only the tool list. If a refresh fails, it keeps the previous tools. — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Disabling a server in `/mcp` is stored per project in `~/.claude.json` (`disabledMcpServers` / `enabledMcpServers`). — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- MCP output limits:
  - Warning above 10,000 tokens.
  - `MAX_MCP_OUTPUT_TOKENS` is configurable.
  - Text results over 50,000 characters are saved to a file and replaced by a reference.
  - A tool can raise its own limit via `_meta["anthropic/maxResultSizeChars"]`, up to 500,000 characters.
  — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Context accounting example: "MCP tool names" cost about 120 tokens at startup in Anthropic's illustrative session. `/context` labels tools `(deferred)` or `(loaded on-demand)`. — [Explore the context window](https://code.claude.com/docs/en/context-window); [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)
- Design rationale from the Claude Code team (Apr 30, 2026): "we send lightweight stubs (just the tool name, with `defer_loading: true`) that the model can 'discover' via tool search when needed. The full tool schemas are only loaded when the model selects them." The same stubs stay in the same order, so the prefix is stable. — [Lessons from building Claude Code: Prompt caching is everything (Thariq Shihipar)](https://claude.dev/blog/lessons-from-building-claude-code-prompt-caching-is-everything/)
- **Contradicting field reports (older versions):**
  - Issue #75142 (opened Jul 7, 2026, Claude Code 2.1.197) captured traffic with a MITM proxy. The first use of `TodoWrite` grew `tools` from 13 to 14 and dropped `cache_read` from 84,858 to 0 (120,845 tokens rewritten). An MCP-backed skill loading 3 MCP tools grew `tools` from 14 to 17 and dropped `cache_read` from 128,716 to 0, about $3.
  - A later comment reports `WaitForMcpServers` appearing in turn 2 and causing a full miss.
  - The issue was closed "not planned" by a stale bot with no maintainer reply.
  — [GitHub issue #75142](https://github.com/anthropics/claude-code/issues/75142)
  - Similar reports exist (ToolSearch unlock invalidating the prefix on 2.1.119; large ToolSearch batches; `tools/list_changed` not refreshing the deferred index). I found them only on a mirror site that I could not open, so they are unverified. — [search result listing](https://dev.to/oldeucryptoboi/how-tool-search-defers-tools-to-save-tokens-3ln5) (secondary)

### Inferences
- **Observed directly in this research session (Claude Code desktop, Dec 2026; primary observation, not a published doc):**
  - The deferred-tool names reach the model in a `<system-reminder>`-style message: "The following deferred tools are now available via ToolSearch. Their schemas are NOT loaded — calling them directly will fail… Use ToolSearch with query "select:<name>[,<name>...]"". The list contained about 150 names, names only.
  - The `ToolSearch` tool takes either `select:Name1,Name2` (exact load) or keyword queries, and returns full JSONSchemas inside a `<functions>` block.
  - This matches "only tool names load at session start" from the docs.
- The official docs (current) say deferral keeps the cache intact on connect and disconnect. The GitHub evidence (mid-2026, v2.1.119–2.1.197) shows that some tool additions, including internal tools like `TodoWrite` and `WaitForMcpServers` and skill-triggered MCP loads, did grow the top-level `tools` array and break the cache. The docs' wording "keeps the tool list from the conversation's first request for the whole conversation" reads like the fix the issue reporter proposed. That is my inference; I found no changelog entry confirming the fix version.

### Gaps
- I found no changelog entry stating which version moved from "`tools` array grows on first load" to "frozen first-request tool list" (GitHub was not reachable via CLI; `gh` is not installed).
- The exact injection format (system reminder vs. `role: "system"` message with `tool_addition`) that Claude Code uses today for late-connecting servers is not documented. The API offers both mechanisms.

## 4. Skills: progressive disclosure and how it relates to deferred tools

### Takeaway
Skills are the instruction-level equivalent of deferred tools. Only `name` and `description` (capped at 1,536 characters) are listed for the model. The SKILL.md body is injected as a conversation message when the skill is invoked through the `Skill` tool or `/name`, and linked files are read on demand. Because the body is appended, never put into the prefix, invoking skills is cache-safe.

### Cited Findings
- Three levels of progressive disclosure: (1) "At startup, the agent pre-loads the `name` and `description` of every installed skill into its system prompt"; (2) the SKILL.md body is read when relevant; (3) bundled files are read "only as needed". Published Oct 16, 2025. — [Equipping agents for the real world with Agent Skills](https://www.anthropic.com/engineering/equipping-agents-for-the-real-world-with-agent-skills)
- In Claude Code: "skill descriptions are loaded into context so Claude knows what's available, but full skill content only loads when invoked."
  - The combined `description` + `when_to_use` is truncated at 1,536 characters.
  - "Every skill in the skill listing adds to your context on every turn."
  - `disable-model-invocation: true` removes the description from context.
  - `skillOverrides` supports `"name-only"`.
  — [Claude Code Skills](https://code.claude.com/docs/en/skills)
- "When you or Claude invoke a skill, the rendered `SKILL.md` content enters the conversation as a single message and stays there across later turns". Re-invoking adds only a short "already loaded" note. — [Claude Code Skills](https://code.claude.com/docs/en/skills)
- After compaction, Claude Code re-attaches the most recent invocation of each skill: the first 5,000 tokens per skill, within a combined budget of 25,000 tokens, most recent first. — [Claude Code Skills](https://code.claude.com/docs/en/skills)
- Skill directories are watched and changes apply live in the session; `/reload-skills` is the fallback. — [Claude Code Skills](https://code.claude.com/docs/en/skills)
- Cache: "Skills and commands inject their instructions as user messages at the point of invocation. Nothing earlier in the conversation changes." "Claude Code never invalidates the cache for a plugin's skills, commands, agents, hooks, monitors, or themes. It appends their content after the existing conversation". Plan mode and output-style changes also arrive as messages. — [How Claude Code uses prompt caching](https://code.claude.com/docs/en/prompt-caching)
- Skill descriptions are rebuilt and reloaded after compaction (v2.1.304+). — [Explore the context window](https://code.claude.com/docs/en/context-window)
- MCP server instructions play the skill-description role for deferred MCP tools: they help Claude decide when to search. — [Claude Code MCP docs](https://code.claude.com/docs/en/mcp)

### Inferences
- The 2025 blog says skill metadata lives "in the system prompt". The current Claude Code caching docs say plugin skill changes never invalidate the cache and content is appended. So the current skill listing is most likely delivered as an appended message (in this session it arrives in a system-reminder-style block), not in the static system prompt. This is an inference from the two sources plus first-hand observation; no doc states the exact placement.
- One pattern covers deferred tools, skills, MCP server instructions, path-scoped rules and nested CLAUDE.md:
  - a cheap index (names or descriptions) up front;
  - full content pulled just-in-time;
  - pulled content appended to history, never to the prefix.
- One caveat: a skill with `allowed-tools`, or a skill that triggers MCP tool loads, was reported to grow `tools` in mid-2026 (issue #75142).

### Gaps
- The exact token budget for the whole skill listing (any percentage-of-context cap) was not found in the fetched part of the current skills docs.

## 5. Anthropic guidance on stable prefixes and context engineering

### Takeaway
Anthropic's explicit harness guidance:
- static content first, dynamic content last;
- never add, remove or reorder tools mid-session;
- deliver state changes (date, plan mode, file changes, newly available tools) as messages or `<system-reminder>` text at the end;
- don't switch models mid-session; use subagents instead;
- run compaction as a cache-safe fork that shares the parent prefix;
- monitor cache hit rate like uptime.

### Cited Findings
- Claude Code's layer order:
  1. Static system prompt & Tools (globally cached)
  2. CLAUDE.md (cached per project)
  3. Session context
  4. Conversation messages
  
  Past breakages: "putting an in-depth timestamp in the static system prompt, shuffling tool order definitions non-deterministically, and updating parameters of tools (e.g., what agents the Agent tool can call)." — [Prompt caching is everything (Apr 30, 2026)](https://claude.dev/blog/lessons-from-building-claude-code-prompt-caching-is-everything/)
- "add[s] a `<system-reminder>` tag in the next user message or tool result with the updated information for the model, which helps preserve the cache." — [Prompt caching is everything](https://claude.dev/blog/lessons-from-building-claude-code-prompt-caching-is-everything/)
- Plan mode: Claude Code "keep[s] _all_ tools in the request at all times and use[s] EnterPlanMode and ExitPlanMode as tools themselves"; "the tool definitions never change." — [Prompt caching is everything](https://claude.dev/blog/lessons-from-building-claude-code-prompt-caching-is-everything/)
- "adding or removing a tool invalidates the cache for the entire conversation." Claude Code declares SEVs when the cache hit rate drops. — [Prompt caching is everything](https://claude.dev/blog/lessons-from-building-claude-code-prompt-caching-is-everything/)
- Compaction fork: "we use the _exact same_ system prompt, user context, system context, and tool definitions as the parent conversation … then append the compaction prompt as a new user message at the end." — [Prompt caching is everything](https://claude.dev/blog/lessons-from-building-claude-code-prompt-caching-is-everything/); [How Claude Code uses prompt caching](https://code.claude.com/docs/en/prompt-caching)
- Claude Code docs, layer table:

  | Layer | Content | Changes when |
  | - | - | - |
  | System prompt | core instructions + tool definitions | the set of loaded tool definitions changes |
  | Project context | CLAUDE.md, auto memory | session start, `/clear`, `/compact` |
  | Conversation | messages and tool results | every turn |

  "Claude Code also appends system context mid-conversation, such as file-change notices, and marks that block for caching". The advisor tool's definition "sits after the cache breakpoint", so toggling `/advisor` keeps the prefix. — [How Claude Code uses prompt caching](https://code.claude.com/docs/en/prompt-caching)
- Claude Code actions that invalidate vs. keep the cache:
  - Invalidate: model switch, effort change (except Fable 5.1+, Opus 5.5, Sonnet 5.5 and Haiku 5.5 with API key or subscription), fast mode, MCP add/remove without tool search, plugin MCP servers, bare deny rules without tool search, compaction, image eviction, upgrades.
  - Keep: file edits, CLAUDE.md edits (read once at start), permission mode, output style, skills and commands, `/recap`, `/rewind`, subagents. Forks reuse the parent cache.
  — [How Claude Code uses prompt caching](https://code.claude.com/docs/en/prompt-caching)
- API-level guidance (2026): "To update tools, instructions, or other context, leave everything you sent as it was. Add the update at the end of the conversation". Concretely:
  - keep the top-level `system` constant;
  - use `role: "system"` messages for new instructions;
  - use `clear_at: "next_user_message"` (beta `mid-conversation-system-clear-at-2026-08-21`) for one-turn reminders, which then cost no input tokens;
  - put changing values such as the date or branch in a text block of the next user message.
  — [Change tools or instructions](https://platform.claude.com/docs/en/build-with-claude/preserved-thinking/change-tools-or-instructions); [Mid-conversation system messages](https://platform.claude.com/docs/en/build-with-claude/mid-conversation-system-messages)
- Context engineering (Sep 29, 2025):
  - Avoid "bloated tool sets that cover too much functionality"; tools should have "minimal overlap"; curate "a minimal viable set of tools".
  - Prefer just-in-time retrieval through lightweight references.
  - Claude Code is a hybrid: "CLAUDE.md files are naively dropped into context up front" while glob/grep fetch just-in-time.
  - Context is "a finite resource with diminishing marginal returns".
  - The article does not discuss prompt caching.
  — [Effective context engineering for AI agents](https://www.anthropic.com/engineering/effective-context-engineering-for-ai-agents)

### Inferences
- Applied to any harness, including a non-Anthropic one, Anthropic's guidance gives these design rules:
  1. A deterministic, fixed `tools` list for the whole conversation.
  2. Large or optional tools deferred behind a search tool, with names or categories announced in a message.
  3. Discovered schemas inserted inline in history.
  4. Mode changes expressed as tools or messages, not by swapping tool sets.
  5. Volatile info appended at the end.
  6. Side calls such as compaction or summaries reusing the exact parent prefix.

### Gaps
- No Anthropic source gives a quantitative cache-hit target. "a few percentage points of cache miss rate can dramatically affect cost and latency" is qualitative ([Prompt caching is everything](https://claude.dev/blog/lessons-from-building-claude-code-prompt-caching-is-everything/)).
