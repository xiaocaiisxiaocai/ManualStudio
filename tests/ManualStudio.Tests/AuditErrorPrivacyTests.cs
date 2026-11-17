using System.IO.Compression;
using ManualStudio.AI;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Data;
using ManualStudio.Data.Diagnostics;
using ManualStudio.Data.Services;
using ManualStudio.Desktop;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AuditErrorPrivacyTests
{
    private const string OpaqueKey = "audit-opaque-7YxP+9/2";
    private const string Endpoint = "https://audituser:auditpass@api.example.invalid/tenant-private?token=url-secret#private-fragment";

    [Fact]
    public async Task AI_error_rethrown_through_UI_and_service_logging_keeps_types_and_stacks_but_no_credentials()
    {
        var root = Directory.CreateTempSubdirectory("audit-error-privacy-").FullName;
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        var factory = new DataContextFactory(paths);
        try
        {
            using (var db = factory.Create()) db.Database.Migrate();
            var settings = new SettingsService(factory);
            settings.SetSecret(AiSettingKeys.ApiKey, OpaqueKey);
            settings.Set(AiSettingKeys.Endpoint, Endpoint);
            var inner = CaptureInner();
            var error = new HttpRequestException("request rejected for " + OpaqueKey + " at " + Endpoint, inner);
            var client = new FakeChatClient((_, _) => throw error);
            var assistant = new ManualAssistant(client, new AiOptions
            {
                ApiKey = OpaqueKey, Endpoint = Endpoint, Model = "fake"
            }, new AiTranscriptRecorder(paths.AiLogsDir));

            using (LogSetup.Start(paths.LogsDir))
            {
                // This is the real exception-producing AI boundary, followed by the real UI logging entry point.
                var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => assistant.PingAsync());
                Assert.Same(error, thrown);
                Assert.Contains(OpaqueKey, thrown.Message); // type/message contract is not mutated for other consumers
                UiLog.Failure(thrown, "TestConnection", "SettingsViewModel.cs");
                // A later wrapper and sibling inner exception must not bypass the attached redaction context.
                var wrapper = new AggregateException("outer " + OpaqueKey, thrown,
                    new InvalidDataException("sibling " + Uri.EscapeDataString(OpaqueKey)));
                AppLog.For("AI").LogWarning(wrapper, "批量失败：{Message}", wrapper.Message);
                Assert.DoesNotContain(OpaqueKey, AiErrors.Describe(thrown));
            }

            var log = File.ReadAllText(Assert.Single(Directory.GetFiles(paths.LogsDir, "manualstudio-*.log")));
            Assert.Contains("System.Net.Http.HttpRequestException", log);
            Assert.Contains("System.IO.InvalidDataException", log);
            Assert.Contains(nameof(CaptureInner), log);
            Assert.Contains("Settings.TestConnection", log);
            Assert.Contains("api.example.invalid", log);
            AssertSafe(log);

            // The diagnostics export copies actual log/transcript files; test what a maintainer receives.
            var package = new DiagnosticsService(paths, factory, "audit").CreatePackage(DateTime.Now);
            using var zip = ZipFile.OpenRead(package);
            Assert.Contains(zip.Entries, entry => entry.FullName.StartsWith("logs/manualstudio-"));
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                AssertSafe(reader.ReadToEnd());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Generic_URLs_authorization_values_and_unattached_inner_errors_are_also_redacted()
    {
        var error = new InvalidOperationException(
            "authorization: Bearer opaque-header-value",
            new IOException("failed at " + Endpoint + " password=another-password; api_key=\"another-key\""));
        var root = Directory.CreateTempSubdirectory("audit-unattached-error-").FullName;
        try
        {
            using (LogSetup.Start(root))
                AppLog.For("UI").LogWarning(error, "处理失败：{Details}", "token=another-token");
            var log = File.ReadAllText(Assert.Single(Directory.GetFiles(root, "manualstudio-*.log")));
            Assert.Contains("InvalidOperationException", log);
            Assert.Contains("IOException", log);
            AssertSafe(log);
            foreach (var value in new[] { "opaque-header-value", "another-password", "another-key", "another-token" })
                Assert.DoesNotContain(value, log);
        }
        finally { Directory.Delete(root, true); }
    }

    private static Exception CaptureInner()
    {
        try { throw new InvalidDataException("inner failure " + OpaqueKey + " " + Endpoint); }
        catch (InvalidDataException error) { return error; }
    }

    private static void AssertSafe(string text)
    {
        foreach (var secret in new[]
        {
            OpaqueKey, Uri.EscapeDataString(OpaqueKey), "audituser", "auditpass", "tenant-private",
            "url-secret", "private-fragment"
        })
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }
}
