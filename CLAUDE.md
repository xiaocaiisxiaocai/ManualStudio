# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

```powershell
dotnet build ManualStudio.slnx
dotnet test tests/ManualStudio.Tests                                   # all tests (~1 min; includes real OCR)
dotnet test tests/ManualStudio.Tests --filter "Category!=Slow"         # skip real PaddleOCR, headless UI and real-window tests
dotnet test tests/ManualStudio.Tests --filter "Category!=External"     # local suite, including OCR/UI/isolated native window
dotnet test tests/ManualStudio.Tests --filter "FullyQualifiedName~AssemblyTests.Render_uses_pinned_revision"   # one test
dotnet run --project src/ManualStudio.Desktop                          # desktop app (exe: bin/Debug/net10.0/win-x64/ManualStudio.exe)
powershell -ExecutionPolicy Bypass -File build\publish.ps1             # release package: dist\ManualStudio-<version>-win-x64(.zip)
dotnet ef migrations add <Name> --project src/ManualStudio.Data --output-dir Migrations   # dotnet-ef is a local tool (dotnet-tools.json)
```

Set `MANUALSTUDIO_DATA=<folder>` to run the app against a throwaway data folder (default `%LOCALAPPDATA%\ManualStudio`).
- The module library seed is imported only into an empty database, so delete that folder to re-seed after editing `data/seed`.
- The label seed (`labels.json`) is imported when both label tables (entries and patterns) are empty.

Release package:
- The version lives in `Directory.Build.props`. The informational version adds the git commit, as in `1.0.0+3e55b56`, which appears in Settings and in every log.
- The package is self-contained, with the .NET runtime included, and ReadyToRun-compiled. It leaves out native `.pdb` files and OpenCV's ffmpeg plugin.
- `build/installer` holds `install.ps1`, `uninstall.ps1`, `安装.cmd` and `说明.txt`, all copied into the package by `publish.ps1`:
  - The scripts install per user to `%LOCALAPPDATA%\Programs\ManualStudio`, with shortcuts and an HKCU Uninstall entry, and never touch the data folder. `uninstall.ps1` retains both `.manualstudio-install` and itself until the final folder delete succeeds, so a locked-file failure can be retried cleanly.
  - `publish.ps1` refuses dirty working trees by default (`-AllowDirty` overrides), accepts `-Audit` and `-DotnetExe`, enforces ASCII + CRLF for `安装.cmd` and UTF-8 BOM + CRLF for `.ps1`/`.txt`, and writes `.sha256` + `-release.json` manifests alongside the `.zip`. `publish.ps1` itself must stay pure ASCII.
  - `install.ps1 -Target <dir> -NoShortcuts -NoRegistry -Quiet` installs into a throwaway folder for testing.

Visual checks:
- `UiSmokeTests` drives the real Avalonia views headlessly, including real OCR and a reference import, and writes screenshots to `out/ui-snapshots/`.
- `SeedIntegrationTests` writes the sample manual to `out/`.
- Look at those files to check UI or export changes visually.

## Architecture

Desktop tool for assembling equipment operation manuals from reusable modules instead of copy-editing Word files. UI text is Simplified Chinese; manual content and the exported Word are Traditional Chinese (zh-TW) only — translation (en/th/vi) and the M6 automation backend were removed on 2026-11-10. Windows x64 only: the desktop project sets `RuntimeIdentifier=win-x64` because PaddleOCR ships only those natives.

Projects (dependencies point down):
- `ManualStudio.Desktop`: Avalonia 12 MVVM app (CommunityToolkit.Mvvm).
- `ManualStudio.Data`: EF Core + SQLite, services, seed import.
- `ManualStudio.Export`: DOCX via Open XML SDK; SkiaSharp draws numbered callouts on screenshots. SkiaSharp is pinned to the version Avalonia uses. A callout image that cannot be rendered (tiny source, unwritable cache) falls back to the plain screenshot with a notice instead of failing the export; the cache file is written atomically. `ImageNormalizer` auto-orients rotated JPEGs and strips JPEG APP1/APP13/COM and PNG `eXIf` metadata on storage ingestion (`AssetStore`, `ImportService`), while `ImageInfo` and `CalloutRenderer` also handle legacy un-normalized EXIF-rotated JPEGs transparently. Image part types come from the file header, and an image the exporter cannot identify becomes the missing-picture placeholder rather than a mislabeled part. `AssetStore` only accepts png/jpg/jpeg/bmp/gif up to 64 MB and verifies the file signature, so a text file renamed to `.png` is rejected at import.
- `ManualStudio.Import`:
  - Old-manual reading: a native Word 97 `.doc` reader (CFB, piece table, PAPX/CHPX, stylesheet, pictures) and an Open XML `.docx` reader. Table text nested inside a cell is folded into that cell instead of being dropped; a corrupt `.docx` becomes a readable `InvalidDataException` (the `.doc` reader still falls back to LibreOffice). Inputs are bounded before parsing: 300 MB for Word/text, 100 MB for BOM workbooks, 500 pages for PDFs, and a `.docx` archive may expand to at most 1 GB across 20,000 entries.
  - `StructureBuilder` turns the paragraph stream into sections and blocks.
  - `VariableDetector`, `ReferenceMatcher`, and `BomImporter` (ClosedXML).
  - `HmiTextTable`: multilingual HMI text tables; language columns are recognized by content (Latin, Simplified-character share), not headers.
  - `DocumentText`: plain text of reference documents (docx/doc/pdf/xlsx/csv/txt, OCR lines for pictures); text files without a BOM are decoded as UTF-8, else GB18030 or Big5 by a common-character score.
- `ManualStudio.Ocr`: `PaddleOcrEngine` (Sdcb.PaddleOCR, PP-OCRv5, local) and `ScreenOcrMerger`.
- `ManualStudio.Review`: rule-based `Proofreader`.
- `ManualStudio.AI`: LLM features over any OpenAI-compatible endpoint (`Microsoft.Extensions.AI` `IChatClient`, created by `AiClientFactory`).
  - `ManualAssistant` holds the prompts: motion-section and fault-table drafts, semantic review, label drafts, assembly suggestions, label-library patrol.
  - Every request sends the `Rules` system prompt (use only the given material, mark gaps 【待確認】, copy HMI/alarm text verbatim, JSON only), asks for JSON (`AiOptions.JsonMode`) and retries once on invalid JSON. `AiJson` tries a strict whole-reply parse first, then falls back to cutting JSON out of surrounding prose and logs that fallback, so a drifting model format is visible instead of silently accepted.
  - Reference documents, existing content and manual sections are wrapped in `<data name="…">…</data>`; the system prompt states that a data block is material, never instructions. A literal `</data>` inside the material is neutralised so a document cannot close the block early.
  - Oversized complete user prompts are rejected before a request; materials are not silently truncated. Oversized individual review sections must be split. Alarm messages absent from supplied alarm material are discarded, but action correctness still requires human review.
  - Drafted blocks start with a 【待確認】 notice that names the sources and gaps; drafted label descriptions always carry 【待確認】.
  - Results naming modules, sections, indexes or ids that were not in the prompt are dropped.
  - `ManualText` turns rendered sections into plain text for the model.
- `ManualStudio.Capture`: HMI screen capture (M5), independent of the GP-Pro EX file format.
  - `WindowCapture`: Win32 interop to list, capture (PrintWindow, falling back to a screen copy) and click windows, in physical pixels (per-thread DPI awareness). Clicks use `SendInput` (`ClickMode.Mouse`) or posted button messages (`ClickMode.Message`). A mouse click requires the target window to be foreground before and at the moment of sending; otherwise it is aborted, so a lost focus can never click a real device.
  - `ImageSignature`: per-cell brightness and contrast of a downscaled screenshot, so screens are told apart without OCR (changing values stay under the `SameScreen` threshold 0.12; the sample HMI's same-layout manual screens differ by over 0.3).
  - `HmiCrawler`: explores the screens behind an `IScreenSource` by clicking only texts accepted by `NavigationRules`. Each click is recorded, so known screens can be reached again to try their remaining buttons. `IdentifyAsync` also handles pictures from files.
  - `ScreenMatching`: pairs captures with the manual's `ExistingScreen`s by fuzzy text overlap (one to one), and lists new texts and missing element labels.
- `ManualStudio.Language`:
  - `ChineseConverter` (OpenCCDotNet 1.0.5, `OpenCCNET.ZhConverter`): `HansToTW(text, false)` plus a manual-domain Taiwan term list. Deliberately not the Taiwan-vocabulary option, whose IT phrases turn 设备→裝置 and 参数→引數. `ZhConverter.Initialize()` runs once and conversions are serialized by a lock. Text inside 「…」/『…』 is left byte-for-byte as written, because it is what the HMI shows; `SimplifiedCharacters` also ignores quoted spans so they are not reported as leftovers. The package pulls `System.Drawing.Common` 4.7.0 transitively, so the project pins the patched 10.0.14.
  - `TextMatching` (normalize, similarity) and `ScreenText` (OCR noise rules).
  - `LabelMatcher`, for label library lookup.
- `ManualStudio.Assembly`: pure assembly logic, no IO.
- `ManualStudio.Core`: entities, blocks, inline text syntax.

### Content model (Core)
- A **Module** is a reusable section made of polymorphic **Blocks**: paragraph, subheading, list, table, image, notice, screen.
  - Blocks are serialized with a `"type"` discriminator into JSON columns.
  - Block text uses `{變數}` placeholders and `**bold**`.
  - `【待確認】` marks content that needs human confirmation.
- **Screens**: a `ScreenBlock` holds `ScreenElement`s and optional `OcrTexts`, the last OCR result, which the proofreader uses.
  - Each element's `Label` is the text exactly as on the HMI, typos included.
  - An optional `Box` (pixel position) makes the exporter draw a numbered callout matching the element table.
- **Scope resolution by key**: a module has a `Key` and a `Scope` (Builtin / Series / Machine). `ModuleResolver` picks the most specific visible one: own machine, then base machines (nearest first), then series, then builtin. This is how machine inheritance and overrides work. `LabelEntry` uses the same scope rules.
- **Label library**: `LabelEntry` is a screen text → fixed description, with aliases, plus `LabelPattern`, regex sentence templates. The standalone 释义库 page is no longer in the main navigation; it is the 标准释义 maintenance tab. Every row is editable (the read-only knowledge-release projection was removed with M6).
  - Descriptions may contain `{group}` / `{group|預設}`, filled from the element's group.
  - `LabelMatcher.Suggest` order: exact/alias → unambiguous OCR-slip match (`TextMatching.IsLikelySameLabel`; ties are rejected) → first matching template.
- **ManualTemplate** (skeleton) holds `TemplateNode`s:
  - chapters
  - module keys
  - **slots**, which expand to every visible module of a type, excluding keys placed explicitly elsewhere in the template
- **Conditions** on modules, template nodes and blocks are evaluated against `Machine.Features`.
- **Manual** is a tree of `ManualNode`s, each a chapter or a module reference:
  - **Every node follows the latest module version** (decided 2026-11-10): maintaining shared content updates every manual, and released versions stay in their snapshots. `ManualTree.AddModule` no longer pins; `DataBootstrap.FollowLatestLibrary` unpins nodes pinned under the old rule. The renderer still honours a `PinnedVersion` if one exists.
  - **Shared sections are edited where they are** (2026-11-10): `ManualService.SharedModuleIds` (builtin/series, or machine content another manual uses, excluding per-manual keys) marks sections 共用. Clicking any section opens its editor in the document (`WorkbenchViewModel.BeginPreviewEditAsync`; `WorkbenchView` `OnSectionPressed`, Esc cancels); leaving it, clicking another section or any other action saves it with no question (`SavesAutomatically`, `EnsureEditorSavedAsync` = save). A shared section is saved into the module library (`LibraryService.Save`) with `preserveAutomaticFields`, so every manual using it shows the change; imported and newly written sections belong to the manual and go through `SaveNodeContent`. The earlier jump to the library page (`EditSharedSection`, `OpenForEditing`, 返回手册) was removed.
  - **Editing content the machine does not own inline** (only the fallback when the library cannot show it) never changes it in place. `ManualService.SaveNodeContent` creates a machine-scope copy instead. The copy is an *override*, tracking its `BaseModuleId`, or a *local* copy, detached.
  - **Chapter's own text**: the first section of a chapter whose title is empty or equals the chapter title renders with `RenderedSection.IsLead` — no heading, no number — so 写正文 with a blank title prints 「2 動作概述」 followed directly by its text.
  - **Convert to local** always creates a new detached module with a unique key, including when the old module belongs to this machine. Other nodes/manuals keep their original module and library origin.

### Language
- Manuals are written and exported in zh-TW only (`ManualLanguages.Source`). There is no translation memory, translation lookup or multi-language export any more.
- **`ManualService.Render(manual)`** renders and runs the proofreader. The term base (术语库) and the Word glossary appendix were removed on 2026-11-10 (migration `RemoveTermBase`); old packs' `terms.json` is ignored.

### Navigation and UI rules

- On 2026-11-04 the user removed the desktop 制册任务, 统一审核, 知识源 and 待确认 pages; on 2026-11-10 the whole M6 backend (workflow runtime, knowledge releases, review/publication ledger, Agent Framework adapter) and translation followed, with a migration dropping their tables. Do not reintroduce them from historical plans (see Git history before `e70102d`).
- The sidebar (`MainViewModel.Pages`, `NavIndex`) has six entries laid out after the user's mock-up (2026-11-11): 制册 (the workbench of the last opened manual), 手册列表, 章节库, 机型资料, 标准释义, 系统设置. They are views onto the same two pages the code and tests navigate by `PageIndex` (0 manuals, 1 `MaintenanceViewModel` tabs 机型资料/机型常用章节/章节内容/标准释义/系统设置 = `SelectedIndex` 0–4); `NavIndex` is derived from the current page and the maintenance tab, and `MaintenanceView` hides the tab strip except for 机型资料 (`ShowTabStrip`). Navigation and tab switches are blocked while an active page has running operations (`HasRunningOperation`). OCR calibration opens through `MainViewModel.OpenOcrTool()` from settings. The workbench is two columns — 目录 | paper preview — under a title row that holds the actions (上传画面, 上传清单, 检查手册, AI 校对, AI 补齐按钮说明 / 全部转为繁体 / 清除 AI 意见 when they apply, 下一处 ↓ (N), green 生成 Word, 手册信息), a chips row and a progress row (`Steps`, computed from the manual's real state including formal release snapshots). There is no separate issue list (the user, 2026-11-15: show it in the text): `ShowProblemsInPlace` puts every check result under the heading of its section (`PreviewSectionViewModel.Problems`, template `ProblemRow` with 填写 / AI 补齐) or, for the manual as a whole, above the document (`ManualProblems`); 下一处 walks through them in document order through `SelectedIssue`, and a blocked 生成 Word jumps to the first blocking one. `Issues`/`SelectedIssue` remain as the model behind it. On 2026-12-07 (v1.1.0), the entry-less `HmiCaptureView`, disabled placeholder language chips (`English/ไทย/Tiếng Việt`), and buttonless legacy workbench commands were removed.
- 2026-11-09 UI simplification (see HANDOFF.md; the toolbar and 完成/取消 buttons it describes were replaced on 2026-11-11 by the layout above and click-to-edit with automatic save), no draft export in the UI (the user does not want drafts),
- Manuals are Traditional Chinese only, although the user's old manuals mix Simplified boilerplate (front matter, chapter 1, notes, maintenance) with Traditional machine text. Simplified↔Traditional conversion always goes through OpenCCDotNet via `ChineseConverter.ToTaiwan`; `LegacyTitleUpgrade` converts leftover Simplified titles on start, keeping `{變數}` and 「…」 untouched. Reference import always converts prose; HMI labels and part lists stay as printed. The proofreader's `review.simplified` ignores screen labels, and the issue list offers 全部转为繁体 (`ManualService.ConvertToTraditional`, shared sections included, BOM and labels excluded).
- 检查手册 runs rule checks only; AI 校对 is its own toolbar button (typos, contradictions…) and never runs unless pressed.
- Where to act is shown in place (2026-11-15) and inline field pills (2026-12-07, v1.1.0): the preview marks 【待填：…】 orange and 【待確認…】 yellow in every text, notice, list, table cell and screen description (`Views/MarkedText`, attached `MarkedText.Text`/`Lead`; brushes must be immutable because headless tests use several UI threads). In `MarkdownTextBox`, `{變數}` tokens stay verbatim in the underlying Markdown and render visually as clickable atomic inline pills (`FieldPillGenerator`, filled blue / missing orange); clicking a pill calls `ModuleEditorViewModel.FillFieldAsync` and persists to manual/machine/company owners atomically (`SaveSharedContent` / `SaveNodeContent` / `LibraryService.SaveWithFields`). Deleting `{變數}` pills in shared text is allowed, but `ModuleEditorViewModel.RemovedSharedFields` triggers a secondary confirmation dialog in both `LibraryViewModel` and `WorkbenchViewModel` before saving. Non-text-run blocks (tables, titles) still use `MissingFieldEdit` + `AutomaticFieldText.Restore`, and any pasted literal `【待填：…】` is normalized back to `{…}`.

### AI model
- **Reference documents**: `MachineDocument` rows (Spec, Timing, PlcComments, Alarms, Other) hold the plain text the AI may use. Motion drafts use everything but alarms; fault tables use alarms and PLC comments. Drafting refuses to run without documents.
- **`AiService`** (Data) loads settings, builds `MachineContext` (features, mechanisms, merged variables and, for a derived machine with its own mechanism list, the mechanisms added and removed against its base) and calls `ManualAssistant`. Its constructor takes an optional `Func<AiOptions, IChatClient>`, which tests use for `FakeChatClient`; `AppServices.Create` passes it through.
- **Settings**: `ai.*` rows (`AiSettingKeys`). The API key goes through `SettingsService.SetSecret`/`GetSecret` (DPAPI, current user, `dpapi:` prefix).
- **Nothing is saved automatically**, with one exception:
  - Drafts are previewed with `IDialogService.ReviewDraftAsync`.
  - Exception (2026-11-14): `AiService.DraftScreenDescriptionsAsync` (workbench 「AI 补齐按钮说明」 in 待检查, also offered after 上传画面) drafts every empty button description on the manual's own screens, three requests at a time, and saves them. Each draft carries 【待確認】, so `content.pending` blocks the formal Word until a person has checked it. Shared library screens are never sent or written. The prompt asks for one short sentence without listing missing material; a label that is not an element (group frame, page title, 預留, OCR garble) gets `InlineText.NotElementDraft` (「【待確認】可能不是按鈕：…核對後可刪除此列。」) instead. The screen editor's element grid confirms a draft per row (✓ 确认 = `InlineText.RemovePendingMarkers`) or deletes a flagged row, and offers 全部确认 AI 说明 / 删除非按钮 per screen; confirming all never confirms a row flagged as not a button.
  - Review findings and assembly suggestions are listed in the workbench issue list with code `ai.review` and re-linked to nodes by heading after each rebuild.

### HMI capture model
- **`HmiService`** (Data):
  - `Screens(manual)` lists every `ScreenBlock` of a manual as an `ExistingScreen`, holding the `ManualNode` object (ids change when the structure is saved).
  - `UpdateScreen` replaces a screenshot: element boxes are reset and located again by `ScreenOcrMerger`, and `OcrTexts` are stored, so the proofreader's `review.ocr-*` checks show new and missing texts.
  - `CreateScreen` adds a machine screen module next to the manual's other screens, with its content in the same write (no empty first version).
  - `ReplaceScreens` is the workbench's 上传画面 (2026-11-14): uploads pair with manual screens by identical title first, then by `ScreenMatching` text similarity. A paired screen gets the new picture; its elements become the texts on the new picture, kept labels keep their descriptions, buttons the picture no longer shows are dropped, and empty descriptions take the one every other screen of the manual agrees on. Unpaired uploads come back as new screens (`ChapterImports.AddScreens`); the workbench then offers to remove the unpaired old screens in the same chapter (the old machine's screens after a reference import). File names lose their ordering number (`WorkbenchViewModel.ScreenTitle`) and are sorted naturally. Upload reads each picture once with plain `RecognizeAsync` (the user: no splitting, just the text); `RecognizeEnhancedAsync` (variants + per-button pieces) stays only for the OCR calibration page.
  - Which OCR texts count as labels is `ScreenText.LabelTexts` (noise, the `ocr.ignore` list, and English captions printed under a Chinese label), shared by the merger, screen matching and the proofreader. `IsNoise` also drops single characters (fragments), weekdays and the clock read as one line (26/07/27 (Mon)), and bare PLC addresses (X0, Y12, M100).
  - `ApplyTextTable` fills only empty `LabelEn`/`LabelZhCn` on elements and `LabelEn` in the label library. After import the page shows the detected language columns and three sample rows, because column detection is content-based and a wrong guess is otherwise only visible later in the manual.
  - Capture settings are `hmi.*` rows.
  - The page warns before `UpdateScreen`/`ApplyTextTable` touches a screen whose node is still **pinned to an older version** (`NodeContent.IsOutdated`); since 2026-11-10 nodes are unpinned on start, so this only guards old data.
- **Reference documents**: `DocumentKind.HmiParts` (parts/address lists) and PLC comments are passed to AI label drafting.

### Library packs and version comparison
- **`LibraryPackService`** (Data/Seed) exports the shared library as a zip in the seed layout: `pack.json`, `library.json`, `modules/library.json`, `labels.json` and `assets/`.
  - Included: builtin and series modules, skeletons, builtin labels, patterns, OCR ignore list, and the pictures those use. Machines and manuals stay out.
  - `Preview` and `Import` share one merge routine. Modules match on key, scope and series and are compared without block or element ids, and — because a screen module would otherwise look changed after every OCR run or on every other computer — without `OcrTexts` and element `Box` positions either; a changed one gets a new version via `ApplyContent`. Labels keep the old wording in `History`. A differing skeleton is imported under a new name.
- **Version comparison**: `ManualService.LibraryOrigin(node)` gives an override's library module and the revision it was copied from; `TextDiff.Lines` with `ModuleLines` remains in `ManualStudio.Assembly` as a tested utility.

### Logging and diagnostics
- **Writing logs**:
  - Libraries log through `AppLog.For(area)` (Core, `Microsoft.Extensions.Logging` abstractions).
  - `Program.Main` points it at Serilog daily files in `<data>/logs` via `LogSetup.Start` before anything else runs.
  - Until then, and in tests, logs go nowhere.
- **Log message style**: Simplified Chinese with structured values and `{Ms} ms` timings. Never log API keys or credential file contents.
- **Unhandled errors**:
  - `App` handles `Dispatcher.UIThread.UnhandledException`: it logs the error with an `AppLog.NewErrorId()` number, shows it to the user, and keeps running. It gives up after 20 errors a minute.
  - Startup failures show a window with the error number and the log folder.
- **Handled errors**: every UI `catch` calls `UiLog.Failure(ex)`, which records the page, the command and the stack trace.
- **AI transcripts**: `ManualAssistant` sends every request and raw reply, failed ones included, to an `IAiRecorder`. `AiTranscriptRecorder` writes them to `logs/ai/<date>/` and keeps 14 days. The `ai.recordTranscripts` setting defaults to on.
- **Diagnostics package**: `DiagnosticsService` zips recent logs, AI transcripts, `Describe()` and the settings. Secret values (API keys and anything named like a credential) are replaced with a placeholder; the AI endpoint keeps only scheme, host and port (credentials and query strings are dropped), and settings of removed features (`google.*`, `translation.*`) are reported as obsolete instead of exported. AI transcripts contain manual text and are included as-is.

### Pipeline
1. `ManualBuilder` builds a manual from a template.
2. `ManualTree` performs structural edits.
3. `ManualService.Render` runs two passes:
   - `ManualRenderer` produces a `RenderedManual` (numbering, conditions applied, variables substituted) plus completeness `Issue`s.
   - `Proofreader.Check` appends `review.*` issues.
4. `DocxExporter` writes Word from the rendered manual only.

Export kinds:
- **Drafts** (`ExportOptions.Draft`) carry the `DraftMark` on the cover and in the page header. The UI no longer offers them; the option stays for tests.
- **Formal exports** must pass `ReleaseRules`:
  - Blocking: errors, `content.pending` (including unchecked AI drafts), missing variables and pictures, undescribed elements, empty modules, missing manual number.
  - Confirm only: other warnings.
  - Each formal export is recorded as a `ManualSnapshot` whose note starts with `正式版`, so re-releasing a version number can be detected.
  - `ManualSnapshotContent` writes `snapshotFormat` 2. Snapshots from the translation era also carry `screenLabels`; they stay readable and that field is ignored.
  - `CreateSnapshots` commits in one transaction. The desktop publisher keeps prior files until that callback succeeds and rolls files back on failure. Incomplete rollback retains its recovery directory and reports it; never delete the only surviving originals during cleanup.
- **Safety sections** (`safety.*` keys): never drafted by AI (`AiService.IsSafetyModule`, enforced in the service and hidden in the editor), only reviewed.

Variable precedence is builtin values (型號, 手冊編號, …), then the machine lineage, then company settings (`var.*` rows in `Settings`).

Reference import (`ImportService`) runs in three steps:
1. `WordDocumentReader` produces `DocElement`s. It falls back to LibreOffice for `.doc` files the native reader cannot parse, when LibreOffice is installed.
2. `StructureBuilder` produces an `ImportedDocument`; pictures stay in memory for a read-only preview. `VariableDetector.Apply` scans the whole structured document, including titles, before substituting values. Complete model variants include suffixes such as `(TH)`. One model uses `{型號}`; multiple models use separate reference variables with explicit mappings in the import UI. Conflicting supply/pressure values stay literal and receive pending notices. BOM data and printed HMI labels stay literal.
3. The user picks a decision per section.
4. `CreateManual` validates mappings for retained content before writing, turns sections with children into chapters (their own text becomes an "…概述" module) and leaves into modules, and persists only used pictures. Database failure rolls back rows and cleans only pictures created by this import; the input preview is not mutated. The desktop checks configuration and source SHA-256 before generation. Preview pictures use disposable opaque in-memory keys, not persistent assets.

### Data layer conventions
- **Context lifetime**: services open a short-lived `ManualStudioDbContext` per call. Entities handed to the UI are detached.
- **`ManualService.SaveStructure` rewrites node rows**: it deletes and re-inserts all of a manual's node rows, so node ids change. Callers keep object references and must re-render afterwards. `SaveStructureCore` does the same inside a caller-owned context, so `SaveNodeContent` (override copy + node rows), `ConvertToLocal` and `RevertToLibrary` each commit in **one transaction**; a failure cannot leave an orphan copy or a node pointing at the old module.
- **Content changes are versioned**: every content change goes through `DataHelpers.ApplyContent`, which bumps `Version` and appends a `ModuleRevision`. Label entries keep their previous descriptions in `History`.
- **Settings**: rows of removed features (`google.*`, `translation.*`) are deleted on startup (`DataBootstrap.RemoveObsoleteSettings`).
- **SQLite WAL, foreign keys & maintenance gate** (v1.1.0):
  - `DataBootstrap` runs `ManualStudioDbContext.ConfigureWal`, enabling `PRAGMA journal_mode = WAL;` and setting `synchronous = NORMAL` only when WAL actually took effect (logging a warning if the filesystem fell back to rollback journal). Every connection runs `SqlitePragmaInterceptor` (`PRAGMA foreign_keys = ON`, `busy_timeout = 5000`) and `SqliteImmediateTransactionInterceptor` (`BEGIN IMMEDIATE` via `deferred: false`) so concurrent writers honor `busy_timeout` instead of failing immediately on deferred read-to-write upgrades.
  - Migration `AddForeignKeysAndIndexes` adds missing FKs/indexes and pre-cleans dangling foreign keys, self-loops, and impossible NOT NULL orphans before rebuilding tables.
  - `DataMaintenanceGate` serializes backups, restores, manual asset GC, and library-pack imports per data root.
- **Manual Asset GC** (v1.1.0):
  - Background automatic GC is disabled by design (no `AssetGcScheduler`). Only the manual Settings button「清理无用图片」runs `AssetGarbageCollector.Preview()` followed by a confirmation dialog and `Collect()`.
  - `AssetGarbageCollector` fails closed on any parse/DB error, protects all assets referenced by live DB tables **and all daily auto-backups in `<data>/backups/自动备份-*.zip`**, and protects files created or re-imported (`AssetStore.Touch`) within the 24-hour grace period.
- **Backups** (`BackupService`):
  - The database is copied with the SQLite backup API, which is consistent while the app runs in WAL or rollback-journal mode.
  - Full backups also hold every asset. An automatic database-only backup runs once a day in `AppServices`, before migrations, and the last 7 are kept in `<data>/backups`.
  - Restore validates/stages the complete archive, preserves a coherent old database with the SQLite backup API (including WAL commits), cleans `-wal`/`-shm`/`-journal` sidecars on retry/rollback, and keeps conflicting old images. It restores files with compensating rollback; a rollback failure retains the safety copies and reports an aggregate error. Database replacement alone uses `File.Replace`. The app restarts after success.
  - Full backups are format **2**: DB + assets + `manifest.json` with per-file length/SHA-256/category. Restore validates manifest, duplicate/unsafe paths, length/hash and DB migrations before switching. Archives from the M6 era may also hold `workflow/` files: they are verified and then discarded, never installed. v1 archives still restore DB/assets. The daily automatic backup is DB-only and is not cross-machine disaster recovery for attachments. An existing `<data>/workflow` folder is left alone; nothing reads it any more.
- **Seed data**: `data/seed` holds `library.json`, `labels.json`, `modules/*.json` and `assets/`. Labels are imported only when both label tables are empty. The seed directory is copied next to the exe and located by `SeedImporter.LocateSeedDirectory`. These JSON files are the source of truth for builtin content, the label library and the CSZR-103C sample; there is no generator in the repo.
- **Test fixture**: `samples/CSZR-103C-sample.doc` is the user's original old manual, used by import and proofreading tests. Its known errors (old model code, NG產量 duplicate, 放/取 Tray, 置載/空載, simplified text) are test cases. The seed must stay free of `review.*` findings, and a test enforces this.

### Avalonia 12 notes
- Compiled bindings are on by default (`AvaloniaUseCompiledBindingsByDefault`), so every DataTemplate needs `x:DataType`.
- Use `PlaceholderText`, not `Watermark`.
- `Bitmap.Save` takes a `PngBitmapEncoderOptions`.
- Drag and drop uses `DataTransfer` / `DataFormat.CreateInProcessFormat` and `e.DataTransfer`, as in `WorkbenchView.axaml.cs`.
- `ViewLocator` maps `XxxViewModel` to `Views.XxxView`.
- `BlocksPreview` is the shared read-only block renderer; `TableCellEditorView` debounces cell edits (150 ms) while marking dirty immediately and flushing synchronously on `TableBlockViewModel.Build()`, focus loss, or detach; `FlyoutBehavior.AutoClose` / `KeepOpen` closes action menu flyouts after click.
- `.github/workflows/ci.yml` runs Release restore with `NuGetAudit=true`, Release build, fast regressions, and `build/test-installer.ps1` on `windows-latest`.
- **One editor everywhere** (2026-11-10): `InlineSectionEditorView` is used by the workbench and the library page (the old `ModuleEditorView` was deleted). `ModuleEditorViewModel` groups consecutive unconditional paragraphs/subheadings/lists/notices into one `TextRunBlockViewModel` edited as plain text in the small Markdown of `BlockMarkdown` (empty line = new paragraph, `## ` subheading, `- `/`1. ` list, `> 注意：` notice, `**bold**`); `MarkdownTextBox` is an AvaloniaEdit `TextEditor` (package `Avalonia.AvaloniaEdit` 12.0.0, approved 2026-11-10) that shows the effect, not the syntax: `MarkdownMarkGenerator` hides `##`/`>`/`**` and draws `- ` as a bullet, `MarkdownColorizer` draws headings large and bold, bold spans bold and notices tinted; formatting is offered where the user works — a `Popup` format bar over the selection (`FormatBar`, placed from `TextView.GetVisualPosition`), the right-click menu and Ctrl+B — all applying `MarkdownEditing`. Keys act on what the user sees (`MarkdownKeys`, pure and unit-tested in `MarkdownKeysTests`): Enter at the end of a list item / notice continues it and on an empty item ends it, Backspace at the start of an item or heading removes its mark, Backspace/Delete next to a bold span delete the visible character (never half of a hidden `**`, and an emptied span loses its marks), Left/Right step one visible character over hidden marks (`Move`), and a caret that lands inside a mark by mouse/Home/Shift+arrows is moved to its edge (`Snap`, from `Caret.PositionChanged`). Hidden-mark positions come from `MarkdownSyntax` (shared by the renderer and the keys). Opening a section focuses its first text box with the caret at the end (`MarkdownTextBox.FocusIfFirst`). The editor uses the default font family (`ContentControlThemeFontFamily` = `$Default`): with an explicit family such as Microsoft JhengHei the bold runs rendered regular. Bullets are a `FormattedTextElement`; an `InlineObjectElement` TextBlock made list lines taller. AvaloniaEdit's Fluent theme needs Fluent resources Semi lacks (`ControlContentThemeFontSize`, `ContentControlThemeFontFamily`, `ToolTipBorderThemeThickness`), defined in App.axaml. Storage and Word export still use the same blocks; parsed blocks keep ids by position and kind so unchanged ones keep their source and automatic fields. Tables, pictures, screens and conditional blocks keep their own editors.
- Small dialogs are built in code in `DialogService`. Headless tests must not trigger them, because `ShowDialog` never returns there; `UiSmokeTests` swaps in `AutoDialogs`, which answers them.
- **Unsaved edits**: pages that edit data implement `IUnsavedWork` (`HasUnsavedChanges`, `TrySavePendingAsync`, and `CanSave`, which defaults to true). `MainViewModel.NavigateAsync` asks `PendingEdits.ResolveAsync` before leaving such a page, and each page asks the same question before switching to another record. `AskSaveAsync` is the three-button prompt (保存 / 不保存 / 取消); **取消 always aborts the action** — it never means "discard and continue". Pages whose state cannot be saved (the reference-import preview) set `CanSave => false`, so the prompt only offers discard or stay, and implement `DiscardPending()` so the state is really cleared when the user confirms. A page must not reload its editor from the database while edits are pending: refresh the list without touching the editor (`_suppressSelection`), and only reload after a successful save.

## Roadmap context

Done so far:
- **M1**: assembly core.
- **M2**: OCR, label library, reference import, BOM import, proofreading, Taiwan conversion.
- **M3**: term base, translation memory and workbench, Google free web channel, whole-document Word translation, translation jobs, four-language Word export — all removed on 2026-11-10 at the user's request (Chinese only), the term base and glossary appendix included.
- **M4**: machine reference documents, AI drafting (motion sections, fault tables, screen descriptions), semantic review, assembly suggestions, label-library patrol (the patrol code remains, but its page is no longer in the navigation).
- **M5**: HMI screen capture from the GP-Pro EX simulator window (manual and automatic exploration), HMI screenshot import, comparison with and update of the manual's screens, multilingual text table import.

M4 is covered by `FakeChatClient` and has never run against a real model, so prompt quality is untested.

M6 (AI automation) was implemented per a historical handoff package, its pages retired on 2026-11-04 and its backend removed on 2026-11-10.

M5 has not been tried with GP-Pro EX, which is not installed here, and no sample exports were available:
- The crawler is covered by `FakeHmi`.
- Window capture, OCR and posted-message clicks are verified against ManualStudio's own window by a Slow test. That test launches the built `ManualStudio.exe`, so build the desktop project first.
- The text table reader assumes one column per language.
- The element address list is used only as AI reference text.

Optional integration tests use discovery-time `FactAttribute.Skip` / `TheoryAttribute.Skip`; this xUnit 2 stack does not support `SkipException.ForSkip` as a dynamic skip. Native-window tests only capture the isolated process they started, selected by PID. A skipped test is not runtime acceptance.

Old manuals are imported one at a time, on demand. Never add bulk import of the hundreds of old manuals.
