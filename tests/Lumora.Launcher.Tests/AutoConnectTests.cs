using Lumora.Contracts;
using Lumora.Launcher.App.Services;
using Lumora.Launcher.App.Services.Demo;
using Lumora.Launcher.App.ViewModels;
using Lumora.Launcher.Core.Game;
using Lumora.Launcher.Core.Services;
using Lumora.Launcher.Core.Settings;

namespace Lumora.Launcher.Tests;

public sealed class AutoConnectTests
{
    private static readonly LauncherBuildSummaryDto Build = new(Guid.NewGuid(), "Shared test build", 2, "1.21.1", LoaderType.Vanilla, null);
    private static readonly LauncherServerDto Server = new(Guid.NewGuid(), "Target", null,
        "target.invalid", 25575, null, true, true, Build);
    private static readonly AccountSession Session = new("test", "test", Guid.NewGuid(), "Test", null, false);

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public void Resolves_server_recommendation_only_when_no_player_preference(bool? preference, bool recommendation, bool connects)
    {
        var global = new LauncherSettings { Game = { AutoConnect = preference } };
        var effective = SettingsResolver.Resolve(global, null);
        var arguments = GameService.QuickPlayArguments(Server with { AutoConnect = recommendation, Port = 25565 }, effective);

        Assert.Equal(preference, effective.AutoConnect);
        if (connects)
            Assert.Equal(new[] { "--quickPlayMultiplayer", "target.invalid" }, arguments);
        else
            Assert.Empty(arguments);
    }

    [Theory]
    [InlineData(false, null, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, false)]
    public void Applies_active_instance_preference_then_global(bool global, bool? instance, bool overrides, bool result)
    {
        var settings = new LauncherSettings { Game = { AutoConnect = global } };
        var build = new InstanceSettings { OverrideGlobal = overrides, Game = { AutoConnect = instance } };
        Assert.Equal(result, SettingsResolver.Resolve(settings, build).AutoConnect);
    }

    [Theory]
    [InlineData(InstanceState.NotInstalled, false)]
    [InlineData(InstanceState.UpdateAvailable, false)]
    [InlineData(InstanceState.Ready, false)]
    [InlineData(InstanceState.Ready, true)]
    public async Task Clicking_the_card_obeys_player_preference_after_install_or_update(InstanceState initial, bool preference)
    {
        var root = Directory.CreateTempSubdirectory("lumora-autojoin-");
        try
        {
            var game = new RecordingGameService(initial);
            var services = MakeServices(root.FullName, game);
            services.Settings.OnGameStart = LauncherVisibility.KeepOpen;
            services.Settings.ShowGameConsole = false;
            // These are user-selected manual hooks; the fake captures them without ever executing them.
            services.Settings.Game.PreLaunchCommand = "sample-prelaunch";
            services.Settings.Game.PostExitCommand = "sample-postexit";
            var shell = new ShellViewModel(services, Session, () => {});
            var card = new ServerCardViewModel(services, shell, Server, () => {});
            var settings = new InstanceSettingsViewModel(services, shell, card);
            settings.OverrideGlobal = true;
            settings.Editor.SelectedAutoConnect = settings.Editor.AutoConnectOptions.Single(choice => choice.Value == preference);
            Assert.Equal(preference, services.Store.LoadInstance(services.Settings, Build.Id).Game.AutoConnect);

            if (initial != InstanceState.Ready)
            {
                await card.PrimaryCommand.ExecuteAsync(null);
                Assert.Same(Build, game.Installed);
                Assert.Null(game.Launched);
                Assert.Equal(InstanceState.Ready, card.State);
            }

            await card.PrimaryCommand.ExecuteAsync(null);
            Assert.Same(Server, game.Launched);
            Assert.Equal("target.invalid:25575", card.Address);
            Assert.True(game.Launched!.AddToServerList); // The chosen server is still available for manual join.
            if (preference)
                Assert.Equal(new[] { "--quickPlayMultiplayer", "target.invalid:25575" }, game.Arguments);
            else
                Assert.Empty(game.Arguments);
            Assert.Equal("sample-prelaunch", game.LaunchSettings!.PreLaunchCommand);
            Assert.Equal("sample-postexit", game.LaunchSettings!.PostExitCommand);
        }
        finally
        {
            // Delete only our random OS temporary profile; never a player profile or installed instance.
            var full = Path.GetFullPath(root.FullName);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            Assert.Equal(temp, Path.GetDirectoryName(full), ignoreCase: OperatingSystem.IsWindows());
            Assert.StartsWith("lumora-autojoin-", Path.GetFileName(full), StringComparison.Ordinal);
            Assert.False((root.Attributes & FileAttributes.ReparsePoint) != 0);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Editing_unrelated_setting_does_not_persist_an_autoconnect_choice()
    {
        var paths = new LauncherPaths(Path.Combine(Path.GetTempPath(), "lumora-autojoin-unused-" + Guid.NewGuid().ToString("N")));
        var services = MakeServices(paths.Root, new RecordingGameService(InstanceState.Ready));
        var target = new GameSettings();
        var effective = new GameSettings { AutoConnect = true };
        var editor = new GameSettingsEditorViewModel(services, target, effective, 0, () => {}, editingInstance: true);
        Assert.Null(editor.SelectedAutoConnect!.Value);

        editor.Fullscreen = true;
        Assert.Null(target.AutoConnect);
        editor.SelectedAutoConnect = editor.AutoConnectOptions.Single(choice => choice.Value is false);
        Assert.False(target.AutoConnect);
        editor.SelectedAutoConnect = editor.AutoConnectOptions.Single(choice => choice.Value is null);
        Assert.Null(target.AutoConnect);
    }

    private static AppServices MakeServices(string root, IGameService game) =>
        new(new SettingsStore(new LauncherPaths(root)), new LocalApi(), game, new DemoServerStatusService(), true);

    private sealed class RecordingGameService(InstanceState state) : IGameService
    {
        public LauncherBuildSummaryDto? Installed { get; private set; }
        public LauncherServerDto? Launched { get; private set; }
        public GameSettings? LaunchSettings { get; private set; }
        public string[] Arguments { get; private set; } = [];

        public InstanceState GetState(LauncherBuildSummaryDto build) => state;
        public void MarkForReinstall(Guid buildId) => state = InstanceState.NotInstalled;

        public Task InstallAsync(AccountSession session, LauncherBuildSummaryDto build, IProgress<InstallProgress> progress,
            CancellationToken ct = default)
        {
            Installed = build;
            state = InstanceState.Ready;
            return Task.CompletedTask;
        }

        public Task<int> LaunchAsync(AccountSession session, LauncherServerDto server, GameSettings settings,
            Action<string> log, CancellationToken ct = default)
        {
            Launched = server;
            LaunchSettings = settings;
            Arguments = GameService.QuickPlayArguments(server, settings);
            return Task.FromResult(0);
        }
    }

    private sealed class LocalApi : ILumoraApi
    {
        public Task<IReadOnlyList<LauncherServerDto>> GetServersAsync(AccountSession session, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LauncherServerDto>>([]);

        public Task<byte[]?> GetSkinAsync(AccountSession session, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<BuildManifestDto> GetManifestAsync(AccountSession session, Guid buildId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountSession> LoginAsync(string login, string password, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(AccountSession session, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountSession> RefreshAsync(AccountSession session, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountSession> UploadSkinAsync(AccountSession session, byte[] png, bool slim, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
