using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumora.Launcher.App.Services;
using Lumora.Contracts;

namespace Lumora.Launcher.App.ViewModels;

public partial class ServersViewModel : ViewModelBase
{
    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private readonly SemaphoreSlim _detailsThrottle = new(4);
    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _detailsCts;
    private Task _detailsTask = Task.CompletedTask;
    private bool _isActive;
    private readonly Dictionary<ServerCardViewModel, LauncherServerDto> _pendingListings = [];

    public ServersViewModel(AppServices services, ShellViewModel shell)
    {
        _services = services;
        _shell = shell;
    }

    public ObservableCollection<ServerCardViewModel> Servers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial string? LoadError { get; set; }

    [ObservableProperty]
    public partial string Summary { get; set; } = "";

    public bool IsEmpty => !IsLoading && LoadError is null && Servers.Count == 0;

    public void Activate()
    {
        if (_isActive)
            return;
        _isActive = true;
        RefreshCommand.Execute(null);
    }

    public void Deactivate()
    {
        _isActive = false;
        _refreshCts?.Cancel();
        _detailsCts?.Cancel();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsLoading)
            return;
        var refreshCts = new CancellationTokenSource();
        _refreshCts = refreshCts;
        IsLoading = true;
        LoadError = null;
        var catalogConfirmed = false;
        try
        {
            var list = await _services.Api.GetServersAsync(_shell.Session, refreshCts.Token);
            refreshCts.Token.ThrowIfCancellationRequested();
            // The catalog requires a valid launcher session, even when there are no servers.
            catalogConfirmed = true;
            _shell.Connection = ProfileConnection.Confirmed;
            // A build can be shared by several servers. Progress belongs to the server card
            // where the player started the operation, never to another server using its build.
            var busy = Servers.Where(s => s.IsBusy).ToDictionary(s => s.Dto.Id);
            foreach (var pending in _pendingListings.Keys)
                pending.PropertyChanged -= OnBusyCardChanged;
            _pendingListings.Clear();
            Servers.Clear();
            foreach (var dto in list)
            {
                if (!busy.TryGetValue(dto.Id, out var card))
                    card = NewCard(dto);
                else if (card.Dto != dto)
                {
                    // Don't retarget an already running install or session to new metadata.
                    // Keep only the most recent listing and apply it when the operation finishes.
                    _pendingListings.Add(card, dto);
                    card.PropertyChanged += OnBusyCardChanged;
                }
                Servers.Add(card);
            }
            UpdateSummary();
            await StartDetailsAsync(Servers.ToArray());
        }
        catch (Lumora.Launcher.Core.Services.SessionExpiredException)
        {
            _shell.Connection = ProfileConnection.Unconfirmed;
            _services.Toasts.Error("Сессия истекла — войдите заново");
            _shell.LogoutCommand.Execute(null);
        }
        catch (OperationCanceledException) when (refreshCts.IsCancellationRequested)
        {
            // Leaving the server page cancels the in-flight list request.
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            _shell.Connection = ProfileConnection.Unconfirmed;
            LoadError = $"Сервер {_services.Settings.AuthServerUrl} недоступен. Проверьте интернет или адрес в настройках.";
        }
        catch (Exception e)
        {
            if (!catalogConfirmed)
                _shell.Connection = ProfileConnection.Unconfirmed;
            LoadError = "Не удалось загрузить список серверов: " + e.Message;
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, refreshCts))
                _refreshCts = null;
            refreshCts.Dispose();
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private ServerCardViewModel NewCard(LauncherServerDto dto) => new(_services, _shell, dto, UpdateSummary);

    private void OnBusyCardChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ServerCardViewModel card || e.PropertyName != nameof(ServerCardViewModel.IsBusy)
            || card.IsBusy || !_pendingListings.Remove(card, out var dto))
            return;
        card.PropertyChanged -= OnBusyCardChanged;

        var index = Servers.IndexOf(card);
        if (index < 0)
            return;
        var latest = NewCard(dto);
        Servers[index] = latest;
        UpdateSummary();
        if (_isActive && _detailsCts is { } cts)
            _ = LoadDetailsAsync([latest], cts.Token);
    }

    private async Task StartDetailsAsync(IReadOnlyList<ServerCardViewModel> cards)
    {
        await CancelDetailsAsync();
        if (!_isActive || cards.Count == 0)
            return;

        var cts = new CancellationTokenSource();
        _detailsCts = cts;
        _detailsTask = LoadDetailsAsync(cards, cts.Token);
    }

    private async Task CancelDetailsAsync()
    {
        var cts = _detailsCts;
        if (cts is null)
            return;

        _detailsCts = null;
        cts.Cancel();
        try
        {
            await _detailsTask;
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task LoadDetailsAsync(IReadOnlyList<ServerCardViewModel> cards, CancellationToken ct)
    {
        async Task LoadCardAsync(ServerCardViewModel card)
        {
            try
            {
                await _detailsThrottle.WaitAsync(ct);
                try
                {
                    await card.LoadDetailsAsync(ct);
                }
                finally
                {
                    _detailsThrottle.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Leaving the server page or refreshing cancels all outstanding details requests.
            }
            catch (Exception)
            {
                // A single card must not fault the rest of the server list refresh.
            }
        }

        await Task.WhenAll(cards.Select(LoadCardAsync));
    }

    private void UpdateSummary()
    {
        var players = Servers.Sum(s => s.Players);
        Summary = $"{Text.Plural(Servers.Count, "сервер", "сервера", "серверов")} · {Text.Plural(players, "игрок", "игрока", "игроков")} онлайн";
    }
}
