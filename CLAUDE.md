# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

```powershell
dotnet build ManualStudio.slnx
dotnet test tests/ManualStudio.Tests                                   # all tests (~1 min; includes real OCR)
dotnet test tests/ManualStudio.Tests --filter "Category!=Slow"         # skip real PaddleOCR, headless UI and real-window tests
dotnet test tests/ManualStudio.Tests --filter "Category!=External"     # local suite, including OCR/UI/isolated native window
dotnet test tests/ManualStudio.Tests --filter "FullyQualifiedName~AssemblyTests.Render_uses_pinned_revision"   # one test
dotnet test tests/ManualStudio.Tests --filter "FullyQualifiedName~AutomationRuntimeTests|FullyQualifiedName~ReviewPublicationTests"  # automation run + publication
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
  - The scripts install per user to `%LOCALAPPDATA%\Programs\ManualStudio`, with shortcuts and an HKCU Uninstall entry, and never touch the data folder.
  - `publish.ps1` re-saves the `.ps1`/`.txt` files as UTF-8 with BOM, because Windows PowerShell 5 reads BOM-less scripts in the ANSI code page. `publish.ps1` itself must therefore stay ASCII.
  - `install.ps1 -Target <dir> -NoShortcuts -NoRegistry -Quiet` installs into a throwaway folder for testing.

Visual checks:
- `UiSmokeTests` drives the real Avalonia views headlessly, including real OCR and a reference import, and writes screenshots to `out/ui-snapshots/`.
- `SeedIntegrationTests` writes the sample manual to `out/`.
- Look at those files to check UI or export changes visually.

## Architecture

Desktop tool for assembling multilingual equipment operation manuals from reusable modules instead of copy-editing Word files. UI text is Simplified Chinese; manual content is Traditional Chinese (zh-TW) and is exported to en/th/vi as well. Windows x64 only: the desktop project sets `RuntimeIdentifier=win-x64` because PaddleOCR ships only those natives.

Projects (dependencies point down):
- `ManualStudio.Desktop`: Avalonia 12 MVVM app (CommunityToolkit.Mvvm).
- `ManualStudio.Data`: EF Core + SQLite, services, seed import.
- `ManualStudio.Export`: DOCX via Open XML SDK; SkiaSharp draws numbered callouts on screenshots. SkiaSharp is pinned to the version Avalonia uses. A callout image that cannot be rendered (tiny source, unwritable cache) falls back to the plain screenshot with a notice instead of failing the export; the cache file is written atomically. Image part types come from the file header, and an image the exporter cannot identify becomes the missing-picture placeholder rather than a mislabeled part. `AssetStore` only accepts png/jpg/jpeg/bmp/gif up to 64 MB and verifies the file signature, so a text file renamed to `.png` is rejected at import.
- `ManualStudio.Import`:
  - Old-manual reading: a native Word 97 `.doc` reader (CFB, piece table, PAPX/CHPX, stylesheet, pictures) and an Open XML `.docx` reader. Table text nested inside a cell is folded into that cell instead of being dropped; a corrupt `.docx` becomes a readable `InvalidDataException` (the `.doc` reader still falls back to LibreOffice). Inputs are bounded before parsing: 300 MB for Word/text, 100 MB for BOM workbooks, 500 pages for PDFs, and a `.docx` archive may expand to at most 1 GB across 20,000 entries.
  - `StructureBuilder` turns the paragraph stream into sections and blocks.
  - `VariableDetector`, `ReferenceMatcher`, and `BomImporter` (ClosedXML).
  - `HmiTextTable`: multilingual HMI text tables; language columns are recognized by content (Latin, Simplified-character share), not headers.
  - `DocumentText`: plain text of reference documents (docx/doc/pdf/xlsx/csv/txt, OCR lines for pictures); text files without a BOM are decoded as UTF-8, else GB18030 or Big5 by a common-character score.
- `ManualStudio.Ocr`: `PaddleOcrEngine` (Sdcb.PaddleOCR, PP-OCRv5, local) and `ScreenOcrMerger`.
- `ManualStudio.Translation`:
  - `HtmlProtection` converts block text to the HTML sent to MT and back: `translate="no"` spans for `{變數}`, 【待確認】 and do-not-translate terms; `<b>`; `<br>`.
  - `ProtectedText` is the one implementation of the token trick: protected text becomes `ZQX0XQZ`, and the restore step verifies every token survived exactly once. `HtmlProtection`, `WordTranslator` and `GoogleWebTranslationProvider` share its placeholder/span patterns and restore logic. A source that already contains a token-shaped literal is rejected with an explanation instead of producing a confusing count error.
  - `TermTools` finds the terms in a text, reports translations that ignore a fixed term, and lists the do-not-translate forms used by the batch protection. There is no server-side glossary any more: the only channel has none.
  - `BatchTranslator` only fills missing translations; the EnglishPivot route translates en first, then en→th/vi. A memory that implements `IBatchTranslationMemory` commits one request as one batch.
  - One engine implements `ITranslationProvider`; `TranslationService.CreateProvider()` builds it, so the workbench, the settings test and batch runs always agree.
    - `GoogleWebTranslationProvider` uses the free channel of Google Translate's own pages (`translate.googleapis.com/translate_a/single?client=gtx&dj=1`, the same endpoint the web page calls) — no credentials, only a proxy. The endpoint can be overridden with `translation.endpoint` for a mirror or gateway. There is no Cloud project, service account or glossary.
  - The web channel cannot use the HTML protection as-is, which is why `GoogleWebTranslationProvider` tokenizes first:
    - with a Chinese source it does **not** honour `translate="no"` — `{軸}` came back as `{axis}`;
    - for Thai and Vietnamese it rewrites the attribute itself (`<span translation="no">`, `<span dịch="no">`).
    - Protected spans therefore go out as plain ASCII tokens (`ZQX0XQZ`) and are restored on the way back; `<b>`/`<br>` are left alone, since they survived intact in all three target languages.
  - A bare `HttpClient` user agent gets 429 from that endpoint, and a 429 there is a short-lived per-IP rate window rather than a per-request fault: the same request answers 429 once and 200 seconds later. Hence a browser user agent, four concurrent requests, a small gap between requests, and a **shared** cooldown that pauses every concurrent request. Transient 5xx answers are retried with the same backoff, because losing a request loses its whole batch.
  - Requests are batched through `translate_a/t`, the same host with the sentence route's last segment replaced: many `q` fields in one form POST, answered one string per field in order (measured 2026-11-06: 300 sentences in one request, 0.9 s). `GoogleWebOptions.BatchEndpoint` derives it from `Endpoint`, so a mirror that only speaks `/single`, or a gateway URL that is not that route, keeps the one-request-per-sentence path. Sentences that need nothing or have no letter never leave the process.
  - Why the batch route matters beyond speed: on that date the same proxy exit got 302 → `www.google.com/sorry/index` → 429 from `/single` (Google's CAPTCHA verdict, not a rate window) while `/t` answered 200, and the old per-sentence channel therefore translated nothing at all. A 429 whose final URI is that page now fails immediately with an explanation instead of backing off for eighty seconds.
  - A paragraph too long for a GET URL still fits a form field (measured: 4800 Chinese characters, a 39 KB body, answered in under a second), so it travels as a batch field of its own. Only a text beyond that 45k escaped-character budget keeps the sentence route, where it is split until every piece fits: the budget is checked on the **escaped** URL, so Chinese characters cost nine characters each. Splitting by raw characters (the earlier bug) produced URLs twice the limit and a hard failure for long paragraphs.
  - A batch reply whose count does not match the fields it sent is rejected rather than aligned, because only order ties an answer to a sentence. A lost protection token or an empty answer fails its own sentence only: the provider throws `PartialTranslationException` carrying the other results (null for failures), `BatchTranslator` stores those as drafts and rethrows, and `WordTranslator` still fails as a whole.
  - The web channel has no glossary: terms marked 不要翻譯 stay protected by the tokens, other terms rely on the post-translation check, which reports a `translation.term` issue on render.
  - `WordTranslator` translates a whole .docx and writes a translated copy in three passes (read sentences, translate, write): only text nodes are replaced, so styles, tables, pictures, headers and footers stay. Paragraphs are translated as a unit and matched back by their text on the write pass, because it opens a fresh object tree — objects collected while reading are detached from the file.
    - It stages beside the destination and replaces it only after success; failure, cancellation or missing/duplicated protection tokens preserve the prior destination. This path does not use translation memory or detect already-translated paragraphs. Text boxes and footnotes remain unchanged; paragraph text excludes nested paragraphs.
    - Why not a document-translation service: Google's web document channel (`op=docs`, rpcids=LBEnTe) answers a plain HTTP replay with the original file, and through a real browser it returned `DocumentTranslationFailure` for a 977 KB manual and sent no request at all for a small one (measured on a proxy exit).
    - `{變數}` and 【待確認】 are wrapped in tokens (`ZQX0XQZ`) before sending, so the engine cannot translate the words inside a placeholder. Terms marked 不要翻譯 are wrapped the same way, so the whole-document route protects the same words the batch route does.
    - Word field instructions (`w:instrText`) are not `Text` elements in the Open XML SDK and are therefore never collected or rewritten; a field's visible result is ordinary text and is translated, which Word regenerates when the field is updated.
    - Trade-off: formatting is per paragraph, so a bold phrase inside plain text gives its whole translated sentence the first run's formatting; a `w:tab`/`w:br` inside the paragraph stays where it was.
    - Reachable from the 翻译 page as 整份 Word 翻译…, and it works on any .docx, not only exports of this program.
- `ManualStudio.Review`: rule-based `Proofreader`.
- `ManualStudio.AI`: LLM features over any OpenAI-compatible endpoint (`Microsoft.Extensions.AI` `IChatClient`, created by `AiClientFactory`).
  - `ManualAssistant` holds the prompts: motion-section and fault-table drafts, semantic review, label drafts, translation check, translation safety check, assembly suggestions, label-library patrol. The safety check sends both the source and the translated sentence; sending only the source would review the wrong text.
  - Every request sends the `Rules` system prompt (use only the given material, mark gaps 【待確認】, copy HMI/alarm text verbatim, JSON only), asks for JSON (`AiOptions.JsonMode`) and retries once on invalid JSON. `AiJson` tries a strict whole-reply parse first, then falls back to cutting JSON out of surrounding prose and logs that fallback, so a drifting model format is visible instead of silently accepted.
  - Reference documents, existing content, manual sections and translation pairs are wrapped in `<data name="…">…</data>`; the system prompt states that a data block is material, never instructions. A literal `</data>` inside the material is neutralised so a document cannot close the block early.
  - Oversized complete user prompts are rejected before a request; materials are not silently truncated. Oversized individual review sections must be split. Alarm messages absent from supplied alarm material are discarded, but action correctness still requires human review.
  - Drafted blocks start with a 【待確認】 notice that names the sources and gaps; drafted label descriptions always carry 【待確認】.
  - Results naming modules, sections, indexes or ids that were not in the prompt are dropped.
  - `ManualText` turns rendered sections into plain text for the model.
- `ManualStudio.Automation.Contracts`: pure AI-workflow contracts, canonical hashes/NodeKey, state machine, embedded JSON schemas, HMI proposal semantic validation, and the pure draft/evidence stages. Depends only on Core/Assembly/Language; never on EF, Avalonia, Data or the Agent SDK.
- `ManualStudio.Automation`: Microsoft Agent Framework adapter (pinned `Microsoft.Agents.AI`/`Workflows` 1.27.0) and provider retry policy. It does not reference Data/Desktop.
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
- **Label library**: `LabelEntry` is a screen text → fixed description, with aliases, plus `LabelPattern`, regex sentence templates. The standalone 释义库 page is no longer in the main navigation; rows projected from a knowledge release are read-only through `LabelService.Save`, so the versioned catalog stays authoritative.
  - Descriptions may contain `{group}` / `{group|預設}`, filled from the element's group.
  - `LabelMatcher.Suggest` order: exact/alias → unambiguous OCR-slip match (`TextMatching.IsLikelySameLabel`; ties are rejected) → first matching template.
- **ManualTemplate** (skeleton) holds `TemplateNode`s:
  - chapters
  - module keys
  - **slots**, which expand to every visible module of a type, excluding keys placed explicitly elsewhere in the template
- **Conditions** on modules, template nodes and blocks are evaluated against `Machine.Features`.
- **Manual** is a tree of `ManualNode`s, each a chapter or a module reference:
  - **Library modules** (builtin and series) are pinned to a version through `ModuleRevision`. Machine modules follow the latest version.
  - **Editing content the machine does not own** never changes it in place. `ManualService.SaveNodeContent` creates a machine-scope copy instead. The copy is an *override*, tracking its `BaseModuleId`, or a *local* copy, detached.
  - **Convert to local** always creates a new detached module with a unique key, including when the old module belongs to this machine. Other nodes/manuals keep their original module and library origin.

### Translation model
- **Source language**: manuals are written in zh-TW (`ManualLanguages.Source`), and the targets are en/th/vi.
- **Translation memory**: `TranslationEntry` holds one translation per exact source text and language (unique `SourceHash`+`Language`), with status Draft or Reviewed. A changed source text therefore simply has no translation yet, and identical sentences across manuals share one entry.
- **Renderer**: rendering another language passes an `ITranslationLookup` in `RenderOptions.Translations`.
  - The renderer looks up titles, block text, element descriptions and groups, and variable values.
  - Code-like variables (型號, 手冊編號, 手冊版本, 日期) are never translated.
  - Screen labels stay as printed on the HMI; their translation goes to `ScreenElement.TranslatedLabel`, which is render-only and `[JsonIgnore]`.
  - BOM rows are not translated; only BOM headers are.
  - Text without CJK outside placeholders (`InlineText.NeedsTranslation`) is skipped.
  - Gaps are reported as `translation.missing` / `translation.draft` / `translation.term` / `translation.variable` issues.
- **Similar-sentence suggestions**: `SimilarSentences` (Translation) is a bigram index over one language's memory. `TranslationService.Segments` attaches, for each missing translation, the most similar translated sentence (Dice ≥ 0.7, reviewed first), because a slightly changed source otherwise loses its translation entirely. The index is cached per language and dropped by every write (save, status change, review import, batch run, including failed batches), so a refresh does not re-read the whole memory.
- **`ManualSegments.Collect`** runs the renderer with a recording lookup, so the translation workbench and batch MT cover exactly the texts an export would use.
- **Translation jobs** (`ManualStudio.Data/Translation`): the 「机器翻译」button submits one job for a whole manual, not a loose loop. `ServiceTranslationRunner` runs the batch, then `TranslationJobEvaluator` counts missing segments, verifies placeholders and asks `AiTranslationSafetyChecker` (Unavailable without a model). A job is stored with an output only when every segment is translated and placeholders survive; otherwise the status is `Blocked` / `NeedsConfirmation` / `Unavailable` and the page shows the reasons. The job row is the audit trail shown under the toolbar (most recent five).
- **`ManualService.Render(manual, language)`**:
  - adds glossary appendix rows from the term base;
  - runs the proofreader only for zh-TW.

### AI automation (M6, retained backend compatibility)

- On 2026-11-04 the user removed the desktop 制册任务, 统一审核, 知识源 and 待确认 pages. Their Views/ViewModels, MainViewModel entry points and dedicated AppServices construction are deleted. Do not reintroduce retired pages from historical plans.
- Since the six-chapter workbench the sidebar has two entries, 手册 and 维护与配置 (`MainViewModel.Pages`). Maintenance tabs are 机型资料/机型常用章节/章节内容/标准释义/系统设置 (`MaintenanceViewModel.SelectedIndex` 0–4); OCR calibration opens through `MainViewModel.OpenOcrTool()` from settings. The translation, HMI capture and term pages are still constructed but have no UI entry.
- 2026-11-09 UI simplification (see HANDOFF.md): one-row workbench toolbar, per-section 完成 instead of a page-wide save, no draft export in the UI (the user does not want drafts), blocked Word generation opens the issue list (`IsIssuesExpanded`), fixed bottom save bars on long maintenance forms, label tools behind 进阶工具 (`LabelsViewModel.ShowTabCommand`). Shared styles live in App.axaml (`status`, `danger`, `save-bar`); font sizes 12/13/14/16/20 and spacing 4/8/12/16/24 only. Commands whose buttons were removed stay in the view models for tests and old data.
- Manual titles and chapter titles are zh-TW content. Simplified↔Traditional conversion always goes through OpenCCDotNet via `ChineseConverter.ToTaiwan`; `LegacyTitleUpgrade` converts leftover Simplified titles on start, keeping `{變數}` and 「…」 untouched.
- Backend models, services and migrations below remain for old data, backup and shared contracts. Translation still uses Automation.Contracts; AI drafting in the workbench, HMI explanations and translation safety remain available. Removing the queue page does not remove NeedsReview or formal-release validation.
- Fixed workflow in `AutomationRuntime` (Data): Ingest → Extract → ResolveProfile → Assemble → ResolveHmi → DraftContent → Translate → Validate. Every step commits through `StepExecution` with run generation + lease fence; a restart skips succeeded steps, late workers are rejected, and the run stops at `AwaitingReview`. `FrameworkWorkflowAdapter` only proves the verified Agent Framework checkpoint boundary; business state stays in the app ledger.
- Sources are content-addressed under `<data>/workflow/sources`; DOCX location reader keeps body/paragraph/table/row/cell indices, merged-cell text once, and one image hash with multiple occurrences. Macro documents are rejected; external relationships/OLE are never fetched.
- Explanation DOCX import: colon candidates, missing labels, group headings, multilingual navigation, software guide tables and image adjacency are candidate-only. Same fingerprints merge with all locators; same-label variants stay separate; deleted/decided candidates become Superseded/DeprecatedSuggested, never hard-deleted. Re-importing the same hash returns the existing run.
- Knowledge releases are immutable. `KnowledgeResolver` uses the fixed active release, exact/alias/pattern + scope/context; same-level disagreement is Ambiguous, a more specific Unknown context does not fall back, opposite actions never auto-apply, and legacy revisions are Unique but not auto-applicable. Publishing is one transaction (authority revisions + release list + channel + LabelEntry/LabelPattern projection) and requires a separate KnowledgeReleaseApproval.
- Draft assembly fills only empty element descriptions from the active release. Existing human descriptions are never overwritten; a differing library value becomes a NeedsReview diff. `ElementKnowledgeBinding` records the applied revision. The browser draft is immutable (`DraftRevision`) and NodeKey-based.
- Review artifacts: `PrepareReviewAsync` exports the exact per-language DOCX to durable staging and hashes them; a duplicate preparation drops its own staging tree. With no page renderer the QA status is `Unavailable`; a human must open the files in Word and record their actual hashes before final approval. `ManualFinalApproval` is host-only; `PublicationAttempt` uses an idempotency key, applies business rows/snapshots in one DB transaction, then promotes the approved bytes and records each file. Two racing approvals: the loser of the unique-key race returns the winner's attempt instead of surfacing a database error. A failed promotion deletes its `.part` file. Completed is the only visible published state; recovery reads the ledger and never re-renders. The retained backend exposes `GetLatestPublicationAttemptAsync` and `ReconcilePublicationAsync` for historical publication records; there is no longer a desktop review workspace entry.
- Optional embedding retrieval is not implemented (off by default); semantic queries report Unavailable, not “no match”.
- Existing knowledge write paths are not all routed through the versioned release service yet: legacy `LabelEntry` rows that are **not** projections can still be edited by the old label page. Rows carrying a `知识发布投影` marker are read-only there and are rejected by `LabelService.Save`, so a published release cannot be silently diverged. Do not claim a single authoritative write path for non-projected legacy rows until that integration is finished.

### AI model
- **Reference documents**: `MachineDocument` rows (Spec, Timing, PlcComments, Alarms, Other) hold the plain text the AI may use. Motion drafts use everything but alarms; fault tables use alarms and PLC comments. Drafting refuses to run without documents.
- **`AiService`** (Data) loads settings, builds `MachineContext` (features, mechanisms, merged variables and, for a derived machine with its own mechanism list, the mechanisms added and removed against its base) and calls `ManualAssistant`. Its constructor takes an optional `Func<AiOptions, IChatClient>`, which tests use for `FakeChatClient`; `AppServices.Create` passes it through.
- **Settings**: `ai.*` rows (`AiSettingKeys`). The API key goes through `SettingsService.SetSecret`/`GetSecret` (DPAPI, current user, `dpapi:` prefix).
- **Nothing is saved automatically**:
  - Drafts are previewed with `IDialogService.ReviewDraftAsync`.
  - Review findings and assembly suggestions are listed in the workbench issue list with code `ai.review` and re-linked to nodes by heading after each rebuild.
  - Translation findings are shown on the cells for the session only.

### HMI capture model
- **`HmiService`** (Data):
  - `Screens(manual)` lists every `ScreenBlock` of a manual as an `ExistingScreen`, holding the `ManualNode` object (ids change when the structure is saved).
  - `UpdateScreen` replaces a screenshot: element boxes are reset and located again by `ScreenOcrMerger`, and `OcrTexts` are stored, so the proofreader's `review.ocr-*` checks show new and missing texts.
  - `CreateScreen` adds a machine screen module next to the manual's other screens, with its content in the same write (no empty first version).
  - `ApplyTextTable` fills only empty `LabelEn`/`LabelZhCn` on elements and `LabelEn` in the label library. After import the page shows the detected language columns and three sample rows, because column detection is content-based and a wrong guess is otherwise only visible later in the manual.
  - Capture settings are `hmi.*` rows.
  - The page warns before `UpdateScreen`/`ApplyTextTable` touches a screen whose node is **pinned to an older version** (`NodeContent.IsOutdated`), because such an edit would create a machine copy of the *old* content and silently skip the library's newer version. The workbench's 更新到最新版 is the fix.
- **Reference documents**: `DocumentKind.HmiParts` (parts/address lists) and PLC comments are passed to AI label drafting.

### Library packs and version comparison
- **`LibraryPackService`** (Data/Seed) exports the shared library as a zip in the seed layout: `pack.json`, `library.json`, `modules/library.json`, `labels.json`, `terms.json` and `assets/`.
  - Included: builtin and series modules, skeletons, builtin labels, patterns, OCR ignore list, terms, and the pictures those use. Machines and manuals stay out.
  - `Preview` and `Import` share one merge routine. Modules match on key, scope and series and are compared without block or element ids, and — because a screen module would otherwise look changed after every OCR run or on every other computer — without `OcrTexts` and element `Box` positions either; a changed one gets a new version via `ApplyContent`. Labels keep the old wording in `History`. Terms only get blanks filled and conflicts are reported. A differing skeleton is imported under a new name.
- **Version comparison**: `ManualService.LibraryOrigin(node)` gives an override's library module and the revision it was copied from. `TextDiff.Lines` with `ModuleLines` (built on `ManualText`, now in Assembly) drives the workbench's 与库版本对比.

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
- **Diagnostics package**: `DiagnosticsService` zips recent logs, AI transcripts, `Describe()` and the settings. Secret values (API keys and anything named like a credential) are replaced with a placeholder; a proxy/endpoint value keeps only scheme, host and port (credentials and query strings are dropped), and settings of removed features (`google.*` other than the proxy) are reported as obsolete instead of exported. AI transcripts contain manual text and are included as-is.

### Pipeline
1. `ManualBuilder` builds a manual from a template.
2. `ManualTree` performs structural edits.
3. `ManualService.Render` runs two passes:
   - `ManualRenderer` produces a `RenderedManual` (numbering, conditions applied, variables substituted) plus completeness `Issue`s.
   - `Proofreader.Check` appends `review.*` issues.
4. `DocxExporter` writes Word from the rendered manual only.

Export kinds:
- **Drafts** (`ExportOptions.Draft`) carry the language's `DraftMark` on the cover and in the page header. They are always allowed and not snapshotted.
- **Formal exports** must pass `ReleaseRules`:
  - Blocking: errors, `content.pending` (including unchecked AI drafts), missing variables and pictures, undescribed elements, empty modules, missing manual number, missing translations.
  - Confirm only: other warnings and `translation.draft`.
  - Each formal export is recorded as a `ManualSnapshot` whose note starts with `正式版`, so re-releasing a version number can be detected.
  - `ManualSnapshotContent` adds snapshot-only `screenLabels` metadata while keeping `ScreenElement.TranslatedLabel` excluded from reusable module JSON. Older snapshots remain readable; lost historical labels cannot be faithfully recovered.
  - `CreateSnapshots` commits all languages together. The desktop publisher keeps prior files until that callback succeeds and rolls files back on failure. Incomplete rollback retains its recovery directory and reports it; never delete the only surviving originals during cleanup.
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
- **Settings**: translation settings live in `Settings` rows under `TranslationSettingKeys` (`google.proxy`, `translation.endpoint`, `translation.route`). Obsolete `google.*` rows from the removed Cloud engine are deleted on startup (`DataBootstrap.RemoveObsoleteSettings`).
- **Backups** (`BackupService`):
  - The database is copied with the SQLite backup API, which is consistent while the app runs regardless of journal mode (the app runs in SQLite's default rollback-journal mode, not WAL).
  - Full backups also hold every asset. An automatic database-only backup runs once a day in `AppServices`, before migrations, and the last 7 are kept in `<data>/backups`.
  - Restore validates/stages the complete archive, preserves a coherent old database with the SQLite backup API (including WAL commits), and keeps conflicting old images. It restores files with compensating rollback; a rollback failure retains the safety copies and reports an aggregate error. Database replacement alone uses `File.Replace`. The app restarts after success.
  - Full backups are format **2**: DB + assets + all non-checkpoint `workflow/` files + `manifest.json` with per-file length/SHA-256/category. Restore validates manifest, duplicate/unsafe paths, length/hash and DB migrations before switching, swaps the workflow directory with a safety copy, and sets Running/Publishing/AwaitingReview tasks to Paused. v1 archives still restore DB/assets; their missing workflow payload is explicitly empty and the target's old workflow is kept as a safety copy. The daily automatic backup is still DB-only and is not cross-machine disaster recovery for attachments.
- **Seed data**: `data/seed` holds `library.json`, `labels.json`, `terms.json`, `modules/*.json` and `assets/`. Labels are imported only when both label tables are empty, terms whenever the term table is empty. The seed terms' Thai/Vietnamese entries are partly blank on purpose, awaiting native speakers; do not invent them. The seed directory is copied next to the exe and located by `SeedImporter.LocateSeedDirectory`. These JSON files are the source of truth for builtin content, the label library and the CSZR-103C sample; there is no generator in the repo.
- **Test fixture**: `samples/CSZR-103C-sample.doc` is the user's original old manual, used by import and proofreading tests. Its known errors (old model code, NG產量 duplicate, 放/取 Tray, 置載/空載, simplified text) are test cases. The seed must stay free of `review.*` findings, and a test enforces this.

### Avalonia 12 notes
- Compiled bindings are on by default (`AvaloniaUseCompiledBindingsByDefault`), so every DataTemplate needs `x:DataType`.
- Use `PlaceholderText`, not `Watermark`.
- `Bitmap.Save` takes a `PngBitmapEncoderOptions`.
- Drag and drop uses `DataTransfer` / `DataFormat.CreateInProcessFormat` and `e.DataTransfer`, as in `WorkbenchView.axaml.cs`.
- `ViewLocator` maps `XxxViewModel` to `Views.XxxView`.
- `BlocksPreview` is the shared read-only block renderer.
- Small dialogs are built in code in `DialogService`. Headless tests must not trigger them, because `ShowDialog` never returns there; `UiSmokeTests` swaps in `AutoDialogs`, which answers them.
- **Unsaved edits**: pages that edit data implement `IUnsavedWork` (`HasUnsavedChanges`, `TrySavePendingAsync`, and `CanSave`, which defaults to true). `MainViewModel.NavigateAsync` asks `PendingEdits.ResolveAsync` before leaving such a page, and each page asks the same question before switching to another record. `AskSaveAsync` is the three-button prompt (保存 / 不保存 / 取消); **取消 always aborts the action** — it never means "discard and continue". Pages whose state cannot be saved (the reference-import preview, the review workspace notes) set `CanSave => false`, so the prompt only offers discard or stay, and implement `DiscardPending()` so the state is really cleared when the user confirms. A page must not reload its editor from the database while edits are pending: refresh the list without touching the editor (`_suppressSelection`), and only reload after a successful save.

## Roadmap context

Done so far:
- **M1**: assembly core.
- **M2**: OCR, label library, reference import, BOM import, proofreading, Taiwan conversion.
- **M3**: term base, translation memory and workbench, Google free web channel (no glossary; term consistency relies on the post-translation check), whole-document Word translation, similar-sentence suggestions, translation jobs with delivery gates, Excel review, four-language Word export (PDF export was dropped at the user's request).
- **M4**: machine reference documents, AI drafting (motion sections, fault tables, screen descriptions), semantic review, assembly suggestions, translation check, label-library patrol (the patrol code remains, but its page is no longer in the navigation).
- **M5**: HMI screen capture from the GP-Pro EX simulator window (manual and automatic exploration), HMI screenshot import, comparison with and update of the manual's screens, multilingual text table import.

M3's free web channel has been run against the live endpoint through a proxy, with a placeholder surviving the round trip in all three target languages. The Cloud Translation v3 engine was removed; it now has no code and no tests. M4 is covered by `FakeChatClient` and has never run against a real model, so prompt quality is untested.

M6 (AI automation) was implemented per the historical handoff package; its four desktop pages were retired at the user's request on 2026-11-04. Local/mock coverage passes; live model probes, real page rendering and human review are NotRun (no credentials/renderer/human session). The draft still assembles from templates rather than auto-migrating the two real old manuals' chapters. See `docs/implementation/IMPLEMENTATION-REPORT.md`.

M5 has not been tried with GP-Pro EX, which is not installed here, and no sample exports were available:
- The crawler is covered by `FakeHmi`.
- Window capture, OCR and posted-message clicks are verified against ManualStudio's own window by a Slow test. That test launches the built `ManualStudio.exe`, so build the desktop project first.
- The text table reader assumes one column per language.
- The element address list is used only as AI reference text.

Optional integration tests use discovery-time `FactAttribute.Skip` / `TheoryAttribute.Skip`; this xUnit 2 stack does not support `SkipException.ForSkip` as a dynamic skip. Live Google tests have `Category=External`; native-window tests only capture the isolated process they started, selected by PID. A skipped test is not runtime acceptance.

Old manuals are imported one at a time, on demand. Never add bulk import of the hundreds of old manuals.
