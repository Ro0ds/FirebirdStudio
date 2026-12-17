using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly HashSet<Guid> _observingAvailability = [];
    private readonly CancellationTokenSource _availabilityLifetime = new();

    private void InitializeDatabaseAvailability()
    {
        async Task RefreshSelectedAsync()
        {
            if (_connectionsList.SelectedItem is ConnectionListItem row)
                await ObserveAvailabilityAsync(row, _sessionManager.GetActiveSessions().FirstOrDefault(
                    session => session.ProfileId == row.Profile.Id));
        }

        this.FindControl<Button>("RefreshAvailabilityButton")!.Click += async (_, _) => await RefreshSelectedAsync();
        this.FindControl<MenuItem>("RefreshAvailabilityMenuItem")!.Click += async (_, _) => await RefreshSelectedAsync();
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        clock.Tick += (_, _) =>
        {
            foreach (var row in _connectionItems)
                row.RefreshAvailabilityAge();
            UpdateDatabaseAvailabilityStatus();
        };
        clock.Start();
        Closed += (_, _) =>
        {
            clock.Stop();
            _availabilityLifetime.Cancel();
            _availabilityLifetime.Dispose();
        };
    }

    private async Task ObserveAvailabilityAsync(ConnectionListItem row, ConnectionSessionInfo? session)
    {
        if (_availabilityLifetime.IsCancellationRequested)
            return;
        var profile = row.Profile;
        var token = _availabilityLifetime.Token;
        if (!_observingAvailability.Add(profile.Id))
            return;
        UpdateDatabaseAvailabilityStatus();
        var source = session is null ? DatabaseAvailabilitySource.Services : DatabaseAvailabilitySource.Sql;
        try
        {
            DatabaseAvailabilityObservation observation;
            if (session is not null)
            {
                observation = await Task.Run(() => _sessionManager.ObserveAvailabilityAsync(session, token), token);
            }
            else
            {
                string? savedPassword = null;
                string? notice = null;
                try { savedPassword = await _credentialStore.GetPasswordAsync(profile.Id); }
                catch (Exception error) { notice = T("CredentialStoreUnavailable", error.Message); }
                token.ThrowIfCancellationRequested();
                var prompt = new ConnectionPasswordWindow(profile.Name, savedPassword, notice, forAvailability: true);
                await prompt.ShowDialog(this);
                if (prompt.Password is not { } password)
                    return;
                prompt.ClearCapturedPassword();
                var resolved = await ((App)Avalonia.Application.Current!).EmbeddedEngines.ResolveAsync(profile,
                    new Progress<string>(version => _statusText.Text = T("DownloadingFirebirdEngine", version)), token);
                observation = await Task.Run(() => _sessionManager.ObserveAvailabilityAsync(resolved, password, token), token);
            }
            PublishAvailability(observation);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            PublishAvailability(new(DatabaseAvailabilityMode.Unknown, source, DateTimeOffset.UtcNow));
        }
        finally
        {
            _observingAvailability.Remove(profile.Id);
            if (!token.IsCancellationRequested)
                UpdateDatabaseAvailabilityStatus();
        }

        void PublishAvailability(DatabaseAvailabilityObservation observation)
        {
            if (!token.IsCancellationRequested && _connectionItems.Contains(row) && row.Profile == profile &&
                _sessionManager.GetActiveSessions().FirstOrDefault(active => active.ProfileId == profile.Id) == session)
                row.SetAvailability(observation);
        }
    }

    private void UpdateDatabaseAvailabilityStatus()
    {
        var row = _connectionsList.SelectedItem as ConnectionListItem;
        var refreshing = row is not null && _observingAvailability.Contains(row.Profile.Id);
        var text = this.FindControl<TextBlock>("DatabaseAvailabilityText")!;
        text.IsVisible = row is not null;
        text.Text = refreshing ? T("AvailabilityRefreshing") : row?.AvailabilityText;
        ToolTip.SetTip(text, row?.AvailabilityDetails);
        var enabled = row is not null && !refreshing && !_pendingConnectionChanges.Contains(row.Profile.Id);
        this.FindControl<Button>("RefreshAvailabilityButton")!.IsEnabled = enabled;
        this.FindControl<MenuItem>("RefreshAvailabilityMenuItem")!.IsEnabled = enabled;
    }
}
