using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Eslinga.Gui.Localization;

namespace Eslinga.Gui.UI.Workbench;

/// <summary>
/// Root ViewModel for Eslinga's MainWindow workbench coordinating tabs, shortcuts, and child views.
/// </summary>
public sealed class WorkbenchViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Action<Action> _uiPost;
    private readonly IDisposable _stateSubscription;
    private TrayEngineState _lastObservedEngineState;
    private int _activeTabIndex;
    private bool _disposed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public WorkbenchViewModel(
        TrayFlyoutViewModel trayVm,
        ContainersViewModel containersVm,
        LanPortsViewModel lanPortsVm,
        EngineMaintenanceViewModel engineMaintenanceVm,
        SettingsViewModel settingsVm,
        Action<Action>? uiPost = null)
    {
        Tray = trayVm ?? throw new ArgumentNullException(nameof(trayVm));
        Containers = containersVm ?? throw new ArgumentNullException(nameof(containersVm));
        LanPorts = lanPortsVm ?? throw new ArgumentNullException(nameof(lanPortsVm));
        EngineMaintenance = engineMaintenanceVm ?? throw new ArgumentNullException(nameof(engineMaintenanceVm));
        Settings = settingsVm ?? throw new ArgumentNullException(nameof(settingsVm));
        _uiPost = uiPost ?? (action => action());
        _lastObservedEngineState = Tray.EngineState;

        L.PropertyChanged += OnLocalizationChanged;
        Tray.PropertyChanged += OnTrayPropertyChanged;
        _stateSubscription = Tray.StateObservable.Subscribe(new DelegateObserver<EngineStateSnapshot>(OnStateSnapshot));
        Containers.RunningContainers.CollectionChanged += OnCountsCollectionChanged;
        Containers.StoppedContainers.CollectionChanged += OnCountsCollectionChanged;
        LanPorts.Rows.CollectionChanged += OnCountsCollectionChanged;
    }

    public TrayFlyoutViewModel Tray { get; }
    public LocalizationService L => Tray.L;
    public ContainersViewModel Containers { get; }
    public LanPortsViewModel LanPorts { get; }
    public EngineMaintenanceViewModel EngineMaintenance { get; }
    public SettingsViewModel Settings { get; }

    public bool ShowAdminBadge => Tray.ShowAdminBadge;
    public string StatusSubtitle => Tray.StatusSubtitle;

    public int ActiveTabIndex
    {
        get => _activeTabIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, 3);
            if (_activeTabIndex == clamped) return;
            _activeTabIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTabContainers));
            OnPropertyChanged(nameof(IsTabLanPorts));
            OnPropertyChanged(nameof(IsTabEngineMaintenance));
            OnPropertyChanged(nameof(IsTabSettings));
            OnPropertyChanged(nameof(ShortcutHints));
            _ = RefreshActiveTabAsync();
        }
    }

    public bool IsTabContainers => _activeTabIndex == 0;
    public bool IsTabLanPorts => _activeTabIndex == 1;
    public bool IsTabEngineMaintenance => _activeTabIndex == 2;
    public bool IsTabSettings => _activeTabIndex == 3;

    public string ShortcutHints => _activeTabIndex == 0
        ? L.ShortcutHintsContainers
        : L.ShortcutHintsOtherTabs;

    public string FooterCounts => L.FormatWorkbenchCounts(
        Containers.RunningContainers.Count,
        Containers.RunningContainers.Count + Containers.StoppedContainers.Count,
        LanPorts.Rows.Count);

    public void SelectTab(int index) => ActiveTabIndex = index;

    public void SelectTabByName(string? tabName)
    {
        ActiveTabIndex = tabName?.Trim().ToLowerInvariant() switch
        {
            "lan" or "ports" or "lan-ports" => 1,
            "engine" or "maintenance" => 2,
            "settings" or "config" => 3,
            _ => 0
        };
    }

    public async Task RefreshActiveTabAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        switch (_activeTabIndex)
        {
            case 0:
                await Containers.RefreshContainersAsync(cancellationToken).ConfigureAwait(false);
                break;
            case 1:
                await LanPorts.RefreshAsync(cancellationToken).ConfigureAwait(false);
                break;
            case 2:
                await EngineMaintenance.RefreshAsync(cancellationToken).ConfigureAwait(false);
                break;
        }

        _uiPost(() => OnPropertyChanged(nameof(FooterCounts)));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        L.PropertyChanged -= OnLocalizationChanged;
        Tray.PropertyChanged -= OnTrayPropertyChanged;
        _stateSubscription.Dispose();
        Containers.RunningContainers.CollectionChanged -= OnCountsCollectionChanged;
        Containers.StoppedContainers.CollectionChanged -= OnCountsCollectionChanged;
        LanPorts.Rows.CollectionChanged -= OnCountsCollectionChanged;
        Containers.Dispose();
        LanPorts.Dispose();
        EngineMaintenance.Dispose();
    }

    private void OnStateSnapshot(EngineStateSnapshot snapshot)
    {
        TrayEngineState current = snapshot.EngineState;
        TrayEngineState previous = _lastObservedEngineState;
        _lastObservedEngineState = current;

        _uiPost(() =>
        {
            OnPropertyChanged(nameof(StatusSubtitle));
            OnPropertyChanged(nameof(FooterCounts));
        });

        if (current == TrayEngineState.Running && previous != TrayEngineState.Running && _activeTabIndex is 1 or 2)
        {
            _ = RefreshActiveTabAsync();
        }
    }

    private void OnCountsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => _uiPost(() => OnPropertyChanged(nameof(FooterCounts)));

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e)
    {
        _uiPost(() =>
        {
            OnPropertyChanged(nameof(L));
            OnPropertyChanged(nameof(ShortcutHints));
            OnPropertyChanged(nameof(FooterCounts));
        });
    }

    private void OnTrayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _uiPost(() =>
        {
            OnPropertyChanged(nameof(ShowAdminBadge));
            OnPropertyChanged(nameof(StatusSubtitle));
            OnPropertyChanged(nameof(FooterCounts));
        });
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
