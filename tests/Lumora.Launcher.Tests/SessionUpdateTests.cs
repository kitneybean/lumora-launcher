using Lumora.Launcher.Core.Api;
using Lumora.Launcher.Core.Services;

namespace Lumora.Launcher.Tests;

public class SessionUpdateTests
{
    [Fact]
    public void Session_remains_readable_after_temporary_sharing_conflict()
    {
        var dir = Directory.CreateTempSubdirectory("lumora-session-test-");
        try
        {
            var path = Path.Combine(dir.FullName, "session.dat");
            var store = new SessionStore(path);
            var session = new AccountSession("synthetic-value", "client", Guid.NewGuid(), "Player", null, false);
            store.Save(session);
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Null(store.Load());
            Assert.Equal(session, store.Load());
            Assert.Single(dir.GetFiles());
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        finally { dir.Delete(recursive: true); }
    }
}
