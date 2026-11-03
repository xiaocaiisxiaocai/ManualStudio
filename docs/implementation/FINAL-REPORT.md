# T14 发行与交接报告

日期：2026-11-02  
项目根：`D:\Temp\操作手册`

## 1. 发行制品

| 项目 | 结果 |
|---|---|
| 发布命令 | `powershell -ExecutionPolicy Bypass -File build\publish.ps1` |
| 发布包目录 | `dist\ManualStudio-1.0.0-win-x64` |
| 发布包 zip | `dist\ManualStudio-1.0.0-win-x64.zip`（227.8 MB） |
| app 目录 | 612 MB（self-contained + PaddleOCR native） |
| zip SHA-256 | `3fe7df8c649e2d815c33a7de82858457f2cc4d3984778dcef0b94aada9a36721` |
| exe 版本 | ProductVersion 1.0.0；FileVersion 1.0.0.0 |
| 新增程序集 | `ManualStudio.Automation.dll`、`ManualStudio.Automation.Contracts.dll` 已包含 |
| Seed/迁移 | `seed` 已包含；运行时日志确认数据库升级到最新迁移 `20261103062456_KnowledgeReleases` |

未修改 `Directory.Build.props` 版本号；本次仍为 1.0.0。

## 2. 安装冒烟

隔离目录：`out/installer-smoke-latest/`，所有测试数据目录独立，不触碰 `%LOCALAPPDATA%\ManualStudio` 用户数据。

脚本写入 `out/test-results/installer-smoke-latest.log`、`installer-upgrade-smoke.log`：

- 安装：`install.ps1 -Target ... -NoShortcuts -NoRegistry -Quiet` 成功。
- 首次启动（`MANUALSTUDIO_DATA` 指向隔离目录）：数据库创建成功，日志确认执行迁移。
- 卸载：程序目录删除，数据目录保留（`INSTALLED_STILL_EXISTS=False DATA_STILL_EXISTS=True`）。
- 覆盖升级：同一目标再次安装成功，程序可执行文件存在；随后卸载成功（`UPGRADE_OK=True REMAINS=False`）。
- **未执行**：安装复制中途失败注入（AC-M07 的复制失败模拟）；需要单独文件锁/磁盘失败夹具。

## 3. 依赖锁定

| 包 | 版本 |
|---|---|
| Microsoft.Agents.AI | 1.27.0 |
| Microsoft.Agents.AI.Workflows | 1.27.0 |
| Microsoft.Extensions.AI | 10.11.0（项目原有；Framework 要求 ≥10.10） |
| Microsoft.Extensions.AI.OpenAI | 10.11.0 |
| OpenAI | 2.14.0 |
| DocumentFormat.OpenXml | 3.5.1 |
| EF Core / Sqlite | 10.0.14 |

T01 隔离实验解析出的实际图与上述一致，MEAI 未被降级。产品未引用 `Microsoft.Agents.AI.OpenAI`；模型入口仍是现有 `AiClientFactory` 产出的 `IChatClient`。未生成 `packages.lock.json`，锁定依据为 `Directory.Build.props`/各 csproj 的精确版本与 `obj/project.assets.json`。

## 4. 兼容与恢复说明

- 数据库：新增 3 个迁移（AutomationWorkflow、KnowledgeCatalog、KnowledgeReleases）；旧 4 迁移库升级测试通过；未删库重建，未伪造迁移历史。
- 备份：v2 包含 DB/assets/workflow+manifest；v1 仍可恢复 DB/assets，workflow 明确为空；详见 `IMPLEMENTATION-REPORT.md` §14。
- 回退：旧程序遇到新 schema 会因迁移历史拒绝恢复；需要回退时应使用升级前 v2 备份或旧程序备份，不在本次自动执行。
- 恢复后的任务默认 Paused，不自动请求外部 AI，不自动继续发布。

## 5. 验证结果摘要

| 命令/范围 | 结果 |
|---|---|
| `dotnet build ManualStudio.slnx` | 成功 |
| 完整测试 `dotnet test tests/ManualStudio.Tests`（含 Slow，设置真实样本目录） | **290 总计 / 288 通过 / 0 失败 / 2 跳过** |
| 跳过项 | 2 个 Google live 翻译测试（无代理/凭据，发现期 Skip） |
| 本地非 Slow | 282 / 282 通过 |
| 真实 `人機解释.docx` 解析 | 通过（1967 标签、38 放置/37 媒体、缺标签 2、导航 5、表 1；原件哈希不变） |
| 安装/卸载/覆盖升级 | 通过（隔离目录） |
| 真实 AI Provider | **NotRun**（无密钥） |
| 真实逐页视觉 QA | **NotRun**（无渲染引擎、无人工检查记录） |
| 真实业务人工 Review | **NotRun** |

## 6. 验收状态（按任务）

- T00/T02/T03/T04/T05/T06/T07/T08/T09/T10/T12：核心实现和关联自动化用例已完成，细节与缺口见 `IMPLEMENTATION-REPORT.md`。
- T01：Mock/本地实验全部通过；A01/A02 Live 未执行。
- T11：可选，未实现；关闭时主链可用。
- T13：**未完成/Blocked**：缺真实 AI、渲染/人工视觉、人工 Review；旧手册自动章节组装尚未接入草稿。
- T14：发行包与安装/升级冒烟完成；因 T13 未完成，**整个项目不能标记为完整交付**。

## 7. 明确未完成项

1. 真实 OpenAI 兼容端点能力探测（A01/A02）与真实 AI 起草/翻译质量验收。
2. 真实 DOCX/PDF 页面渲染与逐页视觉 QA（AC-P11）；目前只能人工在 Word 打开后按哈希确认。
3. 人工业务 Review 会话与工作量/耗时/token 实测（AC-U01/02/04/06/08）。
4. T07 的旧手册→草稿自动章节迁移；当前模板驱动组装。
5. AC-K16：全部旧知识写入口统一经过版本化知识命令服务（当前兼容投影仍可被旧页面直接写）。
6. AC-M06：引用保护的自动清理/归档执行器（目前只有保护原则与运行时使用中的活动数据）。
7. T11 embedding 混合检索与召回/成本评测。
8. 发布/安装的极端故障注入（复制失败、DB commit 前后每个崩溃点、文件锁下多文件回退失败全覆盖）。
9. 正式列表尚未完全改成只显示 Completed attempt（仍保留既有 ManualSnapshot 列表路径）。

## 8. 资源清理

- 测试数据库、安装冒烟目录位于 `out/`，使用独立临时目录；用户真实数据目录未被写入。
- 实验项目 `out/agent-framework-spike`、`out/docx-inspect` 为本轮临时验证资源，已在交接前删除；结果记录于 `IMPLEMENTATION-REPORT.md`。
- 产品不包含实验项目；发布包仅含 `src/` 编译产物与 `data/seed`。

## 9. 交接结论

本轮交付了可运行的自动制册任务、统一 Review、确切 DOCX 审核绑定、持久发布账本、知识候选/发布、备份 v2 与发行包，保留了原有 OCR/导入导出/组装/版本/备份/高级编辑能力，并补充了本地与真实文件证据。  
但真实模型、真实页面渲染和人工业务验收缺失，且旧手册自动组装/知识唯一写入口仍有明确缺口，因此结论为：**部分交付，不可报告为全部验收通过**。
