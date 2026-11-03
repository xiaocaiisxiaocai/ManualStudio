using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace ManualStudio.Automation.Contracts.Schemas;

public enum ContractKind
{
    HmiProposal,
    ReviewApproval,
    KnowledgeApproval,
    ReviewArtifacts,
    PublicationManifest,
    ProviderCapability,
}

public sealed class ContractValidationException(ContractKind kind, IReadOnlyList<string> errors)
    : InvalidOperationException($"契约 {kind} 校验失败：{string.Join("；", errors)}")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>
/// Local, complete contract validation. Schemas are embedded so runtime and tests use the same bytes.
/// This does not replace semantic checks (ID whitelists, ownership, hashes) done by the application.
/// </summary>
public static class ContractSchemas
{
    private static readonly Dictionary<ContractKind, Lazy<JsonSchema>> Cache = new();

    private static readonly Dictionary<ContractKind, string> ResourceNames = new()
    {
        [ContractKind.HmiProposal] = "schemas.hmi-proposal.schema.json",
        [ContractKind.ReviewApproval] = "schemas.review-approval.schema.json",
        [ContractKind.KnowledgeApproval] = "schemas.knowledge-approval.schema.json",
        [ContractKind.ReviewArtifacts] = "schemas.review-artifacts.schema.json",
        [ContractKind.PublicationManifest] = "schemas.publication-manifest.schema.json",
        [ContractKind.ProviderCapability] = "schemas.provider-capability.schema.json",
    };

    public static JsonSchema Get(ContractKind kind)
    {
        if (!Cache.TryGetValue(kind, out var lazy))
        {
            lazy = new Lazy<JsonSchema>(() =>
            {
                using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceNames[kind])
                    ?? throw new InvalidOperationException($"缺少契约资源：{ResourceNames[kind]}");
                using var reader = new StreamReader(stream);
                return JsonSchema.FromText(reader.ReadToEnd());
            });
            Cache[kind] = lazy;
        }
        return lazy.Value;
    }

    public static IReadOnlyList<string> Validate(ContractKind kind, string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            return ["JSON 无法解析：" + ex.Message];
        }
        return Validate(kind, node);
    }

    public static IReadOnlyList<string> Validate(ContractKind kind, JsonNode? node)
    {
        using var document = JsonDocument.Parse(node?.ToJsonString() ?? "null");
        var result = Get(kind).Evaluate(document.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid) return [];
        var errors = new List<string>();
        Collect(result, errors);
        return errors.Distinct(StringComparer.Ordinal).ToList();
    }

    private static void Collect(EvaluationResults result, List<string> errors)
    {
        if (result.IsValid) return;
        if (result.Errors is { Count: > 0 })
        {
            foreach (var (keyword, message) in result.Errors)
                errors.Add($"{result.InstanceLocation}: [{keyword}] {message}");
        }
        if (result.Details is null) return;
        foreach (var detail in result.Details)
            Collect(detail, errors);
    }

    public static void MustValidate(ContractKind kind, string json)
    {
        var errors = Validate(kind, json);
        if (errors.Count > 0) throw new ContractValidationException(kind, errors);
    }
}
