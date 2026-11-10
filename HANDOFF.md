# 项目踩坑记录

## 界面精简与对齐（2026-11-09）

- 六章章名与默认书名属于手册内容，必须是繁体（`SixChapterManualService.ChapterTitles`、`ManualTitles.Default`）；此前写成简体，直接进入 zh-TW Word 标题。界面上的章节选择标签（LibraryViewModel）仍用简体。已有手册存的旧章名不自动改写，校对会报 `review.simplified`。
- 工作台只保留节内「完成」保存；手册信息在「手册信息 ▾」里单独保存。目录 ⚠ 只标 `ReleaseRules.Blocks` 的问题，提醒类只进检查结果。生成 Word 被挡时只提示并展开检查结果（`IsIssuesExpanded`）；用户明确不要草稿版，界面不提供草稿导出。
- 简繁转换一律用 OpenCCDotNet（`ChineseConverter.ToTaiwan`），不要手写对照表。启动时 `LegacyTitleUpgrade` 把手册名称、顶层章节标题、`manual.chapter.*` 记录和本册清单标题中残留的简体转繁体，`{變數}` 与「…」保持原样；默认书名中的机型名称也经同一转换。
- 统一样式在 App.axaml：`TextBlock.status`、`Button.danger`、`Border.save-bar`、多行 TextBox 顶对齐；字级只用 12/13/14/16/20。状态文字不要再写死 `#2563EB`。维护页的长表单用底部固定保存栏。
- Semi 的 Expander 会给内容加 16px 内缩，放卡片会和上方卡片错位；设置页「翻译与大模型」改用 ToggleButton 控制显隐。TreeView 要禁用横向滚动，长章名才会换行而不是被截断并多出半截滚动条。
- 章节节点本身没有正文，文字只能写在其下的「节」（模块）里。新六章手册的第2–4章是空章，原先「调整」只打开章名编辑，员工无处写正文。现在空章在正文里显示「＋ 写正文」，章节编辑器有「在本章新增一节并写正文」，新增一节只问标题（默认 Text 类型，不再让员工选模块类型）并直接进入原位编辑。
- 释义页的四个子页签改为 Carousel + 「进阶工具」菜单（`ShowTabCommand`），`TabIndex` 语义不变。
- 界面已移除：工作台的「记为此机型默认」（维护页「机型常用章节」是唯一入口）、「生成草稿 Word」（用户不需要草稿版）、「另存为章节模板」及新建时「改用已保存的模板」、目录调整里的升/降级、与共用内容对比、改为本册独有；章节内容页的「更多」只剩删除，改为直接按钮。对应 ViewModel 命令保留供测试与旧数据使用，不要据此重新加回界面。
- `CaptureTests.A_real_window_is_captured_read_and_clicked` 仍点击导航里的「机型」，而导航自六章工作台起只有「手册／维护与配置」，此测试需要改为先进入维护页再点「机型资料」。

## 员工入口与共用内容维护简化（2026-11-09）

- 章节页移除键/排序/条件表达式/整库维护，仅保留按机型解析的预览、修改、适用范围、备注和历史；Spec类型转去填写机型参数，避免在共用规格模板写死单机参数。新建按章节选内容形式，不要求员工选ModuleType。
- `AutomaticFieldText.Restore`按位置保护自动填写项，禁止按值全局替换；共享编辑保留字段，改值/删除/歧义会拒绝保存，避免某台设备参数写入共用库。限定文本/字段/DP工作量。工作台本册编辑保持原行为。释义group在UI显示当前机构，保存恢复原令牌。
- 机型功能为勾选并保留未知/含空格标签原名，可新增其他功能；系列和基础机型折叠。标准释义默认选第一项、次要字段和正则规则收起，历史投影只读保留。
- 维护Tab索引现在只有0–4，OCR改用`MainViewModel.OpenOcrTool()`，设置内有入口及返回。共用内容包导入/导出移到设置。不要再用旧SelectedIndex=5。工作台主操作为上传画面/上传清单/检查手册/生成Word。
- PendingEdits在可保存页面选放弃时也调用DiscardPending；机型、释义、章节、设置分别恢复快照。默认绑定中的内容不可删除或改范围排除已用机型；固定六章默认内容不可直接删除/移出共用范围。已有手册的版本锁定不变。
- 常规回归454项通过，1项可选样本跳过；另有布局与界面流程验收。共享字段/范围保护、历史恢复、参数导航、功能勾选、统一检查及OCR入口/返回均有实际持久化和UI测试。截图位于`out/simplified-maintenance`、`out/layout-alignment`。

## 布局对齐与宽窗自适应（2026-11-09）

- 维护子页统一16/12/16/16边距，表单标签居中；机型与公司资料采用120标签列，去除状态横向StackPanel导致的溢出。下拉框与输入框按字段列拉伸。
- SettingsView按自身可用宽度1100切换单列六卡/双列三行，SizeChanged仅重排现有控件，不能重建导致输入丢失；RowDefinitions同步调整，避免空Auto行留间距。
- 移除设置/机型/释义/工作台预览等固定最大宽度；新建表单与机型常用章节按剩余宽度分配，保留必要的最小导航列。预览按窗口宽度换行，Word仍使用原模板纸张排版。
- `LayoutAlignmentTests`覆盖980/1440/1920三档、表单中心线和左右边界、宽窗空间利用率及缩放时未保存输入，截图和结果位于`out/layout-alignment`（AI/OCR内容为布局测试样例）。另7项相关界面交互测试通过。

## 员工制册使用实际文字与普通表单（2026-11-09）

- 新建名称按机型自动填实际设备名称/型号，人工改名切换机型时保留；其他模板/旧手册入口收进更多选项。旧手册列表与信息表单解析历史名称，读取不自动重写数据库。
- 工作台调整显示实际参数，ModuleEditor保留来源与显示快照：未修改块/标题恢复来源；表格用唯一静态首列标签定位，保留未改参数单元格关联，不能按相同值全局替回字段。未安装选项的块在调整时隐藏但保存时保留。
- 设备参数、公司资料使用固定标签与值输入框；自定义项可命名。旧手册单一型号直接预填目标代码，多型号仍逐项核对。内部字段机制保留，员工不需填写大括号表达式。
- 验证包含选择机型/自定义名称、旧名称显示、正文与单元格调整、参数更新后重新生成Word；截图与实测DOCX位于`out/plain-manual-workflow`。常规回归430项通过、1项可选样本跳过。

## AI连接测试不得用生成的自我介绍判断模型（2026-11-08）

- 原测试要求生成`model=你的模型名称`，导致deepseek-flash回复正文自称Claude时被直接显示。该正文不能作为模型身份依据；连接测试现只要求`ok=true`，分别显示请求模型与ChatResponse.ModelId，缺失时明确未提供，不同则提示核对映射。
- 测试使用独立短提示，不混入制册规则；严格检查布尔ok值。保存校验失败时停止请求并清除旧成功提示，避免实际测试旧配置。AI日志同步记录接口返回标识。
- 429项常规回归通过、1项可选样本跳过。显式启用`MANUALSTUDIO_TEST_CONFIGURED_AI=1`的本机配置实测通过：请求deepseek-flash、响应标识deepseek-flash；只发送连接测试JSON，不发送手册内容。

## 维护页面归属与预览（2026-11-08）

- 维护页职责改为「章节内容」按六章维护共享资料、「机型常用章节」为新手册选择第2/4章默认内容。章节资料默认预览，归类/底层字段/条件/历史收起，不再按Text/Image等技术类型推断章节候选。
- `ManualChapterCatalogService`用`module.chapter.{id}`存明确归属，支持BaseModuleId继承；未知文字/图片保留未归类，不擅自归入动作或故障。归类不升正文版本，已绑定模块及其派生模块改类需先解除受影响绑定。
- 每册私有内容（manual.、six.spec.、.local.）默认不进入共享列表，历史显式绑定例外。候选与新建同时检查机型范围、模块条件和真实章节，旧错绑明确提示后略过，不自动修改历史手册。
- 1440与980宽度截图位于`out/maintenance-organization`；验证包含常用章节保存、新手册带入、切换机型/章节/维护页签的保存与取消、归类不升正文版本及高级条件保存。
- 模块库包及种子支持可空Chapter字段，旧包不覆盖本地归类，0代表明确未归类；导入预览不写数据库，绑定冲突保留本地归属并明确提示。最终常规回归423项通过、1项可选样本跳过；另两项慢速界面冒烟通过。

## 清单统一上传（2026-11-08）

- 用户进一步确认Excel清单只有一份，上传菜单现为「Excel清单」，不再要求选择机构件/电料分类。整份工作簿清单按工作表顺序写入第六章，保留源顺序、料号和重复项。
- `ImportWorkbook`单事务替换当前第六章已有Bom模块，兼容此前两槽上传数据；重复上传不会追加重复清单。未识别表头的工作表提示人工核对。4项针对性测试通过。
- 用户已明确允许构建文件被项目进程占用时关闭当前项目窗口，完成后重新启动。正常关闭并确认退出后操作，核对准确进程路径。

## 工作台预览内调整（2026-11-08）

- 用户要求取消独立编辑页，默认只展示目录和连续正文。当前工作台已移除编辑/预览页签，按章节在正文原位置展开轻量调整，保存或取消后回到正文。模块库、结构工具与检查结果默认折叠。
- 目录定位不能替换正在调整的Editor，保存前仍需处理保存/放弃/取消。SaveStructure会重写NodeId，正文包装必须在Rebuild后重新建立，不能复用旧RenderedSection作为写入目标。
- 表格预览改为真正的DataGrid，内联编辑按单元格操作。TableBlockViewModel.SetCells保留字面竖线、换行、原有条件/列宽，并兼容无表头表格。正文纸面在暗色主题下仍使用浅色作用域以保持可读。
- 验收截图与内联修改后Word位于`out/preview-workbench-acceptance`；新版程序位于`out/preview-workbench-build/bin/ManualStudio.Desktop/debug_win-x64/ManualStudio.exe`。常规回归412项通过、1项可选样本跳过，最终3项专项验证原位保存/取消、单元格与无表头兼容及暗色显示。

## 第一期六章中文半自动制册（2026-11-08）

- 用户确认日常拼接、修改、图片/Excel上传、冲突检查、Word导出在一个工作台完成，维护与配置单独入口。翻译不在本期制册步骤中。
- 新建默认六章，第2/4章可在维护页按机型分别绑定多个共享模块。当前导航只有手册与维护与配置，旧八菜单索引已失效。已保存的其他章节模板仍可在折叠选择中使用。
- 本册清单用`ManualChapterImportService`只替换指定小节，Excel料号保留显示格式、顺序及重复项。缺料号有内容行应提示源行，不能静默丢弃。同机型共享模块的本册编辑也要写独立副本。
- CSU-713B实际验收读取用户原.doc，使用其两张表生成测试Excel，再导入423行机构件和54行电料，第三章保留17张原图片。样册仍有源文中的旧型号和电压用途问题，输出为草稿。原始独立Excel与真实AI端点质量另行验收。
- 实测样册、Word渲染PDF和界面截图位于`out/six-chapter-acceptance`，当前可运行版本位于`out/six-chapter-build/bin/ManualStudio.Desktop/debug_win-x64/ManualStudio.exe`。

## 当前产品范围：移除四个流程页面（2026-11-04）

- 用户当前不需要「制册任务、统一审核、知识源、待确认」；已删除其Views/ViewModels、MainViewModel专用入口及AppServices自动制册装配，不要根据历史实施计划重新加入。
- 当前导航固定为手册/机型/模块库/术语库/翻译/人机画面/设置/OCR校准，OCR索引为7。旧8–11页索引不再有效。
- 翻译作业仍使用Automation.Contracts；历史知识匹配、备份/数据库兼容仍需保留底层数据结构。删除集中页面不等于删除OCR低置信标记、AI草稿或正式导出完整性门禁。
- 400项常规测试及主界面流程测试通过；新导航截图在`out/ui-snapshots/导航移除模块.png`。旧用户窗口未被自动关闭，新版位于`out/hmi-region-build/bin/ManualStudio.Desktop/debug_win-x64/ManualStudio.exe`。

## OCR 分块默认原尺寸（2026-11-04）

- 用户反馈3倍近邻放大仍显模糊、看起来不像原图。原图导航条只有475×38，单块约81×38；近邻放大会暴露像素，不能称为增加清晰度。
- 校准页和查看窗口现默认100%原尺寸；查看窗口允许手选200%/300%/400%，不再自动3倍或4倍。导出仍是原像素PNG，7项针对性测试已核对ROI像素、默认尺寸、倍率切换和导出。

## 英文小字模型与清晰预览（2026-11-04）

- Sdcb 本地包虽暴露 EnglishV5 API，当前安装包并未包含对应模型资源；已获用户同意，随项目加入 `data/ocr/en-v5` 官方固定版本模型，文件哈希见 `source.json`。
- 新英文模型是 PIR JSON；本机直接用旧配置创建 predictor 会触发原生异常。`VerifiedEnglishModel` 必须先校验三文件哈希、从内存加载，并显式开启 `NewIREnabled` 与 `NewExecutorEnabled`。模型缺失/哈希失败回退原识别；`InvalidDataException` 不继承 `IOException`，必须显式捕获。
- 模型 JSON/YAML 同样参与哈希，`.gitattributes` 将 `inference.*` 设为 binary，避免 Windows 换行转换破坏校验。
- 小图预览用原 Bitmap 的整数倍率近邻显示，原 PNG 不放大、不重绘；数字二次识别保留初次值供 Review。原图时间按本次像素核对为15:40，不能把旧OCR的15:48当期望值写回。
- 真实推理、1px偏移、缺失/损坏回退、清晰放大弹窗及导出共26项相关测试通过；效果见 `docs/implementation/OCR-PRECISION-2026-11-04.html`。

## HMI 控件切分与真实 OCR（2026-11-04）

- 导航条按控件边界裁切，不能把文字连通域或OCR行当控件；日期/时间多行属于同一分块。`samples/hmi-navigation-strip.png` 应得到6块，边界由像素检测，不硬编码数量。
- 保存原尺寸PNG供预览/导出，放大图只用于识别；`HmiRegionSegmentationTests`逐像素核对裁图。高模型分数也可能错读日期，非法值只提示人工核对，不自动篡改原文。
- 多个真实Paddle用例并行初始化会触发原生Interface重复注册；新增用例使用禁止并行的集合。不要把初始化异常当成识别准确度失败。
- 已打开的ManualStudio会锁默认输出DLL；本次使用`out/hmi-region-build`隔离构建，未关闭用户窗口。真实OCR/界面/PNG导出结果见`docs/implementation/OCR-REGION-ACCEPTANCE-2026-11-04.html`。

## 同运行接管与局部重写身份（2026-11-04）

- 新 generation 与同 run 接管不是同一测试。`87cbd88` 已挡住普通取消和新代次迟到内容，但同 run 的旧 FenceToken 仍能写草稿，随后旧 worker 的无条件失败收尾还会污染当前任务状态；业务写入与收尾都必须核对 fence/lease。
- 局部重写不能把旧审核包 OperationId 与重新 Assemble 后的新 ChangeOperationId 比较。应固定原修订与 NodeKey，保留原文；拒绝已有正文的改写必须恢复 before，不能按“新建空模块”清空。
- 草稿翻译已改走 SegmentTexts；验证应使用可翻译中文，纯大写技术标识被跳过不是正文漏译。当前桌面已显式准备重写后的审核包，不再沿用旧的缺包结论。
- 详细修复状态与隔离证据见 `docs/implementation/CODEX-RECHECK-2026-11-04.html`。真实模型、桌面全流程和 Word 视觉验收另行证明。

## 自动制册适配器与完整流程复核（2026-11-03）

- `IWorkflowAssistant` 替身调用成功不能证明生产适配器使用了任务资料。曾出现仅读取机型 `MachineDocuments`、未接任务证据与章节键的缺陷；`87cbd88` 已接任务资料和安全键，后续仍须验证发送策略在实际调用前生效。
- `DraftRendering.Manual` 的 ModuleId 是临时身份；曾因交给使用 `EfModuleStore` 的普通翻译服务而漏掉草稿正文。`87cbd88` 已改用同一草稿内容源收集 SegmentTexts。
- 重写验收必须检查要求进入执行、正文改变、新审核包创建；仅检查新 generation 启动不够。取消验收须检查零迟到业务写入，不能只看任务状态。
- 候选 locator 去重必须包含 `SourceRevisionId`，增量删除须移除旧来源修订。已有值的机型变量变化也要纳入审核包失效检查，不能只测试缺失变量后来补值。
- 本轮可重复证据及逐项状态见 `docs/implementation/CODEX-RECHECK2-2026-11-03.html`；`out/codex-ai-review-probes/observations-20261103-round2.json` 为隔离探针结果，不是真实模型或 Word 视觉验收。

## 真实改机型样本不能统一替换所有型号和电压（2026-11-02）

- 双机型样本同时出现 `CSL/UF-2200HD`、`CSLF-200HD`、`CSUF-200HD`，应分别对应组合机型、上/下料设备；不能一律替为同一个 `{型號}`。另一份的 `CSLR-6606(TH)` 必须把后缀纳入整体，否则改型后残留 `(TH)`。
- 两份安全说明均写 AC220V，而规格写 380V。无法仅凭手册判定其用途；整篇识别到不同电源/气压值时保留原文并插入待确认提示，禁止用已有机型变量静默覆盖。
- `VariableDetector.Apply` 必须在结构全部建成后执行，并包含章节标题；BOM 和 HMI 原始标签不替换。真实样本测试由 `MANUALSTUDIO_REAL_MANUALS` 指定目录，只读原件并核对哈希。
- 参照导入的图片在预览期仅保存在内存；确认生成才保存实际使用的图片。映射不完整或源文件/配置发生变化时不能继续生成。

## 发行快照与渲染期字段（2026-11-02）

- `ScreenElement.TranslatedLabel` 不属于可复用模块的持久内容，普通模块 JSON 会忽略它；直接序列化 `RenderedManual` 曾使外语发行记录丢失画面译名。
- 快照必须走 `ManualSnapshotContent`，它额外保存并恢复 `screenLabels`。旧快照仍可读取，但当时没保存的译名不能凭当前翻译记忆推算为历史原文。
- 对应回归：`ManualIntegrityTests.Released_screen_labels_survive_database_snapshot_and_word_reexport`，包括英、泰、越实际 DOCX 再导出。

## 当前 xUnit 不支持动态跳过异常（2026-11-02）

- 现有 xUnit 2 与 VS runner 组合会把 `SkipException.ForSkip` 当作失败，错误文本带 `$XunitDynamicSkip$`。
- 可选外部/桌面测试使用发现阶段的 `FactAttribute.Skip` / `TheoryAttribute.Skip`。不要用直接 `return` 冒充测试已执行。
- Google 测试标记 `Category=External`；本地完整验证可排除该类。真实窗口测试只操作本次创建、PID 匹配且数据目录隔离的 ManualStudio 实例。

## 旧 Word 的相邻表与续表（2026-11-02）

- 原样本故障表拆成序号 1–6 和 7–9 两个相邻表；只按列数合并会误合并独立表，完全禁止合并又会破坏该样本。
- `MergeSequentialTablePages` 仅在同列数、首表含非数字表头、后表从严格连续编号开始时合并。相同表头不是续表证据。
- 回归同时保留真实样本、连续编号续表和同/异表头独立相邻表。

## Word 文本框测试必须使用有效结构（2026-11-02）

- 把 `TextBoxContent` 直接放在 `Run` 下，重新打开后会成为未知节点，不能测试真实文本框行为。
- 夹具使用 `w:pict → v:shape → v:textbox → w:txbxContent`，先重新打开并用 `OpenXmlValidator` 验证，再执行翻译。
- 正文段落只读写最近段落祖先属于自己的文字；文本框和脚注保持原样，避免外层段落吞入或清空内嵌文字。

## 文件与数据库回退不能清掉恢复副本（2026-11-02）

- 多语言发行先暂存全部文件，发布时保留旧文件，随后调用 `CreateSnapshots` 单事务记录全部语言。回退逐项执行；某项失败时保留恢复目录并报告路径。
- 备份恢复的旧库安全副本使用 SQLite backup API，不能只复制主 `.db` 而漏掉 WAL 提交。同名冲突图片另存安全副本。
- 对应回归包含文件锁、快照写入失败、WAL 旧库提交和回退失败保留备份；清理逻辑不得删除唯一旧副本。

## AI 自动制册：审核绑定到确切字节（2026-11-02）

- 审核包必须先导出候选 DOCX，记录每份字节 SHA-256、大小、renderer identity 和 QA；批准与发布只能提升这些字节。发布阶段不得重新调用 DocxExporter 生成另一份文件。
- 无自动渲染引擎时 QA 必须是 `Unavailable`；人工在 Word 中实际打开候选文件后，用真实文件哈希记录 `HumanAttested`，才允许最终批准。包 hash 会因 QA/准备清单变化而变化，已有审核决定后不能补签（必须重新准备/审核）。
- `ManualFinalApproval` 只能由宿主“确认并生成 Word”命令创建；`KnowledgeReleaseApproval` 是另一种独立类型。Reject、局部 Accept、旧 package 或已撤销批准都不能建立 PublicationAttempt。
- 发布账本与文件系统不是一个事务：先单事务写业务手册/快照和 `DbCommitted`，再逐文件复制并记账，最后才 `Completed`。恢复只读账本和已审 blob，不重跑 AI；目标已存在不同字节时保留两份并进入 RecoveryRequired，不能覆盖。

## 草稿、NodeKey 与知识投影（2026-11-02）

- `ManualNode.Id` 会被 SaveStructure 重写；草稿变更目标必须用 NodeKey + 快照路径 + 内容指纹。内容变化即 Stale，零写入。
- 草稿只自动填写空的 HMI 说明；已有手工说明不覆盖，只生成 NeedsReview 差异。安全章节的 AI 变更必须 blocking。
- 程序集与写入在活动 lease/fence 下；旧 worker 即使算完也必须被 fence 检查拒绝，不能把迟到结果写入当前草稿。
- 版本化知识发布是单事务：entry revisions + release list + active channel + LabelEntry/LabelPattern 兼容投影。当前旧编辑路径尚未全部收口，不能声称只有一条写权威。

## 重复 HMI 元件与释义解析（2026-11-02）

- OCR 合并不能按 `LabelKey` 全局去重：同画面两个 JOG+ 在**不同位置**是两个实例；只有重叠的 OCR 框才算同一识别。原回归断言已按新语义更新。
- 人機解释解析统计是该样本的启发式基线（约 2580 冒号候选/1967 标签/164 同名变体/37 媒体/38 放置），不是所有文件的阈值。缺标签、组标题、多语言导航、软件设置表、图片邻接都只是候选；不得伪造 Box/OCR 或批准状态。
- 同 source hash+parser 版本复用导入；移动段落保留决定并追加 locator；说明改变 Superseded；删除已引用条目变为 DeprecatedSuggested，不硬删。

## 备份 v2（2026-11-02）

- 全量备份包含 DB、assets、workflow 中来源/草稿 staging/QA/发布恢复材料，另写 `manifest.json`（relative path/length/SHA-256/category）。恢复前验证清单、重复/穿越路径、长度与 hash、DB 完整性/迁移版本；workflow 目录整体替换并保留安全副本。
- 恢复后 Running/Publishing/AwaitingReview 任务改为 Paused，不自动外发/发布。v1 备份只能恢复 DB/assets，workflow 明确为空，目标旧 workflow 移到安全目录。
- 自动日备份仍只有 DB，不是含附件的异机灾难恢复。
