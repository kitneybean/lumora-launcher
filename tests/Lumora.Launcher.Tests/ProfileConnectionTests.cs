using Lumora.Contracts;
using Lumora.Launcher.App.Services;
using Lumora.Launcher.App.Services.Demo;
using Lumora.Launcher.App.ViewModels;
using Lumora.Launcher.Core.Api;
using Lumora.Launcher.Core.Services;
using Lumora.Launcher.Core.Settings;

namespace Lumora.Launcher.Tests;

public sealed class ProfileConnectionTests
{
    private static readonly AccountSession Session = new("fixture-session", "fixture-client", Guid.NewGuid(), "Player", null, false);

    [Fact]
    public async Task Saved_profile_is_preserved_when_auth_is_unreachable_and_authenticated_catalog_can_confirm_connection()
    {
        var root = Directory.CreateTempSubdirectory("lumora-profile-status-");
        try
        {
            var store = new SessionStore(Path.Combine(root.FullName, "session.dat"));
            store.Save(Session);
            var api = new LocalApi { RefreshError = new HttpRequestException("synthetic offline") };
            var services = MakeServices(api, root.FullName, store);
            var vm = new MainWindowViewModel(services);
            var shell = Assert.IsType<ShellViewModel>(vm.CurrentScreen);

            Assert.Equal(ProfileConnection.Unconfirmed, shell.Connection);
            Assert.False(shell.HasConfirmedConnection);
            Assert.Equal("Связь не подтверждена", shell.ProfileConnectionText);
            Assert.Equal(Session, store.Load());

            api.Catalog.SetException(new HttpRequestException("synthetic offline"));
            await shell.Servers.RefreshCommand.ExecutionTask!;
            Assert.False(shell.HasConfirmedConnection);
            Assert.Equal(Session, store.Load());
            Assert.Equal(1, api.CatalogRequests);

            api.Catalog = NewCatalog();
            api.Catalog.SetResult([]);
            await shell.Servers.RefreshCommand.ExecuteAsync(null);
            Assert.True(shell.HasConfirmedConnection);
            Assert.Equal(ProfileConnection.Confirmed, shell.Connection);
            Assert.Equal(Session, store.Load());
            Assert.Equal(2, api.CatalogRequests);
            Assert.Equal(1, api.RefreshRequests);
        }
        finally
        {
            var full = Path.GetFullPath(root.FullName);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            Assert.Equal(temp, Path.GetDirectoryName(full), ignoreCase: OperatingSystem.IsWindows());
            Assert.StartsWith("lumora-profile-status-", Path.GetFileName(full), StringComparison.Ordinal);
            Assert.False((root.Attributes & FileAttributes.ReparsePoint) != 0);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Successful_login_is_confirmed_but_subsequent_catalog_timeout_is_unconfirmed()
    {
        var api = new LocalApi();
        var main = new MainWindowViewModel(MakeServices(api, UnusedRoot()));
        var login = Assert.IsType<LoginViewModel>(main.CurrentScreen);
        login.Login = "fixture";
        login.Password = "fixture";
        await login.LoginCommand.ExecuteAsync(null);
        var shell = Assert.IsType<ShellViewModel>(main.CurrentScreen);
        Assert.True(shell.HasConfirmedConnection);
        Assert.Equal("Связь подтверждена", shell.ProfileConnectionText);

        api.Catalog.SetException(new TaskCanceledException("synthetic timeout, no navigation"));
        await shell.Servers.RefreshCommand.ExecutionTask!;
        Assert.False(shell.HasConfirmedConnection);
        Assert.Equal(ProfileConnection.Unconfirmed, shell.Connection);
        Assert.Same(shell, main.CurrentScreen);
    }

    [Fact]
    public async Task Cancelling_page_refresh_does_not_turn_unknown_into_online_or_failed()
    {
        var api = new LocalApi();
        var shell = new ShellViewModel(MakeServices(api, UnusedRoot()), Session, () => {});
        Assert.Equal(ProfileConnection.Unknown, shell.Connection);
        shell.Servers.Deactivate();
        api.Catalog.SetResult([]);
        await shell.Servers.RefreshCommand.ExecutionTask!;
        Assert.False(shell.HasConfirmedConnection);
        Assert.Equal("Связь не проверена", shell.ProfileConnectionText);
        Assert.Null(shell.Servers.LoadError);
    }

    [Fact]
    public async Task Demo_data_never_shows_a_confirmed_server_connection()
    {
        var api = new LocalApi();
        var shell = new ShellViewModel(MakeServices(api, UnusedRoot(), demo: true), Session, () => {}, ProfileConnection.Confirmed);
        api.Catalog.SetResult([]);
        await shell.Servers.RefreshCommand.ExecutionTask!;
        Assert.True(shell.IsDemo);
        Assert.False(shell.HasConfirmedConnection);
        Assert.Equal("Локальный профиль", shell.ProfileConnectionText);
    }

    private static string UnusedRoot() => Path.Combine(Path.GetTempPath(), "lumora-profile-unused-" + Guid.NewGuid().ToString("N"));

    private static AppServices MakeServices(LocalApi api, string root, SessionStore? sessions = null, bool demo = false)
    {
        var result = new AppServices(new SettingsStore(new LauncherPaths(root)), api,
            new DemoGameService(), new DemoServerStatusService(), demo) { Sessions = sessions };
        result.Settings.CheckUpdates = false;
        return result;
    }

    private static TaskCompletionSource<IReadOnlyList<LauncherServerDto>> NewCatalog() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class LocalApi : ILumoraApi
    {
        public Exception? RefreshError { get; init; }
        public TaskCompletionSource<IReadOnlyList<LauncherServerDto>> Catalog { get; set; } = NewCatalog();
        public int CatalogRequests { get; private set; }
        public int RefreshRequests { get; private set; }

        public Task<AccountSession> RefreshAsync(AccountSession session, CancellationToken ct = default)
        {
            RefreshRequests++;
            return RefreshError is { } e ? Task.FromException<AccountSession>(e) : Task.FromResult(Session);
        }

        public Task<IReadOnlyList<LauncherServerDto>> GetServersAsync(AccountSession session, CancellationToken ct = default)
        {
            CatalogRequests++;
            return Catalog.Task;
        }

        public Task<AccountSession> LoginAsync(string login, string password, CancellationToken ct = default) => Task.FromResult(Session);
        public Task<byte[]?> GetSkinAsync(AccountSession session, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<BuildManifestDto> GetManifestAsync(AccountSession session, Guid buildId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(AccountSession session, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountSession> UploadSkinAsync(AccountSession session, byte[] png, bool slim, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
