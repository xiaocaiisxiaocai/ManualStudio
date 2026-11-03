using System.Diagnostics;
using System.Text;
using Google.Api.Gax.Grpc;
using Google.Api.Gax.ResourceNames;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;
using Google.Cloud.Translate.V3;
using Google.Protobuf;
using Grpc.Core;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Translation;

public sealed class GoogleTranslationOptions
{
    /// <summary>Service account key (.json) with Cloud Translation API User and, for glossary sync, Storage Object Admin on the bucket.</summary>
    public string CredentialsPath { get; init; } = "";

    public string ProjectId { get; init; } = "";

    /// <summary>Glossaries need a regional location; "global" does not support them.</summary>
    public string Location { get; init; } = "us-central1";

    /// <summary>Cloud Storage bucket that receives the glossary CSV.</summary>
    public string Bucket { get; init; } = "";

    public string GlossaryId { get; init; } = "manualstudio-terms";

    /// <summary>"general/nmt" (default) or "general/translation-llm".</summary>
    public string Model { get; init; } = "general/nmt";

    /// <summary>Apply the glossary when translating; off until the glossary has been synced once.</summary>
    public bool UseGlossary { get; init; }

    public string? Problem =>
        string.IsNullOrWhiteSpace(CredentialsPath) ? "尚未设置 Google 服务账号密钥（.json）。"
        : !File.Exists(CredentialsPath) ? $"找不到密钥文件：{CredentialsPath}"
        : string.IsNullOrWhiteSpace(ProjectId) ? "尚未设置 Google Cloud 项目 ID。"
        : null;
}

/// <summary>Google Cloud Translation API v3 (Advanced), with the term base enforced as a glossary.</summary>
public sealed class GoogleTranslationProvider(GoogleTranslationOptions options, TranslationServiceClient? client = null)
    : ITranslationProvider, IDocumentTranslationProvider
{
    private static readonly ILogger Log = AppLog.For("Google");

    private TranslationServiceClient? _client = client;

    public string Name => "Google";

    private string Parent => new LocationName(options.ProjectId, options.Location).ToString();

    private string Glossary => GlossaryName.Format(options.ProjectId, options.Location, options.GlossaryId);

    private GoogleCredential Credential() =>
        options.Problem is { } problem ? throw new InvalidOperationException(problem) : CredentialFactory.FromFile<ServiceAccountCredential>(options.CredentialsPath).ToGoogleCredential();

    private TranslationServiceClient Client => _client ??= new TranslationServiceClientBuilder { GoogleCredential = Credential() }.Build();

    public async Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> html, string sourceLanguage, string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        if (html.Count == 0)
            return [];
        var request = new TranslateTextRequest
        {
            Parent = Parent,
            SourceLanguageCode = sourceLanguage,
            TargetLanguageCode = targetLanguage,
            MimeType = "text/html",
            Model = $"{Parent}/models/{options.Model}",
        };
        request.Contents.AddRange(html);
        if (options.UseGlossary)
            request.GlossaryConfig = new TranslateTextGlossaryConfig { Glossary = Glossary };

        TranslateTextResponse response;
        var started = Stopwatch.GetTimestamp();
        var characters = html.Sum(h => h.Length);
        try
        {
            response = await Client.TranslateTextAsync(request, cancellationToken);
        }
        catch (RpcException ex)
        {
            Log.LogError(ex, "Google 翻译失败：{From}→{To}，{Count} 句 {Characters} 字符，术语表 {Glossary}，{Ms} ms",
                sourceLanguage, targetLanguage, html.Count, characters, options.UseGlossary, AppLog.Since(started));
            throw new InvalidOperationException($"Google 翻译失败（{ex.StatusCode}）：{ex.Status.Detail}", ex);
        }
        // With a glossary, Google returns both plain and glossary-applied results. Falling back to the plain results would
        // silently violate the user's term-base choice, so an incomplete glossary response fails the batch.
        if (options.UseGlossary && response.GlossaryTranslations.Count != html.Count)
            throw new InvalidOperationException(
                $"Google 术语表译文数量不完整（返回 {response.GlossaryTranslations.Count} 条，请求 {html.Count} 条），本批没有返回译文。");
        var results = options.UseGlossary && response.GlossaryTranslations.Count == html.Count ? response.GlossaryTranslations : response.Translations;
        if (results.Count != html.Count)
            throw new InvalidOperationException($"Google 返回了 {results.Count} 条译文，应为 {html.Count} 条，本批没有返回译文。");
        Log.LogInformation("Google 翻译：{From}→{To}，{Count} 句 {Characters} 字符，模型 {Model}，术语表 {Glossary}，{Ms} ms",
            sourceLanguage, targetLanguage, html.Count, characters, options.Model, options.UseGlossary, AppLog.Since(started));
        return results.Select(t => t.TranslatedText).ToList();
    }

    /// <summary>Uploads the term base CSV and recreates the glossary (Google glossaries cannot be edited in place).</summary>
    public async Task<long> SyncGlossaryAsync(string csv, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Bucket))
            throw new InvalidOperationException("同步术语表需要先设置 Cloud Storage bucket。");
        var objectName = $"manualstudio/{options.GlossaryId}.csv";
        var storage = await StorageClient.CreateAsync(Credential());
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv)))
            await storage.UploadObjectAsync(options.Bucket, objectName, "text/csv", stream, cancellationToken: cancellationToken);

        try
        {
            var deletion = await Client.DeleteGlossaryAsync(Glossary, cancellationToken);
            await deletion.PollUntilCompletedAsync(callSettings: CallSettings.FromCancellationToken(cancellationToken));
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
        }

        var glossary = new Glossary
        {
            Name = Glossary,
            LanguageCodesSet = new Glossary.Types.LanguageCodesSet(),
            InputConfig = new GlossaryInputConfig { GcsSource = new GcsSource { InputUri = $"gs://{options.Bucket}/{objectName}" } },
        };
        glossary.LanguageCodesSet.LanguageCodes.AddRange(Core.Model.ManualLanguages.All);
        var creation = await Client.CreateGlossaryAsync(Parent, glossary, cancellationToken);
        var created = await creation.PollUntilCompletedAsync(callSettings: CallSettings.FromCancellationToken(cancellationToken));
        return created.Result.EntryCount;
    }

    /// <summary>
    /// Translates a whole .docx through Cloud Translation's document endpoint: layout, tables and pictures come back
    /// intact, which the sentence channel cannot provide.
    /// </summary>
    public async Task<byte[]> TranslateDocumentAsync(ReadOnlyMemory<byte> document, string sourceLanguage,
        string targetLanguage, CancellationToken cancellationToken = default)
    {
        var request = new TranslateDocumentRequest
        {
            Parent = Parent,
            SourceLanguageCode = sourceLanguage,
            TargetLanguageCode = targetLanguage,
            DocumentInputConfig = new DocumentInputConfig
            {
                Content = ByteString.CopyFrom(document.ToArray()),
                MimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            },
        };
        if (options.UseGlossary)
            request.GlossaryConfig = new TranslateTextGlossaryConfig { Glossary = Glossary };
        try
        {
            var response = await Client.TranslateDocumentAsync(request, cancellationToken);
            var outputs = response.DocumentTranslation.ByteStreamOutputs;
            if (outputs.Count == 0)
                throw new InvalidOperationException("Google 文档翻译没有返回文件。");
            Log.LogInformation("Google 文档翻译：{From}→{To}，{Bytes} 字节", sourceLanguage, targetLanguage,
                document.Length);
            return outputs[0].ToByteArray();
        }
        catch (RpcException ex)
        {
            Log.LogError(ex, "Google 文档翻译失败：{From}→{To}", sourceLanguage, targetLanguage);
            throw new InvalidOperationException($"Google 文档翻译失败（{ex.StatusCode}）：{ex.Status.Detail}", ex);
        }
    }

    /// <summary>Translates one short sentence to prove the settings work.</summary>
    public async Task<string> TestAsync(CancellationToken cancellationToken = default) =>
        (await TranslateAsync(["按此鍵可使輸送馬達反轉。"], Core.Model.ManualLanguages.Source, Core.Model.ManualLanguages.English, cancellationToken))[0];
}
