# 升级说明：翻译通道改为单一免费网页通道

**适用版本**：移除 Google Cloud Translation v3 之后的版本（CHANGELOG「未发布」一节；发布时以具体版本号为准）
**影响对象**：从旧版本升级、且配置过「Cloud Translation v3」的用户与开发者

## 对使用者

1. **设置页少了一半内容**：不再有「翻译通道」「服务账号密钥」「项目 ID」「区域」「Storage bucket」「术语表 ID」「翻译模型」「套用术语表」。机器翻译固定使用免费网页通道，不需要任何密钥。
2. **代理照旧**：国内网络仍需在「设置 → Google 翻译 → 代理地址」填写代理（如 `http://127.0.0.1:7890`）。留空则先走 Windows 系统代理，再直连。
3. **新增「接口地址」**：一般留空。只有改用镜像或自建网关时才填完整地址（默认 `https://translate.googleapis.com/translate_a/single`）。
4. **术语库不再强制生效**：原来的「同步到 Google 术语表」按钮已删除。标为「不翻译」的术语仍会被保护；其余术语靠翻译后的检查提示（工作台会标出未使用术语库译名的句子，导出时也会报 `translation.term`）。
5. **旧配置无需手动清理**：升级后首次启动会自动删除失效的 `google.credentials`、`google.project` 等设置行，只保留 `google.proxy`。诊断包也不会再导出这些旧值。
6. **翻译作业可以停止**：「翻译」页新增「停止」按钮，停止后已完成的句子保留，未完成的作业不生成交付文件。

## 对开发者

- `TranslationEngine` 枚举、`TranslationService.Engine()`、`GoogleTranslationOptions`、`TermTools.GlossaryCsv`、`TranslationService.SyncGlossaryAsync()` 已删除。
- `TranslationService.CreateProvider()` 直接返回 `GoogleWebTranslationProvider`；`ProviderProblem()` 只校验接口地址与代理格式，空代理表示「跟随系统代理」，不算问题。
- 翻译相关的设置键只剩 `google.proxy`、`translation.endpoint`、`translation.route`（其他 `ai.*`、`export.*`、`var.*`、`ocr.*` 不受影响）。`DataBootstrap.RemoveObsoleteSettings` 在迁移后清理其余 `google.*`。
- 测试：`MANUALSTUDIO_GT_PROXY` 仍用于真实网页通道测试；Cloud v3 的 mock 测试已删除。
- 诊断包：`DiagnosticsService.Redacted` 对废弃的 `google.*` 输出「（已废弃，不导出）」，密钥判断额外覆盖名称含 `credential` 的键。

## 已知限制（未变化或加剧）

- 网页通道是 Google 网页版自用的接口，没有 SLA，可能随时变更或限流（429）。程序会自动退避重试并全局暂停；长时间失败时换代理出口。
- 没有服务端术语强制，术语一致性只能事后检查。
- 整份 Word 翻译不走翻译记忆，也不会套用术语表的固定译名；它仍会保护「不翻译」的词，并在完成后统计「术语不一致 N 句」。
