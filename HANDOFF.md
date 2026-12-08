# 项目踩坑记录

## 1.1.1 体验优化、并发写事务加固与 CI（2026-12-07）

- **长表防抖同步**：`TableCellEditorView` 击键仅标记 `Owner.MarkDirty()` 并重置 150 ms 计时器，避免 400+ 行 BOM 表每次击键全表深拷贝；`TableBlockViewModel.Build()` 会先调用 `FlushPendingViewEdits`，确保任何保存/导出/单测路径零延迟拿到最新单元格文本。
- **SQLite `BEGIN IMMEDIATE`**：`SqliteImmediateTransactionInterceptor` 通过 `SqliteConnection.BeginTransaction(level, deferred: false)` 发出 `BEGIN IMMEDIATE`，使多窗并发写真正走 `busy_timeout = 5000` 排队，不再在读升写时瞬时抛 `SQLITE_BUSY`。
- **取消与菜单体验**：补齐 `LabelsViewModel.Audit`、`MachinesViewModel.AddDocuments`、`OcrAccuracyViewModel.RunOcr/LoadImageBytes` 的 `CancellationToken` 与界面「取消」按钮；新增 `FlyoutBehavior.AutoClose`/`KeepOpen`；新增 `.github/workflows/ci.yml`。

## 1.1.0 架构升级、全面审计修复与收尾（2026-12-07）

- **数据库外键/索引迁移与 WAL**：`20261207081119_AddForeignKeysAndIndexes` 在重建表前先清理悬空外键（含 `Machines.BaseMachineId`、悬空 `SeriesId`/`MachineId` 降级为 `Builtin`、自环 `ParentId`、`Snapshots`/`ManualNodes`/`MachineDocuments`/`ModuleRevisions` 孤儿），确保老库升级后 `PRAGMA foreign_key_check` 为空。`ConfigureWal` 会核对 `PRAGMA journal_mode = WAL;` 返回值，仅确认进入 WAL 才设 `synchronous = NORMAL`。
- **资产 GC 仅限手动触发**：已删除后台 `AssetGcScheduler`，保留设置页手动按钮「清理无用图片」，先 `Preview()` 再弹窗二次确认后执行 `Collect()`。扫描器会只读检查 `<data>/backups/自动备份-*.zip` 中的近 7 日数据库备份，避免清理掉自动备份依赖的旧图片；`AssetStore` 与 `ImportService` 复用已有内容哈希图片时会 `Touch` 时间戳，避免命中 24 小时边界。备份、恢复、手动 GC、库包导入通过 `DataMaintenanceGate` 串行化。
- **内联 `{變數}` 胶囊与共用字段确认**：`MarkdownTextBox` 直接以可点击原子胶囊渲染 `{變數}`（`FieldPillGenerator` 共享静态 `HandCursor` 避免句柄泄漏）；共用正文允许删除胶囊，但 `ModuleEditorViewModel.RemovedSharedFields` 会在 `LibraryViewModel.SaveCoreAsync` 与 `WorkbenchViewModel.PersistEditorAsync` 弹出二次确认；章节库正文与胶囊填值通过 `LibraryService.SaveWithFields` 单事务提交。注意 `{   }` 空白大括号校验正则必须用 `\{(?=[ \t]*[^\s{}])([^{}\r\n]{1,40})\}`（`\S` 会误匹配 `}`）。
- **图片 EXIF 自动旋正与脱敏**：用户入库路径（`AssetStore.Import`/`ImportBytes`/`ImportBytesAs`、`ImportService.StorePicture`）调用 `ImageNormalizer.NormalizeForStorage` 自动旋正并剥离 JPEG APP1/APP13/COM 与 PNG `eXIf`；老库未归一化旋转图由 `ImageInfo` 与 `CalloutRenderer` 透明旋正。`LibraryPack.Import` 刻意不做字节重编码以保持跨机同步与种子资产的字节一致性（仍保留 `ValidateBytes` 与 `Touch`）。
- **桌面端与清理**：修复 `TableCellEditorView`/`TablePreviewView` 在 `DataGrid` 虚拟化回收行时的错行串写、`DebouncedText` 空值初态未挂钩与卸载丢输入、`MainViewModel`/`MaintenanceViewModel` 在途任务期间禁止切页；移除无入口 `HmiCaptureView`、工作台禁用占位语言标签（`OtherLanguages`）、十余个无按钮旧命令、根目录 `verify_doc*.py` 及 11 个已合并本地分支。
- **安装脚本加固**：`uninstall.ps1` 在目录被占用失败时同时保留 `.manualstudio-install` 与 `uninstall.ps1` 以便重试，`build/test-installer.ps1` 已新增锁定文件重试卸载回归；`publish.ps1` 默认拒绝脏树并自动生成 `.sha256` 与 `release.json`。

## 原生发行验收中的可选输入与构建配置（2026-11-17）

- 「新增一节」留空作为本章正文必须走 `AskOptionalTextAsync`；通用 `AskAsync` 仍拒绝空白。只用 AutoDialogs 返回空字符串不能证明真实弹窗允许空值，`DialogServiceTests` 已直接打开真实 Avalonia 模态窗点击确认覆盖此路径。
- 发布还原使用 Release 的条件依赖，随后 Debug `--no-restore` 可能缺 `WithDeveloperTools`。发布后的相关回归使用 `-c Release`，或先按 Debug 重新还原；不要改代码绕过条件依赖。

## 审查修复后的保存与确认边界（2026-11-16）

- 手册写入用 `ManualWriteGuard` 检查加载时的 `UpdatedAt`；共用正文变化也使其他引用手册失效。导入、章节库更新后，继续编辑前重新加载，不能用旧手册树覆盖新状态。失败时 `ManualObjectState` 恢复节点身份，UI 仍保留未保存输入；不要提前更新编辑器的保存基线。
- 工作台正文与直接填写的字段通过 `SaveSharedContent`／`SaveNodeContent` 同事务提交；字段按手册、机型、公司归属处理。不要恢复成先 `Library.Save`、再单独写字段的两步流程。
- 第3/6章定位使用 `manual.chapter.<manualId>.<number>.node`，节点重建时一起更新；旧名称歧义或目标已删除时让用户明确选择，不能按同名或位置猜测。
- OCR 未定位的旧按钮保留说明并置 `NeedsReview`，正式发行会阻断；AI 草稿用文字【待確認】表示，不额外覆盖独立 OCR 标记。批量确认仅清 AI 文字，逐行「已核对」才清 OCR 标记。换图清旧裁图引用，历史图片文件保留。
- UI 假模型必须响应实际请求的 `elementId`；仅返回标签只兼容唯一标签，不能用同名按钮的返回顺序代替身份。
- 当前 .NET 的 ZIP 流会按目录声明长度截断输出；输入预算回归同时检查 ZIP 实际可见长度和未受框架截断的原始流超额，不假定还能从 ZIP 流读到被框架隐藏的额外数据。

## 拿掉待检查栏（2026-11-15）

- 用户：检查提示直接在正文体现，不要右栏。检查结果改放在各节标题下（`ShowProblemsInPlace`），整本的问题放在正文上方；「下一处 ↓」按文档顺序走 `SelectedIssue`，沿用原来的定位与滚动。操作按钮移到标题行，否则资料标签被挤成三行；状态文字限两行，否则把进度标签撑高。

## 【待填】可直接选中改写（2026-11-15）

- 用户反馈「不能选几个字一起改」：共用段落保存时 `AutomaticFieldText.Restore` 要在改后的文字里找回每个字段的显示值，【待填：電源】被改掉就找不到，直接拒绝保存；本册段落则会把【待填：電源】当普通文字存下，之后填资料也不更新、Word 里印出括号。现在由 `MissingFieldEdit` 先把打进去的值取出、把标记放回，再走原来的保护流程。
- 种子安全段落的原文是「使用 {電源} 電源」，标记两侧有空格，测试替换时要带空格。
- OCR 测试类都已在 `GlobalLogCollection`，全量测试仍偶有一次 `OcrAccuracyTests` 两秒内失败、单独重跑通过，原因未查明；`CaptureTests.A_real_window_is_captured_read_and_clicked(mode: Message)` 在全量测试满载时也偶尔失败、单独重跑通过。

## AI 补齐按钮说明（2026-11-14）

- deepseek-flash 实测 605C（8 张画面、53 个按钮，机型没有上传 PLC 注解）：20～25 秒全部起草完。原提示词「无法确定时写【待確認】」让模型在每句后面写一长串缺少哪些资料，助理还得逐句删；改为只写一句作用、不写缺什么（系统统一加标记），非元件（分组框、页面标题、预留、OCR 乱码）留空并给 note，转成「可能不是按鈕…可刪除此列」。改后句子与人工写法接近。
- 真实 Paddle 的测试类之间并行会互相干扰（原生模型注册、CPU 抢占使真实窗口测试超时），新增 OCR 测试类一律放进 `GlobalLogCollection`。

## 上传画面替换旧画面、过滤杂讯（2026-11-14）

- 实跑（6606B 参照导入改 605C，再上传 605C 的 9 张画面）发现：上传画面一直传空的忽略清单，设置里的 `ocr.ignore`（SAA、Symtek、导航页签、English）从未生效；SAA、(Mon)、X0/X10、按钮下的英文副标都变成待说明元件，自动配说明率只有 38%。改用 `ScreenText.LabelTexts` 后为 59%。
- 参照导入的旧画面往往只列了两三个按钮，`ScreenMatching` 的文字相似度达不到 0.35，一张都配不上；改机型时画面名称才是可靠线索，所以 `ReplaceScreens` 先按标题完全相同配对。`AddScreens` 自己也会按标题替换同名模块，文件名带「01 」前缀时就失效，所以上传时先去掉编号。
- 上传画面原先用增强识别：整图三个版本（原图、放大到 1600px、反色）加逐块切分识别，却只用切块结果，每张 15～25 秒。以 605C 手册人工表格为标准答案实测：整图识别一次每张约 3.5 秒、找到 74% 按钮，切块方案 27 秒、67%。用户也明确不要切分，现在上传只整图识别一次，9 张约 35 秒。整图识别会把时钟读成「26/07/27 (Mon)」一行、把字拆成单字碎片，已列为杂讯。OCR 错字（溅構、J度關蘭、简体「参」）仍会进入元件，需人工核对。

## 版面与直接编辑（2026-11-11）

- 编辑器按键（用户反馈「文本编辑器还是不方便」，未说具体哪里，按常见痛点处理）：打开即聚焦、Enter 续列表、退格取消行标记、隐藏符号上不卡光标。实现为 `MarkdownKeys`（Core，纯函数）+ `MarkdownTextBox` 的 Tunnel KeyDown；Left/Right 自己处理，Shift+方向键靠 `Snap` 事后修正，仍可能多按一次才看到移动。中文输入法下 Enter/退格是否被输入法抢走，未在真实窗口验证。
- 用户给了一张目标界面图并要求「尽可能简单」：点正文就编辑、不要「调整」流程。已做：左侧六入口、三栏工作台、待检查栏；语言切换只占位（用户选择「先放位置不接功能」），「一键生成」用户明确说以后再做。侧栏 `NavIndex` 由当前页面和维护页签推导，测试仍用 `PageIndex=1` + `Maintenance.SelectedIndex` 导航，不要改成直接设侧栏索引。
- 自动保存会重写节点 Id（`SaveStructure`），所以切换节后按标题而不是 NodeId 找节；共用节保存走 `LibraryService.Save`，不再产生本机型覆盖副本，「与库版本对比」因此对共用节不再有内容。
- 泰文标签（ไทย）原先字形异常：窗口默认字体是中文字体，泰文走了不合适的回退。语言标签现在显式用 Leelawadee UI（Windows 自带）；将来翻译回来，泰文正文与导出的 Word 也要指定泰文字体。

## 只做繁体中文、共用内容跟随最新版（2026-11-10）

- 维护者与制册者是同一个人。用户确认的六项决定：章下第一节标题留空（或与章名相同）即为本章正文（`RenderedSection.IsLead`，无标题无编号）；共用内容只在模块库维护，手册总是显示最新版（启动时 `FollowLatestLibrary` 解除旧锁定），上传旧 Word 的内容属于本册；手册里点共用节的「调整」直接打开模块库那一段并自动返回；统一繁体；翻译功能连同自动制册后台全部删除；AI 校对是独立按钮，不按不检查。
- 用户的旧手册本来就是简繁混用：目录、章名、前言、第1章安全、2.3注意事项、第5章维护是简体（共用范本照抄下来），动作说明、画面、故障、清单多为繁体。人机画面文字和清单品名照原样，不转换、不报简体。
- 「共用」判定是 `ManualService.SharedModuleIds`：内建/系列，或被其他手册使用的机型内容；`manual.`、`six.spec.`、`.local.` 键与只被本册使用的机型内容（导入、写正文新增）就地编辑。
- 删除翻译后 `ManualLanguages` 只剩 `Source`。术语库与 Word 末尾的术语表随后也删除（迁移 `RemoveTermBase`）；旧模块库包里的 `terms.json` 导入时忽略。
- 删除迁移 `RemoveTranslationAndAutomation` 只删表；用户真实库中这些表全是空的（2026-11-10 核对）。数据文件夹里旧的 `workflow/` 目录不再使用，未删除。
- 用户反馈一段一个无边框小框看不出换行，要求所有地方用同一种傻瓜式编辑器：正文改为一节一个 Markdown 文字框（`TextRunBlockViewModel`/`MarkdownTextBox`），底层块与 Word 不变。带显示条件的文字块不并入文字框，否则会被隐藏规则一起藏掉或丢失条件。
- 用户要求编辑时直接看到粗体等效果、看不到 Markdown 符号：用 AvaloniaEdit 的元素生成器隐藏符号、着色器画效果。其 Fluent 主题引用 Semi 没有的资源，缺了会在打开编辑器时抛 `Static resource ... not found`，已在 App.axaml 补上。无头截图里中文字边缘的蓝色是缩放后的子像素反锯齿，不是着色错误。中文输入法在真实窗口中尚需人工确认。用户反馈顶部固定的格式按钮在长正文里够不着，改为浮在选中处的格式条 + 右键 + Ctrl+B。编辑器显式指定 Microsoft JhengHei 等字体时粗体渲染成常规字重（Typeface 已是 Bold），改用默认字体后正常。
- `dotnet run x.cs` 单文件脚本默认开启 NativeAOT，引用 EF Core 时报 "Model building is not supported when publishing with NativeAOT"；脚本开头加 `#:property PublishAot=false`。
- 测试用 `AutoDialogs.AskAsync` 在初始文字为空时回答 "test"；需要空标题时设 `dialogs.NextText = ""`。
- AI 校对实测（deepseek-flash，CSB-503 docx 导入到真实数据副本）：75 秒 19 项，找出「帶帽→戴帽」「原定→原點」「緊釘→緊定」「能特點」缺字、步骤引用(a)失效、两个「清除」按键同名等；机型/电压不符类意见是因为测试借用了示范机型 CSZR-103C 的资料。

## 界面精简与对齐（2026-11-09）

- 六章章名与默认书名属于手册内容，必须是繁体（`SixChapterManualService.ChapterTitles`、`ManualTitles.Default`）；此前写成简体，直接进入 zh-TW Word 标题。界面上的章节选择标签（LibraryViewModel）仍用简体。已有手册的简体标题由启动时的 `LegacyTitleUpgrade` 转为繁体（用户确认手册统一繁体）。
- 工作台只保留节内「完成」保存；手册信息在「手册信息 ▾」里单独保存。目录 ⚠ 只标 `ReleaseRules.Blocks` 的问题，提醒类只进检查结果。生成 Word 被挡时只提示并展开检查结果（`IsIssuesExpanded`）；用户明确不要草稿版，界面不提供草稿导出。
- 简繁转换一律用 OpenCCDotNet（`ChineseConverter.ToTaiwan`），不要手写对照表。启动时 `LegacyTitleUpgrade` 把手册名称、顶层章节标题、`manual.chapter.*` 记录和本册清单标题中残留的简体转繁体，`{變數}` 与「…」保持原样；默认书名中的机型名称也经同一转换。
- 统一样式在 App.axaml：`TextBlock.status`、`Button.danger`、`Border.save-bar`、多行 TextBox 顶对齐；字级只用 12/13/14/16/20。状态文字不要再写死 `#2563EB`。维护页的长表单用底部固定保存栏。
- Semi 的 Expander 会给内容加 16px 内缩，放卡片会和上方卡片错位；设置页「大模型」改用 ToggleButton 控制显隐。TreeView 要禁用横向滚动，长章名才会换行而不是被截断并多出半截滚动条。
- 章节节点本身没有正文，文字只能写在其下的「节」（模块）里。新六章手册的第2–4章是空章，原先「调整」只打开章名编辑，员工无处写正文。现在空章在正文里显示「＋ 写正文」，章节编辑器有「在本章新增一节并写正文」，新增一节只问标题（默认 Text 类型，不再让员工选模块类型）并直接进入原位编辑。
- 释义页的四个子页签改为 Carousel + 「进阶工具」菜单（`ShowTabCommand`），`TabIndex` 语义不变。
- 界面已移除：工作台的「记为此机型默认」（维护页「机型常用章节」是唯一入口）、「生成草稿 Word」（用户不需要草稿版）、「另存为章节模板」及新建时「改用已保存的模板」、目录调整里的升/降级、与共用内容对比、改为本册独有；章节内容页的「更多」只剩删除，改为直接按钮。对应 ViewModel 命令保留供测试与旧数据使用，不要据此重新加回界面。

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

- 用户确认日常拼接、修改、图片/Excel上传、冲突检查、Word导出在一个工作台完成，维护与配置单独入口。翻译已于 2026-11-10 删除。
- 新建默认六章，第2/4章可在维护页按机型分别绑定多个共享模块。当前导航只有手册与维护与配置，旧八菜单索引已失效。已保存的其他章节模板仍可在折叠选择中使用。
- 本册清单用`ManualChapterImportService`只替换指定小节，Excel料号保留显示格式、顺序及重复项。缺料号有内容行应提示源行，不能静默丢弃。同机型共享模块的本册编辑也要写独立副本。
- CSU-713B实际验收读取用户原.doc，使用其两张表生成测试Excel，再导入423行机构件和54行电料，第三章保留17张原图片。样册仍有源文中的旧型号和电压用途问题，输出为草稿。原始独立Excel与真实AI端点质量另行验收。
- 实测样册、Word渲染PDF和界面截图位于`out/six-chapter-acceptance`，当前可运行版本位于`out/six-chapter-build/bin/ManualStudio.Desktop/debug_win-x64/ManualStudio.exe`。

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

## 真实改机型样本不能统一替换所有型号和电压（2026-11-02）

- 双机型样本同时出现 `CSL/UF-2200HD`、`CSLF-200HD`、`CSUF-200HD`，应分别对应组合机型、上/下料设备；不能一律替为同一个 `{型號}`。另一份的 `CSLR-6606(TH)` 必须把后缀纳入整体，否则改型后残留 `(TH)`。
- 两份安全说明均写 AC220V，而规格写 380V。无法仅凭手册判定其用途；整篇识别到不同电源/气压值时保留原文并插入待确认提示，禁止用已有机型变量静默覆盖。
- `VariableDetector.Apply` 必须在结构全部建成后执行，并包含章节标题；BOM 和 HMI 原始标签不替换。真实样本测试由 `MANUALSTUDIO_REAL_MANUALS` 指定目录，只读原件并核对哈希。
- 参照导入的图片在预览期仅保存在内存；确认生成才保存实际使用的图片。映射不完整或源文件/配置发生变化时不能继续生成。

## 当前 xUnit 不支持动态跳过异常（2026-11-02）

- 现有 xUnit 2 与 VS runner 组合会把 `SkipException.ForSkip` 当作失败，错误文本带 `$XunitDynamicSkip$`。
- 可选外部/桌面测试使用发现阶段的 `FactAttribute.Skip` / `TheoryAttribute.Skip`。不要用直接 `return` 冒充测试已执行。
- Google 测试标记 `Category=External`；本地完整验证可排除该类。真实窗口测试只操作本次创建、PID 匹配且数据目录隔离的 ManualStudio 实例。

## 旧 Word 的相邻表与续表（2026-11-02）

- 原样本故障表拆成序号 1–6 和 7–9 两个相邻表；只按列数合并会误合并独立表，完全禁止合并又会破坏该样本。
- `MergeSequentialTablePages` 仅在同列数、首表含非数字表头、后表从严格连续编号开始时合并。相同表头不是续表证据。
- 回归同时保留真实样本、连续编号续表和同/异表头独立相邻表。

## 文件与数据库回退不能清掉恢复副本（2026-11-02）

- 发行先暂存文件，发布时保留旧文件，随后调用 `CreateSnapshots` 单事务记录快照。回退逐项执行；某项失败时保留恢复目录并报告路径。
- 备份恢复的旧库安全副本使用 SQLite backup API，不能只复制主 `.db` 而漏掉 WAL 提交。同名冲突图片另存安全副本。
- 对应回归包含文件锁、快照写入失败、WAL 旧库提交和回退失败保留备份；清理逻辑不得删除唯一旧副本。

## 重复 HMI 元件（2026-11-02）

- OCR 合并不能按 `LabelKey` 全局去重：同画面两个 JOG+ 在**不同位置**是两个实例；只有重叠的 OCR 框才算同一识别。原回归断言已按新语义更新。

## 备份 v2（2026-11-02，2026-11-10 起不含 workflow）

- 全量备份包含 DB、assets，另写 `manifest.json`（relative path/length/SHA-256/category）。恢复前验证清单、重复/穿越路径、长度与 hash、DB 完整性/迁移版本。
- 自动制册删除后，旧备份中的 `workflow/` 文件仍逐个校验 hash（损坏则拒绝恢复），但不再安装到数据文件夹。
- 自动日备份仍只有 DB，不是含附件的异机灾难恢复。
