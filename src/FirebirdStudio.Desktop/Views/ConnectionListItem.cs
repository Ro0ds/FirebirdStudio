using System.ComponentModel;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed class ConnectionListItem(ConnectionProfile profile) : INotifyPropertyChanged
{
    public ConnectionProfile Profile { get; private set; } = profile;
    public bool IsConnected { get; private set; }
    public string Status => T(IsConnected ? "Connected" : "NotConnected");
    public string AccessibleName => $"{Profile.Name}, {Status}, {AvailabilityText}";
    private DatabaseAvailabilityObservation? _availability;
    private bool _availabilitySessionEnded;
    private bool _availabilityStale;
    public string AvailabilityText
    {
        get
        {
            var mode = T($"AvailabilityMode{_availability?.Mode ?? DatabaseAvailabilityMode.Unknown}");
            return _availabilityStale ? T("AvailabilityStale", mode) : T("AvailabilityLabel", mode);
        }
    }
    public string AvailabilityDetails => _availability is { } observation
        ? T("AvailabilityDetails", AvailabilityText, T($"AvailabilitySource{observation.Source}"), observation.ObservedAt.ToLocalTime().ToString("G"))
        : T("AvailabilityNotObserved");
    public string Endpoint
    {
        get
        {
            if (Profile.ServerType == ConnectionServerType.Embedded)
                return T("EmbeddedDatabase");

            var host = Profile.Host ?? string.Empty;
            if (host.Contains(':') && !host.StartsWith('['))
                host = $"[{host}]";
            return $"{host}:{Profile.Port}";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void UpdateProfile(ConnectionProfile updatedProfile)
    {
        if (Profile != updatedProfile)
        {
            _availability = null;
            _availabilityStale = false;
            NotifyAvailabilityChanged();
        }
        Profile = updatedProfile;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Profile)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Endpoint)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
    }

    public void UpdateConnectionState(bool isConnected)
    {
        if (IsConnected == isConnected)
            return;

        IsConnected = isConnected;
        if (!isConnected)
        {
            _availabilitySessionEnded = true;
            RefreshAvailabilityAge();
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsConnected)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
    }

    public void SetAvailability(DatabaseAvailabilityObservation observation)
    {
        _availability = observation;
        _availabilitySessionEnded = observation.Source == DatabaseAvailabilitySource.Sql && !IsConnected;
        _availabilityStale = observation.IsStale(DateTimeOffset.UtcNow, _availabilitySessionEnded);
        NotifyAvailabilityChanged();
    }

    public void RefreshAvailabilityAge()
    {
        var stale = _availability?.IsStale(DateTimeOffset.UtcNow, _availabilitySessionEnded) == true;
        if (stale == _availabilityStale)
            return;
        _availabilityStale = stale;
        NotifyAvailabilityChanged();
    }

    private void NotifyAvailabilityChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvailabilityText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvailabilityDetails)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
    }
}
