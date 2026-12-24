using Lumora.Launcher.Core.Diagnostics;

namespace Lumora.Launcher.Tests;

public sealed class DiagnosticLogRedactorTests
{
    [Theory]
    [InlineData("accessToken=plain-secret", "plain-secret", "[REDACTED]")]
    [InlineData("\"accessToken\":\"json-secret\"", "json-secret", "[REDACTED]")]
    [InlineData("{\"refresh_token\":\"refresh-secret\"}", "refresh-secret", "[REDACTED]")]
    [InlineData("password: hunter2", "hunter2", "[REDACTED]")]
    [InlineData("Authorization: Bearer abcdefghijklmnop", "abcdefghijklmnop", "[REDACTED]")]
    [InlineData("Authorization: ApiKey short", "ApiKey short", "[REDACTED]")]
    [InlineData("{\"authorization\":\"Custom scheme-secret\"}", "Custom scheme-secret", "[REDACTED]")]
    [InlineData("-----BEGIN DSA PRIVATE KEY-----\nkey-data\n-----END DSA PRIVATE KEY-----", "key-data", "[PRIVATE KEY REDACTED]")]
    [InlineData("-----BEGIN ENCRYPTED PRIVATE KEY-----\nkey-data\n-----END ENCRYPTED PRIVATE KEY-----", "key-data", "[PRIVATE KEY REDACTED]")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signaturevalue123", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signaturevalue123", "[JWT REDACTED]")]
    public void Redacts_credentials_from_common_log_formats(string line, string secret, string marker)
    {
        var redacted = DiagnosticLogRedactor.Redact(line);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains(marker, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redacts_the_current_user_home_path()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return;

        var redacted = DiagnosticLogRedactor.Redact($"log path: {home}{Path.DirectorySeparatorChar}launcher.log");

        Assert.DoesNotContain(home, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redacts_the_full_value_when_quoted_fields_contain_escaped_quotes()
    {
        var input = """
            {"password":"before\"tail-password-secret","authorization":"Custom before\"tail-authorization-secret"}
            """;

        var redacted = DiagnosticLogRedactor.Redact(input);

        Assert.DoesNotContain("tail-password-secret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("tail-authorization-secret", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redacts_personal_identifiers_from_support_logs()
    {
        const string email = "player@example.org";
        const string ipv4 = "203.0.113.42";
        const string ipv6 = "2001:db8::1234";
        const string uuid = "12345678-1234-4abc-8def-1234567890ab";

        var redacted = DiagnosticLogRedactor.Redact($"account={email} connected from {ipv4}/{ipv6} profile={uuid}");

        Assert.DoesNotContain(email, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(ipv4, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(ipv6, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(uuid, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(redacted, @"\[(?:EMAIL|IP|UUID) REDACTED\]").Count);
    }

    [Fact]
    public void Omits_log_content_when_private_key_redaction_times_out()
    {
        var input = string.Concat(Enumerable.Repeat("-----BEGIN RSA PRIVATE KEY-----", 100_000));

        var redacted = DiagnosticLogRedactor.Redact(input);

        Assert.StartsWith("[LOG CONTENT OMITTED:", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN RSA PRIVATE KEY", redacted, StringComparison.Ordinal);
    }
}
