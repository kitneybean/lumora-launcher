using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumora.Launcher.Core.Services;
using Lumora.Shared;

namespace Lumora.Launcher.Core.Api;

/// <summary>
/// Remembers the logged-in session ("Запомнить меня"). Only tokens are stored, never the password.
/// Windows: encrypted with DPAPI for the current user. Other systems: file readable only by the user.
/// </summary>
public sealed class SessionStore(string path)
{
    private static readonly byte[] Entropy = "Lumora.Launcher.Session"u8.ToArray();

    public AccountSession? Load()
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var data = File.ReadAllBytes(path);
            if (OperatingSystem.IsWindows())
                data = ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<AccountSession>(Encoding.UTF8.GetString(data));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Temporary read failure is not evidence of a corrupt session. Do not erase it.
            return null;
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        {
            try { Clear(); }
            catch (UnauthorizedAccessException) { }
            return null;
        }
    }

    public void Save(AccountSession session)
    {
        var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(session));
        if (OperatingSystem.IsWindows())
            data = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

        PrivateStateFile.Write(path, data);
    }

    public void Clear()
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}
