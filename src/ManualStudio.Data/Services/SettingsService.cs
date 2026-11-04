using System.Security.Cryptography;
using System.Text;
using ManualStudio.Core.Model;

namespace ManualStudio.Data.Services;

public static class SettingKeys
{
    public const string Author = "author";
    public const string WordTemplate = "export.template";
    public const string CoverLogo = "export.logo";
    public const string VariablePrefix = "var.";

    /// <summary>Newline-separated screen texts OCR should not offer as new elements (logo, menu bar on every screen).</summary>
    public const string OcrIgnore = "ocr.ignore";
}

public sealed class SettingsService(DataContextFactory factory)
{
    public string? Get(string key)
    {
        using var db = factory.Create();
        return db.Settings.Find(key)?.Value;
    }

    public void Set(string key, string? value)
    {
        using var db = factory.Create();
        var setting = db.Settings.Find(key);
        if (string.IsNullOrEmpty(value))
        {
            if (setting is not null)
                db.Settings.Remove(setting);
        }
        else if (setting is null)
            db.Settings.Add(new AppSetting { Key = key, Value = value });
        else
            setting.Value = value;
        db.SaveChanges();
    }

    /// <summary>
    /// Writes several settings (and optionally the company variables) in one transaction. Saving them one by one could
    /// leave the page half saved when a later write fails, for example the author stored but the variables not.
    /// </summary>
    public void SetMany(IReadOnlyDictionary<string, string?> values, IReadOnlyDictionary<string, string>? variables = null)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        foreach (var (key, value) in values)
        {
            var setting = db.Settings.Find(key);
            if (string.IsNullOrEmpty(value))
            {
                if (setting is not null)
                    db.Settings.Remove(setting);
            }
            else if (setting is null)
            {
                db.Settings.Add(new AppSetting { Key = key, Value = value });
            }
            else
            {
                setting.Value = value;
            }
        }
        if (variables is not null)
        {
            db.Settings.RemoveRange(db.Settings.Where(s => s.Key.StartsWith(SettingKeys.VariablePrefix)));
            foreach (var (key, value) in variables)
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                    db.Settings.Add(new AppSetting { Key = SettingKeys.VariablePrefix + key.Trim(), Value = value.Trim() });
        }
        db.SaveChanges();
        transaction.Commit();
    }

    private const string ProtectedPrefix = "dpapi:";

    /// <summary>Stores a secret (API key) encrypted for the current Windows user, so a copied database does not leak it.</summary>
    public void SetSecret(string key, string? value)
    {
        if (string.IsNullOrEmpty(value) || !OperatingSystem.IsWindows())
        {
            Set(key, value);
            return;
        }
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
        Set(key, ProtectedPrefix + Convert.ToBase64String(data));
    }

    /// <summary>The secret, or null when it was saved by another Windows user and cannot be decrypted.</summary>
    public string? GetSecret(string key)
    {
        var value = Get(key);
        if (value is null || !value.StartsWith(ProtectedPrefix, StringComparison.Ordinal) || !OperatingSystem.IsWindows())
            return value;
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(value[ProtectedPrefix.Length..]), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    public IReadOnlyList<string> OcrIgnore() =>
        (Get(SettingKeys.OcrIgnore) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public void SetOcrIgnore(IEnumerable<string> texts) =>
        Set(SettingKeys.OcrIgnore, string.Join('\n', texts.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct()));

    /// <summary>Company-level variables such as 公司電話.</summary>
    public Dictionary<string, string> GlobalVariables()
    {
        using var db = factory.Create();
        return db.Settings
            .Where(s => s.Key.StartsWith(SettingKeys.VariablePrefix))
            .ToList()
            .ToDictionary(s => s.Key[SettingKeys.VariablePrefix.Length..], s => s.Value);
    }

    public void SetGlobalVariables(IReadOnlyDictionary<string, string> variables)
    {
        using var db = factory.Create();
        db.Settings.RemoveRange(db.Settings.Where(s => s.Key.StartsWith(SettingKeys.VariablePrefix)));
        foreach (var (key, value) in variables)
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                db.Settings.Add(new AppSetting { Key = SettingKeys.VariablePrefix + key.Trim(), Value = value.Trim() });
        db.SaveChanges();
    }
}
