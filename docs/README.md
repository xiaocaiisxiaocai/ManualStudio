# 文档索引

## 现行

| 位置 | 内容 |
|---|---|
| `../README.md` | 面向使用者的功能说明、安装、AI 配置、已知限制 |
| `../CLAUDE.md` | 面向开发者的架构与约定（当前事实源） |
| `../CHANGELOG.md` | 逐版本变更记录 |
| `../HANDOFF.md` | 开发踩坑记录与交接备注（现行，但不是使用者文档） |
| `requirements/HMI-图文制册需求.md` | 原始需求与验收标准。其中的多语言翻译与自动制册部分已于 2026-11-10 移除，当前范围以 README 为准 |

## 验收记录（历史快照，不代表当前实现）

| 位置 | 说明 |
|---|---|
| `implementation/OCR-PRECISION-2026-11-04.html`、`implementation/OCR-REGION-ACCEPTANCE-2026-11-04.html` | OCR 精度与区域识别验收 |
| `implementation/SIX-CHAPTER-ACCEPTANCE-2026-11-08.html` | 六章中文制册验收 |

翻译通道、AI 自动制册（M6）的方案、交接包与复核记录已随功能一起删除，需要时查 Git 历史（`e70102d` 及之前）。

## 根目录的开发脚本

- `verify_doc.py` … `verify_doc5.py`：早期排查 `.doc` 解析的诊断脚本，硬编码 `samples\CSZR-103C-sample.doc` 相对路径，不属于构建或测试流程，可保留作参考。
