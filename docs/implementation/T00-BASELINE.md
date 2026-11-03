# T00 基线与复现报告

日期：2026-11-02（本地时区）
项目根：`D:\Temp\操作手册`

## 1. 环境事实

| 项目 | 实测值 |
|---|---|
| OS | Windows 10.0.26300 x64 |
| dotnet SDK | 11.0.100-rc.3.26522.148（另有 8.0.412） |
| 目标框架 | net10.0 |
| 现有工程 | 12 个业务工程 + 1 个测试工程（实施前） |
| 数据库实体 | 14 个 DbSet |
| EF 迁移 | 4 个真实迁移（Initial、LabelLibrary、TermsAndTranslations、MachineDocuments） |
| Git | 无元数据（未初始化） |
| 测试数据目录 | 测试使用临时目录；本次未改动业务数据库 |
| 真实样本 | `MANUALSTUDIO_REAL_MANUALS` 目录存在；三份指定样本可读 |
| 渲染引擎 | 未安装 LibreOffice；无页面渲染器 |

## 2. 基线差异核对（AC-B01）

- `05-BASELINE-FILES.json` 列出 225 个文件：**225/225 hash 一致，0 缺失，0 变化**。
- 三份真实样本 SHA-256 与 `04-SOURCE-MANIFEST.json` 一致：
  - `2106683-1 CSL(U)F-2200HD…CSLF-200HC+CSUF-200HC.doc` = `4f1b3334…a48535`
  - `2106697-1 CSLR-6606（TH）…CSLR-605C.doc` = `e91ebc35…bdd827`
  - `人機解释.docx` = `b817f186…4b2b2e`
- 结论：实施开始时源码与交接包基线一致；未初始化 Git，未改业务库。

## 3. 构建与回归（AC-B02）

- `dotnet build ManualStudio.slnx`：成功，0 警告，0 错误，约 15 秒。
- `dotnet test tests/ManualStudio.Tests`（设置真实样本目录）：
  - 总计 213，通过 210，失败 1，跳过 2，耗时约 1 分 51 秒。
  - 失败项：`CaptureTests.A_real_window_is_captured_read_and_clicked(mode: Message)`。真实窗口点击后 OCR 未连续两次观察到稳定机型编辑页（诊断目录 `out/test-results/capture-real-window/`）。
  - 同项单独重跑：**通过**（1/1，28 秒）。判定为真实窗口 OCR/点击的环境性不稳定，不是业务源码回归；该项属于已有的真实窗口测试。
  - 跳过项：2 个 `GoogleWebTranslationTests` 实网测试（未配置代理/凭据，发现期 Skip）。
- 结论：现有业务回归保持；跳过与失败均未计为通过。真实窗口测试的完整套件偶发失败已如实记录。

## 4. 未完成/外部条件

- 真实 AI 凭据：环境变量中无 OpenAI/DeepSeek 等密钥，Live 能力探测未执行。
- 页面渲染：无 LibreOffice/Word 自动渲染引擎，视觉 QA 未执行。
- 人工视觉验收：未执行。

## 5. 本阶段修改

- 仅新增测试记录与本报告；未修改业务源码、数据库或真实样本。
