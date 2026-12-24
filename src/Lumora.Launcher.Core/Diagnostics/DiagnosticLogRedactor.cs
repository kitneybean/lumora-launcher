using System.Text.RegularExpressions;
using System.Net;
using System.Net.Sockets;

namespace Lumora.Launcher.Core.Diagnostics;

/// <summary>Redacts credentials and the current user's home path from support logs.</summary>
internal static partial class DiagnosticLogRedactor
{
    public static string Redact(string value)
    {
        try
        {
            value = PrivateKeyRegex().Replace(value, "[PRIVATE KEY REDACTED]");
        }
        catch (RegexMatchTimeoutException)
        {
            return "[LOG CONTENT OMITTED: credential redaction exceeded its time limit]";
        }
        value = AuthorizationFieldRegex().Replace(value, "$1[REDACTED]");
        value = BearerTokenRegex().Replace(value, "Bearer [REDACTED]");
        value = BasicAuthRegex().Replace(value, "Basic [REDACTED]");
        value = CookieHeaderRegex().Replace(value, "$1[REDACTED]");
        value = JwtRegex().Replace(value, "[JWT REDACTED]");
        value = ProviderTokenRegex().Replace(value, "[TOKEN REDACTED]");
        value = CredentialRegex().Replace(value, "[REDACTED]");
        value = EmailRegex().Replace(value, "[EMAIL REDACTED]");
        value = Ipv4Regex().Replace(value, "[IP REDACTED]");
        value = Ipv6Regex().Replace(value, match =>
            IPAddress.TryParse(match.Value, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
                ? "[IP REDACTED]"
                : match.Value);
        value = UuidRegex().Replace(value, "[UUID REDACTED]");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            value = value.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return value;
    }

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{12,}")]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex("""(?i)(["']?\bauthorization\b["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[^\r\n,;}\]]+)""")]
    private static partial Regex AuthorizationFieldRegex();

    [GeneratedRegex(@"(?i)\bBasic\s+[A-Za-z0-9+/]{8,}={0,2}")]
    private static partial Regex BasicAuthRegex();

    [GeneratedRegex("(?im)^(\\s*(?:set-cookie|cookie)\\s*:\\s*).+$")]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex("(?is)-----BEGIN (?<keyType>(?:(?:RSA|EC|DSA|OPENSSH|ENCRYPTED) )?PRIVATE KEY)-----.*?-----END \\k<keyType>-----", RegexOptions.None, 250)]
    private static partial Regex PrivateKeyRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,})\b")]
    private static partial Regex ProviderTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b")]
    private static partial Regex JwtRegex();

    [GeneratedRegex("""(?i)["']?\b(?:access[_-]?token|refresh[_-]?token|client[_-]?secret|api[_-]?key|password|passwd|pwd|token|secret|cookie|session(?:[_-]?id)?|connection[_-]?string|private[_-]?key)\b["']?\s*[:=]\s*(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[^\s,;}\]]+)""")]
    private static partial Regex CredentialRegex();

    [GeneratedRegex(@"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"(?i)(?<![0-9a-f:])(?:[0-9a-f]{0,4}:){2,7}[0-9a-f]{0,4}(?![0-9a-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6Regex();

    [GeneratedRegex(@"\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UuidRegex();
}
