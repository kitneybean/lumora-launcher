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
}
