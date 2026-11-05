# 文档索引

本目录混有「现行文档」与「历史快照」，先看这张表再决定是否采信。

## 现行

| 位置 | 内容 |
|---|---|
| `../README.md` | 面向使用者的功能说明、安装、翻译与 AI 配置、已知限制 |
| `../CLAUDE.md` | 面向开发者的架构与约定（当前事实源） |
| `../CHANGELOG.md` | 逐版本变更记录 |
| `UPGRADE-翻译通道.md` | 移除 Google Cloud v3 后的升级说明 |
| `../HANDOFF.md` | 开发踩坑记录与交接备注（现行，但不是使用者文档） |
| `requirements/HMI-图文制册需求.md` | 原始需求与验收标准；其中「术语表强制」「合规清单可由管理员配置」属需求描述，当前实现以翻译后术语检查与固定合规阈值为准，见 `UPGRADE-翻译通道.md` |

## 历史快照（可追溯，不代表当前实现）

| 位置 | 说明 |
|---|---|
| `implementation/` | 2026-11-02 至 11-03 的实施与复核记录，含 `T00-BASELINE.md`、`IMPLEMENTATION-REPORT.md`、`FINAL-REPORT.md` 及多轮 REVIEW/RECHECK。其中的测试数字（213 / 282 / 290 / 296）是当时结果，当前请以实际运行输出为准。 |
| `ai-agent-implementation-handoff-v1/` | 2026-11-02 的 AI 制册实施交接包，**历史交接包，已冻结**（2026-11-04 已移除其中四个桌面功能页面，当前范围以 README 为准）。包内 `05-BASELINE-FILES.json` 列出的 `GoogleTranslationProvider.cs` 等文件已被删除；为保持 `MANIFEST.sha256.json` 的校验证据，请勿编辑包内文件。 |
| `ManualStudio-AI-Agent-实施交接包-v1.0.zip` | 上述交接包的压缩副本，仅作归档。 |
| `AI自动制册与释义库方案-2026-11-02.html` | 方案记录。 |

## 根目录的开发脚本

- `verify_doc.py` … `verify_doc5.py`：早期排查 `.doc` 解析的诊断脚本，硬编码 `samples\CSZR-103C-sample.doc` 相对路径，不属于构建或测试流程，可保留作参考。
