using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;

namespace ManualStudio.Data.Automation;

/// <summary>
/// Wires the automation stages to the existing AI assistant and batch translator. A missing configuration or a provider
/// failure is reported as Rejected, so the stage can say "unavailable" instead of claiming it drafted or translated.
/// </summary>
public sealed class AiWorkflowAssistant(AiService ai, TranslationService translation) : IWorkflowAssistant
{
    public async Task<CommandResult<DraftedModule>> DraftModuleAsync(int machineId, ModuleType type, string title,
        CancellationToken ct = default)
    {
        try
        {
            var draft = await ai.DraftSectionAsync(machineId, type, [], ct);
            if (draft.Blocks.Count == 0)
                return CommandResult<DraftedModule>.Rejected(AutomationErrorCodes.ModelIncomplete,
                    "模型没有返回可用内容：" + string.Join("；", draft.Missing.Concat(draft.Warnings).Take(3)));
            return CommandResult<DraftedModule>.Ok(new DraftedModule(draft.Blocks, draft.Sources));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
                                   && ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            return CommandResult<DraftedModule>.Rejected(AutomationErrorCodes.ProviderUnavailable,
                "AI 起草不可用：" + ex.Message);
        }
    }

    public async Task<CommandResult<int>> TranslateMissingAsync(Manual manual, IReadOnlyList<string> languages,
        CancellationToken ct = default)
    {
        try
        {
            var result = await translation.TranslateMissingAsync(manual, languages, translation.Route(), "automation",
                null, ct);
            return CommandResult<int>.Ok(result.Translated.Values.Sum());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
                                   && ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            return CommandResult<int>.Rejected(AutomationErrorCodes.ProviderUnavailable, "机器翻译不可用：" + ex.Message);
        }
    }
}
