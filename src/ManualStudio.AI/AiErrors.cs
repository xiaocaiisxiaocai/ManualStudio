using System.ClientModel;
using ManualStudio.Core.Diagnostics;

namespace ManualStudio.AI;

/// <summary>Turns endpoint failures into messages a manual writer can act on.</summary>
public static class AiErrors
{
    /// <summary>Failures caused by settings, network or the server, as opposed to bugs.</summary>
    public static bool IsExpected(Exception ex) =>
        ex is InvalidOperationException or ClientResultException or HttpRequestException or IOException or TimeoutException
            or TaskCanceledException or UriFormatException;

    public static string Describe(Exception ex) => AppLog.SafeText(DescribeCore(ex), ex);

    private static string DescribeCore(Exception ex) => ex switch
    {
        ClientResultException { Status: 401 or 403 } => $"认证失败（{((ClientResultException)ex).Status}）：请检查 API Key。",
        ClientResultException { Status: 404 } => "接口地址或模型名称不存在（404）：请检查接口地址（通常以 /v1 结尾）和模型名称。",
        ClientResultException { Status: 429 } => "请求过于频繁或额度不足（429），请稍后再试。",
        ClientResultException { Status: 400 } result when result.Message.Contains("response_format", StringComparison.OrdinalIgnoreCase) =>
            "服务器不支持 JSON 输出模式：请在「设置」中关闭「要求 JSON 输出」后重试。",
        ClientResultException { Status: > 0 } result => $"服务器返回错误（{result.Status}）：{result.Message}",
        ClientResultException or HttpRequestException => "无法连接大模型服务：" + ex.Message,
        TaskCanceledException => "请求被取消或超时。若是自己点了取消，可以忽略；否则请稍后重试，或减少参考资料的长度。",
        TimeoutException => "请求超时，请稍后重试，或减少参考资料的长度。",
        _ => ex.Message,
    };
}
