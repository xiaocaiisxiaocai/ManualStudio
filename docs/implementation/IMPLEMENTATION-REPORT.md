# ManualStudio AI 自动制册实施报告

日期：2026-11-02  
范围：T00–T14，按交接包 `01-IMPLEMENTATION-PLAN.txt`、`02-TASKS.json`、`06-APPLICATION-CONTRACTS.txt` 实施。  
结论口径：**模拟/本地测试通过不等于真实接口验收或人工视觉验收**。本报告逐项区分。

## 1. 总览

| 任务 | 实施状态 | 自动化验收 | 外部/人工条件 |
|---|---|---|---|
| T00 基线 | 完成 | 基线哈希 225/225、构建成功、原回归重跑 | 一次真实窗口测试在整套并发下偶发失败，单独重跑通过 |
| T01 框架实验 | 模拟全部通过 | IChatClient、JSON、工具、取消、checkpoint、中途恢复 | **Live A01/A02 未执行**：环境无 AI 密钥 |
| T02 契约/架构 | 完成 | 20/20 | — |
| T03 存储/租约 | 完成 | 6/6 | — |
| T04 来源/证据 | 完成 | 6/6，真实释义文档另行通过 | 真实接口无；OCR 未参与本阶段 |
| T05 释义解析 | 完成（规则分类） | 解析 7/7 + 增量 3/3 + 真实文档 1/1 | AI 分类未接真实模型；真实文件可追溯 |
| T06 知识发布/匹配 | 完成核心 | 12/12 + Duplicate OCR 回归 | 版本化旧写入口未全部收口（见 8） |
| T07 业务草稿 | 完成核心 | 8/8 | 真实 DOC 驱动的章节自动组装仍以模板为主 |
| T08 运行时 | 完成核心 | 6/6 | 真实模型调用、token 预算实测未执行 |
| T09 UI | 完成 | 新页面无头冒烟 1/1，原 UI 冒烟仍通过 | 人工视觉评审未执行 |
| T10 发布 | 完成核心 | 4/4 | 逐页视觉 QA 未执行（P11 NotRun）；需人工确认 |
| T11 Embedding | 未实现（可选） | NotRun | 关闭时主链可用 |
| T12 备份 v2 | 完成核心 | 10/10 | M06 清理策略仅有保护规则雏形 |
| T13 真实全链路 | **未完成** | 真实文档解析/旧手册回归通过 | **缺 live AI 凭据、缺人工 Review/视觉验收** |
| T14 构建交接 | 进行中 | 发布包/安装冒烟见 FINAL-REPORT | — |

## 2. T00 基线与复现

见 `docs/implementation/T00-BASELINE.md`。

关键事实：
- SDK `11.0.100-rc.3.26522.148`，net10.0，225 个基线文件 SHA-256 全一致。
- 三份真实样本哈希与 `04-SOURCE-MANIFEST.json` 一致。
- 初始完整测试：213 总计 / 210 通过 / 1 失败 / 2 跳过；失败为真实窗口点击测试，单独重跑通过（环境性）。
- 2 个 Google live 测试因无代理/凭据在发现期 Skip。
- 未初始化 Git，未改业务库或原件。

## 3. T01 框架与 Provider 兼容

实验位置：`out/agent-framework-spike`（不进入产品依赖）。

已验证（均 Mock/本地 fixture）：
- 包组合：`Microsoft.Agents.AI 1.27.0`、`Microsoft.Agents.AI.Workflows 1.27.0`、`Microsoft.Agents.AI.OpenAI 1.27.0`；解析结果 MEAI **10.11.0**、OpenAI **2.14.0**（未降级）。
- `IChatClient.AsAIAgent` 文本往返、JSON 解析、函数工具调用、取消、workflow checkpoint、**中途取消后 resume**。
- 产品锁版本：Automation 工程引用 Agents.AI/Workflows 1.27.0；不依赖 `.OpenAI` 包（产品通过现有 `AiClientFactory` 产生 `IChatClient`）。

**未执行（Live，A01/A02）**：环境变量无 OpenAI/DeepSeek 等密钥；未读取或导出用户 DPAPI 密钥。真实模型的工具、流式、Unicode、服务端取消/usage 未验证。Mock 结果不激活 Runtime provider 能力（见 `ProviderProfileRules`）。

## 4. T02 契约、架构与身份

新增：
- `src/ManualStudio.Automation.Contracts`：结果/错误码、状态机、CanonicalJson、NodeKey/NodeIdentityMap、来源/知识/草稿/Review/发布 DTO、ports、6 份嵌入式 JSON Schema、HMI 提案语义校验、草稿纯阶段。
- `src/ManualStudio.Automation`：Provider 重试策略、FrameworkWorkflowAdapter、预算常量。
- 解决方案与项目依赖调整；Data→Contracts/Export；Desktop→Automation(+Contracts)。
- 架构测试解析 csproj：Contracts 只依赖 Core/Assembly/Language；Automation 不引用 Data/Desktop；Data 不引用 Automation/Desktop；无环。

测试：
```
dotnet test tests/ManualStudio.Tests --filter "FullyQualifiedName~AutomationContractTests|FullyQualifiedName~ArchitectureTests"
→ 20/20 通过
```
覆盖：canonical hash 字典序/number/NFC/数组顺序、NodeKey 在 SaveStructure 重写 ID 后仍按路径+指纹定位、契约正反例、未知版本/额外字段拒绝、HostOnly 工具清单。

## 5. T03 存储、迁移与租约

新增表/迁移：
- `AutomationWorkflow`：WorkPackage/Run/Step/ToolInvocation/Checkpoint/TaskEvent、SourceArtifact/Revision/Blob/Evidence、Draft/Revision、ReviewPackage/Decision/FinalApproval/Revocation/HumanVerified、PublicationAttempt/Artifact/SnapshotLink、ElementKnowledgeBinding、OutputRoot。
- `KnowledgeCatalog`、`KnowledgeReleases`：候选、候选决定、知识条目/修订/证据绑定、发布、渠道、预览、知识批准/撤销。
- SQLite 触发器拒绝 SourceRevision/Evidence/DraftRevision/ReviewDecision/FinalApproval/知识修订等的原地更新/删除；PublicationArtifact 的 ExpectedExisting 状态由 CHECK 约束。
- CAS lease/fence：`TryAcquireLeaseAsync`、`RenewLeaseAsync`、`TryCommitStepAsync` 校验 Generation+Fence+取消；过期接管递增 Fence；普通重试不改 Generation。

测试：
```
dotnet test --filter "FullyQualifiedName~AutomationStorageTests" → 6/6
```
覆盖旧 4 迁移库升级保留数据、新库建表、租约接管/旧 worker 拒绝、步骤幂等、触发器/FK、唯一约束、事件顺序。

## 6. T04 来源与证据

新增：
- `SourceStore`：内容寻址 blob（SHA-256、数据根内、禁止覆盖不同内容），同 hash 复用修订。
- `DocxLocatedReader`（Import）：零基 body/paragraph/table/row/cell locator；GridSpan/vMerge 合并单元格不重复文字；同一 image part 多次放置保留多次 occurrence；宏文档拒绝；外部关系/OLE 只记录警告、不访问；文本框/脚注显式警告。
- `SourceParser`：DOCX/DOC/CSV/XLSX/TXT/PDF/图片的 ParsedArtifact 适配；旧 DOC 标注浮动图形/文本框定位限制。
- `EvidenceStore/SourceParser`：append-only evidence、来源隐私过滤、无结果 vs Unavailable 区分。
- `EvidenceFactory/EvidenceChunker/ClaimExtractor`：逻辑行不切断、表头随块、超长逻辑记录整体保留并标记、coverage 显式 omitted/unsupported、电压语义用途未明保持 Unknown。

测试：`SourceEvidenceTests` → 6/6。真实 `人機解释.docx` 解析由 T05 真实测试覆盖（只读、哈希不变）。

## 7. T05 释义源自动整理

新增 `ExplanationParser`（Import）与 `KnowledgeImportService`（Data）：
- 冒号候选、缺标签描述、短标题候选、多语言导航、软件操作表、图片邻接候选、屏幕叙述分别记录；不把候选标为 Approved。
- 等价指纹合并保留全部 locators；同标签不同说明按上下文保留变体（总产量投板/收板/批次）。
- 模板建议只在样例回填全部一致时 `BackfillVerified=true`；改变方向的泛化不生成。
- 同 source hash+parser 版本复用导入运行，不重跑；移动段落保留候选与决定并追加 locator；改变说明 Superseded，删除已决定条目变 DeprecatedSuggested，不硬删。
- 缺标签/图文邻接不伪造 Box/OCR。

实测（只读真实文件）：
- Blocks 2780、ColonCandidates 2587、NormalizedLabels **1967**、MissingLabel 2、Navigation 5、Tables 1、ImageOccurrences **38**、UniqueMedia **37**、SameLabelVariantGroups ≥150；与原初筛基线一致/同量级。原文件 SHA-256 未变。
- 2580 仅是该样本的启发式基线，未写成通用阈值。

测试：`ExplanationParserTests` 7/7（真实用例需 `MANUALSTUDIO_REAL_MANUALS`，实测 1/1）；`KnowledgeImportTests` 3/3。

## 8. T06 知识发布与匹配

新增：
- 版本化知识权威：KnowledgeEntry/Revision/Release/ReleaseEntry/Channel、知识预览/批准/撤销；发布为单事务：权威修订 + 清单 + 活跃渠道 + LabelEntry/LabelPattern 兼容投影。
- `KnowledgeResolver`（Contracts，纯逻辑）：固定发布、scope/context、Exact/alias/pattern；同级不同说明→Ambiguous；更具体候选上下文 Unknown→不回落；相反动作不自动采用；legacy UnreviewedLegacy 可 Unique 但 `CanAutoApply=false`。
- 知识预览/批准/发布人与候选 Review 决定分离；发布要求知识专用批准，不能用手册局部决定或 FinalApproval 代替。
- `ScreenOcrMerger` 改为按位置保留重复 JOG+ 实例，仅合并重叠 OCR 框。
- Legacy 导入：仅保存已知字段（description/aliases/history 放 ParametersJson），不伪造批准/评审人；状态 `LegacyImported`，无 ApprovalId/PublishedBy。

测试：`KnowledgeResolverTests + KnowledgeReleaseTests` 12/12；原 OCR 回归已按新语义更新（同标签不同位置保留，现有 282 本地套件通过）。

**未完成/限制**：
- `AC-K16` 版本化模式尚未把所有旧写入口（LabelService.Save/AddAlias/SavePatterns/Delete、LibraryPack、SeedImporter、HmiService.ApplyTextTable）统一改走知识命令服务；当前未增加 `knowledge.catalogMode` 开关，运行时读取活动发布，但旧 UI 仍可直接保存 LabelEntry。最终不能宣称“无双权威写入”。
- `AC-K19` 别名冲突由发布前应用校验，未建独立 alias 唯一表；SQLite NULL owner 由 NOT NULL+CHECK 阻止，并发 revision 由唯一约束阻止。

## 9. T07 业务草稿与验证

新增：
- `DraftBuildService`（Data）：模板/机型 lineage/模块解析 → 草稿；活动知识发布自动填 HMI；已有手工说明不覆盖，仅生成 NeedsReview diff；持久化不可变 DraftRevision 与 ElementKnowledgeBinding。
- `DraftAssembler`（Contracts.Stages）：NodeKey 复用、HMI 查询、来源/证据引用、变更操作与风险；`ProfileStage` 明确型号映射/电压用途；`DraftValidator` 安全章节 AI 变更、空说明、待确认、HMI 原文变化；`TranslationStage` 仅用已审核译文并校验变量/数字。
- 跨 fence 写入校验：旧 worker 在草稿写入前/事务内被拒绝。

测试：`DraftBuildTests` 8/8。覆盖：已批准唯一知识自动填入并绑定；人工说明保护；legacy 需审；机型覆盖/NodeKey 复用/第二修订；220/380 冲突与人工核实解除；组合型号/TH 映射；安全章节 AI 变更阻断；翻译变量/数字保护。

**未完成/限制**：
- 真实旧手册到章节的自动组装仍以所选模板为主；`ImportService.CreateManual` 的旧手册章节迁移未接入草稿阶段（T13 阻塞项之一）。
- `AcceptEdited` 未实现“编辑后重新生成预览”的完整闭环，Review 服务会明确拒绝该动作，避免批准未反映编辑的旧字节。
- 翻译只做已审核记忆复用/检查，没有真实 MT 新译闭环（无 live 条件）。
- `AC-D02` 的 NodeKey 定位/过期检测与零写入边界已验证（`ManualNodeMap`/运行时 fence），但尚无完整“应用到业务 Manual”的命令在 UI 暴露；发布阶段按草稿生成新手册。

## 10. T08 工作流运行时

新增：
- `AutomationRuntime`：固定 8 步（Ingest/Extract/ResolveProfile/Assemble/ResolveHmi/DraftContent/Translate/Validate），DB step 账本逐 step 提交；租约续期、取消、超时预算、崩溃后跳过已验证步骤、停在 AwaitingReview。
- `FrameworkWorkflowAdapter`：包装已核实的 Framework workflow/checkpoint；版本不兼容拒绝恢复。
- `ProviderRequestPolicy`：401/403/无效/拒绝不重试，429/瞬态有界退避，统一由调用方消耗总预算。
- `HmiProposalValidator`：schema 之上的本地校验（ID 白名单、coverage 精确、UseEntry 不得改已批准说明、证据白名单、伪批准字段）。

测试：`AutomationRuntimeTests` 6/6（完整运行→AwaitingReview、重跑跳过、崩溃后恢复、fence 拒绝、HMI 语义伪造、Provider 策略、框架 checkpoint/版本拒绝）。

**未完成/限制**：真实 provider 的 tools/stream/cancel/usage、未知发布结果 reconcile 的真实链路未测；多章节模型并发上限未在真实模型下测量。`AC-U07` 性能数据未采集。

## 11. T09 UI

新增导航页（保留原 0–7 页和全部高级编辑）：
- 制册任务：任务列表、机型/模板/编号、来源添加、一次启动、阶段与问题、准备审核。
- 统一审核：操作/风险/问题、候选 DOCX 列表与打开、低风险批量接受、人工视觉核验记录、确认并生成 Word。
- 知识源：从任务来源选择释义 DOCX、导入候选、逐组接受/拒绝、准备/批准/发布知识版本。

测试：新增无头 UI 冒烟 `Automation_task_page_runs_and_opens_single_review_workspace` 1/1；原 UI 冒烟/全套非 Slow 282 通过（真实窗口 Slow 另列）。**人工视觉验收未执行**。

## 12. T10 审核产物与持久发布

新增：
- `PrepareReviewAsync`：按草稿渲染并导出各语言 DOCX 到 durable staging；记录每份字节 SHA-256、大小、renderer identity、每文件 QA（无渲染引擎时 `Unavailable`，不伪造页面通过）；预生成清单/发布计划/包 hash；不把 UI「待审核」写进 DOCX 字节。
- 人工视觉核验：必须提供候选文件真实 SHA-256 列表 + 方式/说明，才把 QA 改为 `HumanAttested` 并更新包 hash；已有审核决定后禁止补签。
- `ManualFinalApproval` 与 `PublicationAttempt` 专用类型；操作集合、package/manifest/plan/QA hash 全部绑定；AI/局部 Accept/Reject/旧/撤销批准不能建 attempt。
- 发布：Review 包 → 唯一 attempt（幂等键）→ DB 事务创建 Manual/模块/节点/正式快照 + attempt DbCommitted → 文件阶段逐文件校验已审 hash、拒绝已存在不同字节、复制确切字节 → Completed 才在正式状态可见；恢复只读账本，不重跑 AI/导出。
- 恢复：`ReconcilePublicationAsync` 支持 DB commit 后崩溃、文件已复制未记账、最终文件已存在同 hash 等场景；旧/新冲突保留两份并 RecoveryRequired。

测试：`ReviewPublicationTests` 4/4（无视觉门禁拒绝、人工确认后发布字节等于交付字节、重复确认同 attempt/同快照、篡改已审文件拒绝、现有目标不同字节拒绝、恢复完成）。
**未完成**：`AC-P11` 真实页面视觉验收 **NotRun**（无 Word/LibreOffice 渲染和人工检查）；`AC-P04` 无 DB commit 前对应 UI 级崩溃注入测试；`AC-P08` 文件锁/回退失败只覆盖部分路径；正式列表当前仍主要读 ManualSnapshot，未完全改成“只显示 Completed attempt”。

## 13. T11 可选 Embedding

**NotRun / 未实现（可选）**。关闭时精确/模板/关键词主链完整可用；`EvidenceStore.QueryAsync` 对 semantic query 明确返回“语义检索未启用” note，不伪装成无匹配。未做向量索引/召回评测/失效。

## 14. T12 备份 v2

新增：
- Format 2 全量备份：DB（SQLite backup API）+ assets + `workflow/`（sources/staging/blobs/publications）；`manifest.json` 逐文件 path/length/SHA-256/category。
- 恢复先完整暂存/哈希校验；v2 manifest schema、重复条目、路径穿越、额外文件、长度/hash 不一致均在切换前拒绝；DB 完整性/迁移版本检查保留；workflow 目录整体安全副本，回退失败保留安全副本；恢复后 Running/Publishing/AwaitingReview 任务置 Paused，不自动外发/发布。
- v1 备份仍可恢复 DB/assets；缺失 workflow 明确为空，并把目标旧 workflow 移到 `manualstudio.before-restore-workflow-*`，不虚构新文件。
- 自动每日备份仍是 DB-only，**不是含新附件的异机灾难恢复**，本报告和 README 明确说明。

测试：`BackupV2Tests` 3/3 + 原 `BackupTests` 7/7 = 10/10。
**未完成**：AC-M06 清理/归档执行器（当前只有保护原则，未建自动清理命令）；v1 升级链只测了构造 v1 包，未覆盖每个历史应用版本。

## 15. T13 真实全链路与人工验收

**未完成/Blocked**。已具备的真实证据：
- 三份真实样本哈希一致；
- 真实释义 DOCX 解析锚点通过；
- 两份改机型旧手册的既有参照导入/改型回归（原测试套件）通过。

阻塞/缺失：
1. **无真实 AI 凭据**：不能执行 A01/A02/provider 全链路；不能宣称 AI 起草/翻译质量验收。
2. **无真实页面渲染引擎**（Word/LibreOffice 自动渲染不可用）：P11 仅由人工在 Word 打开后按哈希确认；当前无人执行，P11 NotRun。
3. **无人工业务 Review 记录**：AC-U01/U02/U04/U06/U08 未执行。
4. 草稿组装仍以模板为主，尚未把两份真实旧手册章节自动映射为整本草稿；需要补齐 T07 的 reference-manual 组装阶段。

因此不能把项目标记为“完整交付”。

## 16. T14 构建与交接

已完成：`dotnet publish` + `build\publish.ps1` 生成 `dist\ManualStudio-1.0.0-win-x64(.zip)`；隔离安装、首次启动迁移、卸载、覆盖升级冒烟通过；zip SHA-256 与依赖版本见 `FINAL-REPORT.md`。压缩包 227.8 MB，app 612 MB。

完整套件（含 Slow、真实样本）：290 总计 / 288 通过 / 0 失败 / 2 跳过（Google live）。

未完成：安装复制失败注入；因 T13 未完成，项目整体不标记为完整交付。实验项目 `out/agent-framework-spike`、`out/docx-inspect` 已删除。

## 17. 本轮实际修改文件（概览）

- 新增工程：`src/ManualStudio.Automation.Contracts`、`src/ManualStudio.Automation`。
- Data 新增：`Automation/`（实体、DbContext 分区、TaskStore、RunRepository、SourceStore、SourceParser、EvidenceStore、DraftBuildService、AutomationRuntime、WorkflowBlobStore、BackupV2）、`Knowledge/`（候选、导入、发布）、`Publication/`（DraftRendering、ReviewPublicationService）；3 个迁移 `AutomationWorkflow`、`KnowledgeCatalog`、`KnowledgeReleases`。
- Import 新增：`Automation/DocxLocatedReader`、`ExplanationParser`。
- Contracts 新增：Common/Jobs/Sources/Knowledge/Drafts/Review/Publication/Providers/Ports/Identity/Schemas/Stages/Validation。
- Export/Ocr 修改：OCR 重复实例保留；Data 引用 Export。
- Desktop 新增：三个 ViewModel + 三个 View；AppServices 服务装配；主导航追加 3 页。
- 测试新增：AutomationContract、Architecture、AutomationStorage、SourceEvidence、ExplanationParser、KnowledgeImport、KnowledgeResolver、KnowledgeRelease、DraftBuild、AutomationRuntime、ReviewPublication、BackupV2、UI 自动制册冒烟；原 OCR/Diagnostics/Backup 断言按新语义更新。
- `out/agent-framework-spike`、`out/docx-inspect` 为实验资源，未进入产品/发布包。

## 18. 验证命令汇总

```powershell
dotnet build ManualStudio.slnx
dotnet test tests/ManualStudio.Tests --filter "Category!=Slow"   # 282/282
dotnet test tests/ManualStudio.Tests                             # 见 FULL 结果
MANUALSTUDIO_REAL_MANUALS=<dir> dotnet test --filter FullyQualifiedName~ExplanationParserTests.Real_explanation
powershell -ExecutionPolicy Bypass -File build\publish.ps1
```
