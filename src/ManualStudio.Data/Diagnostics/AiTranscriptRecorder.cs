using System.Globalization;
using System.Text;
using ManualStudio.AI;

namespace ManualStudio.Data.Diagnostics;

/// <summary>
/// Writes each AI request and its raw reply to <c>logs/ai/yyyy-MM-dd/HHmmss-fff-功能.txt</c>, so a strange draft can be traced
/// to exactly what the model was given. Holds manual content, never the API key. Old days are removed after
/// <see cref="RetainedDays"/> days.
/// </summary>
public sealed class AiTranscriptRecorder(string folder) : IAiRecorder
{
    public const int RetainedDays = 14;

    public void Record(AiExchange exchange)
    {
        var now = DateTime.Now;
        var day = Path.Combine(folder, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(day);
        var name = $"{now:HHmmss-fff}-{exchange.Feature}-{exchange.Attempt}.txt";
        var text = new StringBuilder()
            .Append("时间：").Append(now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n')
            .Append("功能：").Append(exchange.Feature).Append("（第 ").Append(exchange.Attempt).Append(" 次）\n")
            .Append("模型：").Append(exchange.Model).Append("　接口：").Append(SafeEndpoint(exchange.Endpoint)).Append('\n')
            .Append("接口返回模型标识：").Append(exchange.ReportedModel ?? "未提供").Append('\n')
            .Append("用时：").Append(exchange.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)).Append(" 秒")
            .Append(exchange.InputTokens is { } input ? $"　输入 {input} tokens" : "")
            .Append(exchange.OutputTokens is { } output ? $"　输出 {output} tokens" : "")
            .Append('\n');
        if (exchange.Error is { } error)
            text.Append("错误：").Append(error).Append('\n');
        foreach (var message in exchange.Messages)
            text.Append("\n===== ").Append(message.Role.Value).Append(" =====\n").Append(message.Text).Append('\n');
        text.Append("\n===== 回复 =====\n").Append(exchange.Response).Append('\n');
        File.WriteAllText(Path.Combine(day, name), text.ToString(), new UTF8Encoding(false));
    }

    /// <summary>Removes day folders older than <see cref="RetainedDays"/>.</summary>
    public static void Cleanup(string folder, DateTime today)
    {
        if (!Directory.Exists(folder))
            return;
        foreach (var day in Directory.EnumerateDirectories(folder))
        {
            if (DateTime.TryParseExact(Path.GetFileName(day), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && date < today.Date.AddDays(-(RetainedDays - 1)))
                Directory.Delete(day, recursive: true);
        }
    }

    internal static string SafeEndpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return "（已隐藏）";
        var host = uri.Host.Contains(':') ? $"[{uri.Host}]" : uri.Host;
        return $"{uri.Scheme}://{host}{(uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture))}";
    }
}
