using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumora.Launcher.App.Services;
using Lumora.Launcher.Core.Services;
using Material.Icons;

namespace Lumora.Launcher.App.ViewModels;

public sealed record NavItem(string Title, MaterialIconKind Icon, ViewModelBase Page);

/// <summary>Result of the last authenticated request observed by the profile header, not Minecraft presence.</summary>
public enum ProfileConnection
{
    Unknown,
    Confirmed,
    Unconfirmed,
}

/// <summary>Main window after login: sidebar navigation and the current page.</summary>
public partial class ShellViewModel : ViewModelBase
{
    private readonly AppServices _services;
    private readonly Action _onLoggedOut;

    public ShellViewModel(AppServices services, AccountSession session, Action onLoggedOut,
        ProfileConnection initialConnection = ProfileConnection.Unknown)
    {
        _services = services;
        _onLoggedOut = onLoggedOut;
        Session = session;
        Connection = initialConnection;

        Console = new ConsoleViewModel(services);
        Servers = new ServersViewModel(services, this);
        Skin = new SkinViewModel(services, this);
        Settings = new SettingsViewModel(services);

        NavItems =
        [
            new("Серверы", MaterialIconKind.ServerOutline, Servers),
            new("Скин", MaterialIconKind.TshirtCrewOutline, Skin),
            new("Настройки", MaterialIconKind.CogOutline, Settings),
            new("Консоль", MaterialIconKind.Console, Console),
        ];
        CurrentPage = Servers;
        SelectedNav = NavItems[0];

        _ = LoadSkinAsync();
    }

    public AccountSession Session { get; private set; }

    /// <summary>Replaces the session (new token or skin) and keeps the remembered copy in sync.</summary>
    public void UpdateSession(AccountSession session)
    {
        Session = session;
        if (_services.Sessions?.Load() is not null)
            _services.Sessions.Save(session);
    }

    /// <summary>PNG of the current skin (to re-upload with another model).</summary>
    public byte[]? SkinPng { get; private set; }
    public string PlayerName => Session.PlayerName;
    public bool IsDemo => _services.IsDemo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileConnectionText), nameof(HasConfirmedConnection))]
    public partial ProfileConnection Connection { get; set; }

    public bool HasConfirmedConnection => !IsDemo && Connection == ProfileConnection.Confirmed;
    public string ProfileConnectionText => IsDemo ? "Локальный профиль" : Connection switch
    {
        ProfileConnection.Confirmed => "Связь подтверждена",
        ProfileConnection.Unconfirmed => "Связь не подтверждена",
        _ => "Связь не проверена",
    };
    public Appearance Appearance => _services.Appearance;
    public string Version => typeof(ShellViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    public ServersViewModel Servers { get; }
    public SkinViewModel Skin { get; }
    public SettingsViewModel Settings { get; }
    public ConsoleViewModel Console { get; }

    public IReadOnlyList<NavItem> NavItems { get; }

    [ObservableProperty]
    public partial NavItem? SelectedNav { get; set; }

    [ObservableProperty]
    public partial ViewModelBase CurrentPage { get; set; }

    /// <summary>Player skin shared by the sidebar avatar and the skin page.</summary>
    [ObservableProperty]
    public partial Bitmap? SkinBitmap { get; set; }

    [ObservableProperty]
    public partial bool SlimModel { get; set; }

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is not null)
        {
            if (CurrentPage == Servers && value.Page != Servers)
                Servers.Deactivate();
            CurrentPage = value.Page;
            if (value.Page == Servers)
                Servers.Activate();
        }
    }

    /// <summary>Opens a page that is not in the sidebar (e.g. build settings).</summary>
    public void OpenSubPage(ViewModelBase page)
    {
        if (CurrentPage == Servers)
            Servers.Deactivate();
        SelectedNav = null;
        CurrentPage = page;
    }

    public void GoTo(ViewModelBase page)
    {
        foreach (var item in NavItems)
        {
            if (item.Page == page)
            {
                SelectedNav = item;
                return;
            }
        }
    }

    public void ShowConsole() => GoTo(Console);

    public void SetSkin(byte[] png, bool slim)
    {
        SkinPng = png;
        using var stream = new MemoryStream(png);
        SkinBitmap = new Bitmap(stream);
        SlimModel = slim;
    }

    private async Task LoadSkinAsync()
    {
        try
        {
            if (await _services.Api.GetSkinAsync(Session) is { } png)
                SetSkin(png, Session.SlimModel);
        }
        catch (Exception)
        {
            // Default avatar is shown when the skin cannot be loaded.
        }
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        Servers.Deactivate();
        try
        {
            await _services.Api.LogoutAsync(Session);
        }
        catch (Exception)
        {
            // Logging out locally is enough if the server is unreachable.
        }
        _onLoggedOut();
    }
}
