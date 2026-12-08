using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using OpenAI;

namespace ManualStudio.AI;

/// <summary>Any OpenAI-compatible chat endpoint: OpenAI, DeepSeek, Qwen (compatible mode), Gemini, or a local Ollama / vLLM.</summary>
public sealed class AiOptions
{
    /// <summary>Base URL including the version path, e.g. https://api.deepseek.com/v1 or http://localhost:11434/v1.</summary>
    public string Endpoint { get; init; } = "";

    /// <summary>May be empty for local servers that do not check keys.</summary>
    public string ApiKey { get; init; } = "";

    public string Model { get; init; } = "";

    /// <summary>Ask for JSON output (response_format=json_object). Turn off for servers that reject it.</summary>
    public bool JsonMode { get; init; } = true;

    /// <summary>Upper bound for the complete user prompt sent in one request (characters).</summary>
    public int MaxInputCharacters { get; init; } = 24_000;

    public string? Problem =>
        string.IsNullOrWhiteSpace(Endpoint) ? "尚未设置大模型接口地址。"
        : !Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            ? $"接口地址无效：{Endpoint}（应为 http:// 或 https:// 开头的地址）"
        : string.IsNullOrWhiteSpace(Model) ? "尚未设置模型名称。"
        : null;
}

public static class AiClientFactory
{
    private const int MaxCachedClients = 16;
    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    {
        Timeout = TimeSpan.FromMinutes(5),
    };
    private static readonly HttpClientPipelineTransport SharedTransport = new(SharedHttpClient);
    // Cache key stores only the SHA-256 digest of the API key so plaintext secrets never accumulate in static memory.
    private static readonly ConcurrentDictionary<(string Endpoint, string KeyHash, string Model), IChatClient> Cache = new();

    public static IChatClient Create(AiOptions options)
    {
        if (options.Problem is { } problem)
            throw new InvalidOperationException(problem);
        var endpoint = options.Endpoint.Trim();
        var apiKey = options.ApiKey.Trim();
        var model = options.Model.Trim();
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
        var key = (Endpoint: endpoint, KeyHash: keyHash, Model: model);
        if (Cache.TryGetValue(key, out var existing))
            return existing;
        if (Cache.Count >= MaxCachedClients)
            Cache.Clear();
        var client = new OpenAIClient(
            new ApiKeyCredential(string.IsNullOrWhiteSpace(apiKey) ? "not-needed" : apiKey),
            new OpenAIClientOptions
            {
                Endpoint = new Uri(endpoint),
                NetworkTimeout = TimeSpan.FromMinutes(5),
                Transport = SharedTransport,
            });
        var chatClient = client.GetChatClient(model).AsIChatClient();
        return Cache.GetOrAdd(key, chatClient);
    }
}
