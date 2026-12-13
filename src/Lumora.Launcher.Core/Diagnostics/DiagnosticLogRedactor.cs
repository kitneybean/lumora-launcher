using System.Text.RegularExpressions;

namespace Lumora.Launcher.Core.Diagnostics;

/// <summary>Redacts credentials and the current user's home path from support logs.</summary>
internal static partial class DiagnosticLogRedactor
{
    public static string Redact(string value)
    {
        value = PrivateKeyRegex().Replace(value, "[PRIVATE KEY REDACTED]");
        value = AuthorizationFieldRegex().Replace(value, "$1[REDACTED]");
        value = BearerTokenRegex().Replace(value, "Bearer [REDACTED]");
        value = BasicAuthRegex().Replace(value, "Basic [REDACTED]");
        value = CookieHeaderRegex().Replace(value, "$1[REDACTED]");
        value = JwtRegex().Replace(value, "[JWT REDACTED]");
        value = ProviderTokenRegex().Replace(value, "[TOKEN REDACTED]");
        value = CredentialRegex().Replace(value, "[REDACTED]");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            value = value.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return value;
    }

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{12,}")]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex("""(?i)(["']?\bauthorization\b["']?\s*[:=]\s*)(?:"[^"]*"|'[^']*'|[^\r\n,;}\]]+)""")]
    private static partial Regex AuthorizationFieldRegex();

    [GeneratedRegex(@"(?i)\bBasic\s+[A-Za-z0-9+/]{8,}={0,2}")]
    private static partial Regex BasicAuthRegex();

    [GeneratedRegex("(?im)^(\\s*(?:set-cookie|cookie)\\s*:\\s*).+$")]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex("(?is)-----BEGIN (?<keyType>(?:(?:RSA|EC|DSA|OPENSSH|ENCRYPTED) )?PRIVATE KEY)-----.*?-----END \\k<keyType>-----")]
    private static partial Regex PrivateKeyRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,})\b")]
    private static partial Regex ProviderTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b")]
    private static partial Regex JwtRegex();

    [GeneratedRegex("""(?i)["']?\b(?:access[_-]?token|refresh[_-]?token|client[_-]?secret|api[_-]?key|password|passwd|pwd|token|secret|cookie|session(?:[_-]?id)?|connection[_-]?string|private[_-]?key)\b["']?\s*[:=]\s*(?:"[^"]*"|'[^']*'|[^\s,;}\]]+)""")]
    private static partial Regex CredentialRegex();
}
