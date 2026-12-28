using Lumora.Contracts;
using Lumora.Launcher.App.Services;
using Lumora.Launcher.App.Services.Demo;
using Lumora.Launcher.App.ViewModels;
using Lumora.Launcher.Core.Services;
using Lumora.Launcher.Core.Settings;
using Lumora.Shared.Status;

namespace Lumora.Launcher.Tests;

public sealed class ServerCardIdentityTests
{
    private static readonly LauncherBuildSummaryDto SharedBuild = new(Guid.NewGuid(), "Shared", 1, "1.21.1", LoaderType.Vanilla, null);
    private static readonly AccountSession Dummy = new("test", "test", Guid.NewGuid(), "Test", null, false);
    private static LauncherServerDto Server(string name, string host, int port = 25565) =>
        new(Guid.NewGuid(), name, null, host, port, null, false, false, SharedBuild);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_preserves_independent_cards_for_servers_sharing_a_build(bool bothBusy)
    {
        var a = Server("First", "first.invalid");
        var b = Server("Second", "second.invalid", 25566);
        var api = new LocalApi([a, b]);
        var vm = MakeServers(api);
        await vm.RefreshCommand.ExecuteAsync(null);
        var first = vm.Servers[0];
        var second = vm.Servers[1];
        first.IsInstalling = true;
        second.IsRunning = bothBusy;
        api.List = [b, a];
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Null(vm.LoadError);
        Assert.Equal(new[]{ b.Id, a.Id }, vm.Servers.Select(c => c.Dto.Id));
        Assert.Equal("second.invalid:25566", vm.Servers[0].Address);
        Assert.Equal("first.invalid", vm.Servers[1].Address);
        Assert.Same(first, vm.Servers[1]);
        Assert.Equal(bothBusy, vm.Servers[0].IsRunning);
        if (bothBusy) Assert.Same(second, vm.Servers[0]);
    }

    [Fact]
    public async Task Endpoint_change_is_applied_after_busy_operation_without_retargeting_it()
    {
        var a = Server("Original", "old.invalid");
        var api = new LocalApi([a]);
        var vm = MakeServers(api);
        await vm.RefreshCommand.ExecuteAsync(null);
        var active = vm.Servers[0];
        active.IsRunning = true;
        api.List = [a with { Address = "next.invalid" }];
        await vm.RefreshCommand.ExecuteAsync(null);
        api.List = [a with { Address = "newest.invalid", Port = 25568, Name = "Renamed" }];
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Same(active, Assert.Single(vm.Servers));
        Assert.Equal("old.invalid", active.Address);
        active.IsRunning = false;
        var latest = Assert.Single(vm.Servers);
        Assert.Equal(a.Id, latest.Dto.Id);
        Assert.Equal("newest.invalid:25568", latest.Address);
        Assert.Equal("Renamed", latest.Name);
        Assert.False(latest.IsBusy);
        api.List = [a];
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("old.invalid", Assert.Single(vm.Servers).Address);
    }

    [Fact]
    public async Task Removed_busy_server_cannot_replace_another_card_on_completion()
    {
        var a = Server("Old", "old.invalid");
        var b = Server("New", "new.invalid");
        var api = new LocalApi([a]);
        var vm = MakeServers(api);
        await vm.RefreshCommand.ExecuteAsync(null);
        var removed = vm.Servers[0];
        removed.IsInstalling = true;
        api.List = [a with { Address = "changed.invalid" }];
        await vm.RefreshCommand.ExecuteAsync(null);
        api.List = [b];
        await vm.RefreshCommand.ExecuteAsync(null);
        removed.IsInstalling = false;
        var current = Assert.Single(vm.Servers);
        Assert.Equal(b.Id, current.Dto.Id);
        Assert.Equal("new.invalid", current.Address);
    }

    [Fact]
    public async Task Demo_api_has_stable_distinct_server_ids()
    {
        var api = new DemoLumoraApi();
        var first = await api.GetServersAsync(Dummy);
        var second = await api.GetServersAsync(Dummy);
        Assert.Equal(first.Count, first.Select(s => s.Id).Distinct().Count());
        Assert.DoesNotContain(first, s => s.Id == Guid.Empty || s.Id == s.Build.Id);
        Assert.Equal(first.Select(s => s.Id), second.Select(s => s.Id));
    }

    [Fact]
    public async Task Server_card_distinguishes_ping_failure_from_offline_and_online()
    {
        var api = new LocalApi([Server("Status", "status.invalid")]);
        var vm = MakeServers(api);
        await vm.RefreshCommand.ExecuteAsync(null);
        var card = Assert.Single(vm.Servers);

        card.Status = ServerStatus.Unknown;
        Assert.Equal("Нет ответа от сервера", card.StatusText);
        card.Status = ServerStatus.Offline;
        Assert.Equal("Не в сети", card.StatusText);
        card.Status = new ServerStatus(true, 2, 20, 45, null);
        Assert.Equal("2 / 20 · 45 мс", card.StatusText);
    }

    private static ServersViewModel MakeServers(LocalApi api)
    {
        // In-memory API/status/game; settings directory is unique and never created.
        var paths = new LauncherPaths(Path.Combine(Path.GetTempPath(), "lumora-cards-" + Guid.NewGuid().ToString("N")));
        var services = new AppServices(new SettingsStore(paths), api, new DemoGameService(), new LocalStatus(), true);
        return new ShellViewModel(services, Dummy, () => {}).Servers;
    }

    private sealed class LocalStatus : IServerStatusService
    {
        public Task<ServerStatus> GetStatusAsync(string address, int port, CancellationToken ct = default) =>
            Task.FromResult(ServerStatus.Offline);
    }

    private sealed class LocalApi(IReadOnlyList<LauncherServerDto> list) : ILumoraApi
    {
        public IReadOnlyList<LauncherServerDto> List { get; set; } = list;
        public Task<IReadOnlyList<LauncherServerDto>> GetServersAsync(AccountSession session, CancellationToken ct = default) => Task.FromResult(List);
        public Task<byte[]?> GetSkinAsync(AccountSession session, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<BuildManifestDto> GetManifestAsync(AccountSession session, Guid buildId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountSession> LoginAsync(string login, string password, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(AccountSession session, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountSession> RefreshAsync(AccountSession session, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountSession> UploadSkinAsync(AccountSession session, byte[] png, bool slim, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
