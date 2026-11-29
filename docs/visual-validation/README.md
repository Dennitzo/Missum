# Visual comparison of Missum and ChatGPT

[Current portable Missum interface](missum-final.jpg)

The screenshots of the running Windows applications are unedited. The reference
includes both the supplied images and direct captures of the ChatGPT app. The
content and sessions differ, so a whole-image pixel diff would be a poor measure
of layout similarity.

## Stages

| Stage | Screenshot | Finding or correction |
| --- | --- | --- |
| Reference | [User-supplied reference](reference.png), [Live ChatGPT app](reference-live.jpg) | Dark native window surface, narrow main navigation, chat sidebar, a central 736-pixel column, and outputs on the right. |
| 1 | [Initial native layout](missum-stage-1.jpg), [Live chat response](missum-stage-1-chat.jpg) | WinUI renderer and a live model request. Centering and horizontal clipping were corrected afterward. |
| 2 | [Centered interface](missum-stage-2.jpg), [Tool run](missum-stage-2-tools.jpg) | A live read and write task. Tool names and the large default expanders still differed from the reference. |
| 3 | [Reasoning](missum-stage-3-reasoning.jpg), [Tool list](missum-stage-3-tools.jpg) | Selection worked. The narrow default menu and thin default slider still differed from the detail references. |
| 4 | [New ChatGPT capture](reference-stage-4.jpg), [Mode menu](missum-stage-4-mode.jpg), [Reasoning slider](missum-stage-4-reasoning.jpg), [Plus menu](missum-stage-4-tools.jpg) | Matching basic geometry, a blue reasoning slider, and detailed menu rows. The next stage removed the visible default borders and WinUI width limit. |
| Streaming | [Model loading](missum-stage-4-stream-a.jpg), [Token progress](missum-stage-4-stream-b.jpg), [Response](missum-stage-4-stream-c.jpg) | The status line and composer occupied the same positions. A spinner remained after completion, prompting a fix for late status snapshots. |
| 5 | [New ChatGPT capture](reference-stage-5.jpg), [Wide plus menu](missum-stage-5-tools.jpg), [Sketch](missum-stage-5-sketch.jpg), [Git diff](missum-stage-5-diff.jpg), [Completed response](missum-stage-5-completed.jpg) | The plus menu spanned the composer. Missum exported and attached a native PNG sketch and showed a real file change in color. A new live response finished and cleared the spinner. |
| 6 | [Current ChatGPT app](reference-stage-6.jpg), [Context tooltip](missum-stage-6-tooltip.jpg), [Outer scrollbar](missum-stage-6-scrollbar.jpg), [Changes display](missum-stage-6-changes.jpg), [Tabs](missum-stage-6-tabs.jpg), [Mode](missum-stage-6-mode.jpg), [Reasoning](missum-stage-6-reasoning.jpg) | A surrounding border, open outputs, a tooltip, microphone spacing, a transparent input, project chats, and working tabs. A live write task reported “1 file changed +1 −1”. Switching tabs restored the diff and summary. Closing the tab kept the chat in the sidebar. |

## Implementation after stage 6

- The active chat page uses native WinUI 3 controls and runs without a WebView.
- The main navigation is 52 px wide, the chat sidebar is 288 px wide, and the title area is 44 px high.
- The chat uses the available width. The centered composer is capped at 900 px and has a 22 px corner radius. The outputs popup above it has a 24 px radius.
- The header and left sidebar use the same dark surface. A 1 px vertical line separates the sidebar from the assistant.
- The chat scrollbar sits at the far right. The mouse wheel, scrollbar drag, and keyboard share the same scroll position.
- A rounded border surrounds the assistant. Outputs open at startup, and there is extra space between the model selector and microphone.
- Session tabs replace the single title. The plus button starts a new chat, and saved chats remain available when users switch or close tabs.
- Project chats are indented under their folders and show the active selection and a progress ring. Empty projects display “No chats”.
- The context ring tooltip shows used and maximum tokens and flags estimates. The input remains transparent on hover and focus.
- Tool, goal, and changes chips appear side by side above the input. The changes chip displays text and counts without an icon. Clicking it opens a separate tab with all saved Git diffs for the run.
- Streaming updates are batched every 80 ms. Missum retains messages, text blocks, inline nodes, and tool rows and updates changed content in place. The status row height and context ring remain steady.
- Git diffs show old and new line numbers, green additions, and red removals. Text selection and horizontal scrolling also work in diff code blocks.

## Scope of the local implementation

The interface uses local Missum services and models. ChatGPT accounts and plugins
installed in ChatGPT remain separate. The Documents, PDF, Spreadsheets, and
Presentations entries control local document tools. Missum creates, reads, and
versions DOCX, XLSX, and PPTX as native Office packages. Excel recalculates
formulas when the workbook opens. Missum does not present their results as
already calculated. Available third-party Missum extensions also appear through
the action catalog. The quality of generated Office files depends on the
selected model and available local tools.

“Goal” stores one objective per chat and carries it into follow-up prompts.
It does not start a scheduled background run. “Draw” opens a native canvas and
attaches the confirmed PNG sketch. “Attach project” adds the path and the
top-level directory listing as project context. File contents are excluded.

## Verified runtime paths

- A live General chat showed a response and restored the chat after restart.
- A live Codex task read `sample.txt`, created only `result.txt`, then read back and confirmed the saved contents.
- The reasoning slider was adjusted and its value was shown again after closing the menu.
- A new response run displayed live context and token progress and produced a complete answer.
- Portable startup passed with an isolated data directory, hash verification, a
  native session, SQLite, and bundled model support. The first check used an
  unsupported profile name. The script now uses the supported Stable profile
  with separate test data.
- Missum kept its own data under `%LOCALAPPDATA%\Missum` and preserved the original template repository.

## Historical validation through stage 6 (September 28, 2026)

- Client suite: **767 passed** with zero failed or skipped tests.
- Server suite: **719 passed** with zero failed or skipped tests.
- A live Codex task changed only `result.txt` in the isolated test project. It
  replaced “Native WinUI 3 Werkzeugtest erfolgreich” with “Native WinUI 3
  Diff-Prüfung erfolgreich”. The saved Git record showed one addition and one removal.
- The tooltip displayed used and maximum context values and identified estimates.
- Dragging the outer scrollbar moved the chat offset from 1180 to about 485 while the outputs and composer stayed in place.
- Opening a new tab, switching back, and closing a tab were tested through the native UI.
- The temporarily reduced reasoning level was restored to “Very high”.
- Logs include `artifacts-client-final.log`, `artifacts-server-tests.log`, and
  `artifacts-publish-final.log`. The portable build is under `artifacts/portable/win-x64/`.
- The last portable publish passed a fresh startup and hash check. The application then opened with the normal Missum profile.

The screenshots document layout states. They establish neither a guaranteed
frame rate nor full coverage of ChatGPT cloud features.

## Stage 7 and current status

The [updated reference capture](reference-stage-7.jpg) and user-supplied
detail images guided further corrections. The file changes tab was opened in
the running Missum interface before the last layout correction. There is no
final screenshot of that version. Desktop control continued to report the
previous Escape lockout after access was granted again. Maximization, hover,
the outputs popup, and the new research view still need visual verification.

The current implementation and migration status is documented separately in
[MISSUM-VALIDATION-2026-09-28.md](../MISSUM-VALIDATION-2026-09-28.md).
