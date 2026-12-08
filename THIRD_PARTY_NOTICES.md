# Third-party notices

Missum includes or depends on the following third-party components. Exact versions are centrally pinned in `Directory.Packages.props`; transitive dependencies remain governed by their own notices and license files from the restored packages.

| Component | Version | License |
|---|---:|---|
| CommunityToolkit.Mvvm | 8.4.2 | MIT |
| DocumentFormat.OpenXml | 3.5.1 | MIT |
| Microsoft.Data.Sqlite | 10.0.10 | MIT |
| Microsoft.Extensions libraries | 10.0.10 | MIT |
| Microsoft Windows App SDK | 2.3.1 | Microsoft package license (`license.txt` in the NuGet package) |
| Microsoft.Windows.SDK.BuildTools | 10.0.26100.4948 | Microsoft package license |
| PdfPig | 0.1.15 | Apache-2.0 |
| SQLitePCLRaw.bundle_e_sqlite3 | 3.0.4 | Apache-2.0 |
| SQLite | bundled transitively by SQLitePCLRaw | Public domain |
| KaTeX | 0.16.10 | MIT |
| CSharpMath / CSharpMath.Rendering / CSharpMath.SkiaSharp | 1.0.0-pre.2 | MIT |
| SkiaSharp | 3.119.4 | MIT |
| Latin Modern Math / Cyrillic Modern / AMS Capital Blackboard Bold | bundled by CSharpMath.Rendering | GUST Font License / LPPL-1.3c / SIL OFL (see `Assets/Notices/Math-Fonts-NOTICE.txt`) |
| ONNX Runtime GPU | 1.23.2 | MIT |
| Supertonic Python SDK | 1.3.1 | MIT |
| Supertone/supertonic-3 | `3cadd1ee6394adea1bd021217a0e650ede09a323` | OpenRAIL-M |
| xUnit.net and test runner | 2.9.3 / 3.1.5 | Apache-2.0 |
| FlaUI.UIA3 (Computer-Use) | 5.0.0 | MIT |
| browser-use (Browser-Use, installed on first use) | 1.0.9 | MIT |
| EL4CTEO/blender-skills (vendored Blender skills) | v1.4.3 | MIT |
| EpicGames/unreal-engine-skills-for-claude-code-plugin (adapted Unreal skill rules) | main, December 2026 | MIT |

KaTeX is bundled locally under `src/Missum.App/Assets/DocumentRendering/vendor/katex/0.16.10`; its unmodified MIT license text is retained beside the distribution. The standalone PDF renderer loads these local resources without a CDN. The native WinUI chat uses CSharpMath and SkiaSharp for LaTeX typesetting; their license notices are bundled in `Assets/Notices`.

The pinned Supertonic-3 assets are installed offline before deployment. No model files are fetched while a speech worker is running.

The Blender skills are vendored unmodified under `extensions/blender/runtime/skills/` with their MIT `LICENSE` and an `UPSTREAM.md` recording source, release and content hash; they ship inside the signed Blender extension package. browser-use is not bundled: Missum installs the pinned release into a private Python environment when Browser-Use is first used.

Release and source redistributors must preserve this notice, the bundled KaTeX license, and the license/notices shipped by the corresponding NuGet packages.
