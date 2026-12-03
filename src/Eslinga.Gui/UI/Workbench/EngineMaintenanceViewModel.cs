using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Eslinga.Gui.Localization;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;

namespace Eslinga.Gui.UI.Workbench;

/// <summary>
/// ViewModel for the Engine & Maintenance workbench tab (disks, install/update/uninstall, system log files).
/// </summary>
public sealed class EngineMaintenanceViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly TrayFlyoutViewModel _trayVm;
    private readonly Func<ConfigLoadResult> _getConfig;
    private readonly Func<ConfigLoadResult, IDockerApiClient> _dockerClientFactory;
    private readonly IInstallService _installService;
    private readonly IMaintenanceService _maintenanceService;
    private readonly IEslingaLogger _logger;
    private readonly Action<Action> _uiPost;

    private string _distroName = "Eslinga-Marco";
    private string _distroDiskPath = string.Empty;
    private string _distroDiskSizeText = "-";
    private string _dataDiskPath = string.Empty;
    private string _dataDiskSizeText = "-";
    private string _maxSizeText = "256 GB";
    private string _dockerVersionText = "-";
    private bool _createBackupBeforeUpdate = true;
    private bool _deleteDockerDataOnUninstall;
    private bool _removeConfigOnUninstall;
    private bool _confirmUninstall;
    private bool _isBusy;
    private double _progressPercent;
    private string _progressMessage = string.Empty;
    private int _selectedLogFileIndex;
    private string _systemLogContent = string.Empty;
    private CancellationTokenSource? _opCts;
    private bool _disposed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public EngineMaintenanceViewModel(
        TrayFlyoutViewModel trayVm,
        Func<ConfigLoadResult> getConfig,
        Func<ConfigLoadResult, IDockerApiClient> dockerClientFactory,
        IInstallService installService,
        IMaintenanceService maintenanceService,
        IEslingaLogger logger,
        Action<Action>? uiPost = null)
    {
        _trayVm = trayVm ?? throw new ArgumentNullException(nameof(trayVm));
        _getConfig = getConfig ?? throw new ArgumentNullException(nameof(getConfig));
        _dockerClientFactory = dockerClientFactory ?? throw new ArgumentNullException(nameof(dockerClientFactory));
        _installService = installService ?? throw new ArgumentNullException(nameof(installService));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _uiPost = uiPost ?? (action => action());

        L.PropertyChanged += (_, _) => _uiPost(() =>
        {
            OnPropertyChanged(nameof(L));
            RefreshDiskSummary();
        });
    }

    public LocalizationService L => _trayVm.L;
    public ObservableCollection<string> ConsoleLines { get; } = [];
    public string[] AvailableLogFiles { get; } = ["start.log", "expose.log", "app.log"];

    public string DistroName
    {
        get => _distroName;
        private set { if (_distroName != value) { _distroName = value; OnPropertyChanged(); } }
    }

    public string DistroDiskPath
    {
        get => _distroDiskPath;
        private set { if (_distroDiskPath != value) { _distroDiskPath = value; OnPropertyChanged(); } }
    }

    public string DistroDiskSizeText
    {
        get => _distroDiskSizeText;
        private set { if (_distroDiskSizeText != value) { _distroDiskSizeText = value; OnPropertyChanged(); } }
    }

    public string DataDiskPath
    {
        get => _dataDiskPath;
        private set { if (_dataDiskPath != value) { _dataDiskPath = value; OnPropertyChanged(); } }
    }

    public string DataDiskSizeText
    {
        get => _dataDiskSizeText;
        private set { if (_dataDiskSizeText != value) { _dataDiskSizeText = value; OnPropertyChanged(); } }
    }

    public string MaxSizeText
    {
        get => _maxSizeText;
        private set { if (_maxSizeText != value) { _maxSizeText = value; OnPropertyChanged(); } }
    }

    public string DockerVersionText
    {
        get => _dockerVersionText;
        private set { if (_dockerVersionText != value) { _dockerVersionText = value; OnPropertyChanged(); } }
    }

    public bool CreateBackupBeforeUpdate
    {
        get => _createBackupBeforeUpdate;
        set { if (_createBackupBeforeUpdate != value) { _createBackupBeforeUpdate = value; OnPropertyChanged(); } }
    }

    public bool DeleteDockerDataOnUninstall
    {
        get => _deleteDockerDataOnUninstall;
        set { if (_deleteDockerDataOnUninstall != value) { _deleteDockerDataOnUninstall = value; OnPropertyChanged(); } }
    }

    public bool RemoveConfigOnUninstall
    {
        get => _removeConfigOnUninstall;
        set { if (_removeConfigOnUninstall != value) { _removeConfigOnUninstall = value; OnPropertyChanged(); } }
    }

    public bool ConfirmUninstall
    {
        get => _confirmUninstall;
        set
        {
            if (_confirmUninstall == value) return;
            _confirmUninstall = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanUninstall));
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRunOperations));
            OnPropertyChanged(nameof(CanUninstall));
        }
    }

    public bool CanRunOperations => !_isBusy;
    public bool CanUninstall => !_isBusy && _confirmUninstall;

    public double ProgressPercent
    {
        get => _progressPercent;
        private set { if (Math.Abs(_progressPercent - value) > 0.01) { _progressPercent = value; OnPropertyChanged(); } }
    }

    public string ProgressMessage
    {
        get => _progressMessage;
        private set { if (_progressMessage != value) { _progressMessage = value; OnPropertyChanged(); } }
    }

    public bool HasConsoleOutput => ConsoleLines.Count > 0;

    public int SelectedLogFileIndex
    {
        get => _selectedLogFileIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, AvailableLogFiles.Length - 1);
            if (_selectedLogFileIndex == clamped) return;
            _selectedLogFileIndex = clamped;
            OnPropertyChanged();
            RefreshSystemLog();
        }
    }

    public string SystemLogContent
    {
        get => _systemLogContent;
        private set { if (_systemLogContent != value) { _systemLogContent = value; OnPropertyChanged(); } }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        _uiPost(() =>
        {
            RefreshDiskSummary();
            RefreshSystemLog();
        });

        try
        {
            using IDockerApiClient docker = _dockerClientFactory(_getConfig());
            DockerEngineStatus status = await docker.GetEngineStatusAsync(cancellationToken).ConfigureAwait(false);
            _uiPost(() =>
            {
                DockerVersionText = status.IsAvailable && !string.IsNullOrWhiteSpace(status.DockerVersion)
                    ? status.DockerVersion
                    : L.StateStopped;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            _uiPost(() => DockerVersionText = L.StateStopped);
        }
    }

    public async Task InstallOrRepairAsync(CancellationToken cancellationToken = default)
    {
        if (!_trayVm.ShowAdminBadge)
        {
            _trayVm.RequestElevationForAction("open-engine");
            return;
        }

        await RunOperationAsync(async (progress, ct) =>
        {
            ConfigLoadResult cfg = _getConfig();
            ConfigLocations locations = PathResolver.ResolveConfigLocations(cfg.ConfigPath);
            InstallResult result = await _installService
                .InstallAsync(locations, new InstallOptions(NonInteractive: true), progress, ct)
                .ConfigureAwait(false);

            AppendConsoleLine(result.Message);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Message);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateEngineAsync(CancellationToken cancellationToken = default)
    {
        if (_trayVm.GanchoClient is { } gancho && await gancho.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            bool backup = _createBackupBeforeUpdate;
            await RunOperationAsync(async (progress, ct) =>
            {
                progress.Report(new OperationProgress("update", "Running update via Eslinga Gancho...", 20, 100));
                GanchoResponse resp = await gancho
                    .SendAsync(new GanchoRequest(GanchoCommands.Update, CreateBackup: backup, ConfigPath: _getConfig().ConfigPath), TimeSpan.FromMinutes(10), ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(resp.Message))
                {
                    AppendConsoleLine(resp.Message);
                }

                if (!resp.Ok)
                {
                    throw new InvalidOperationException(resp.Message ?? "Update failed.");
                }
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_trayVm.ShowAdminBadge)
        {
            _trayVm.RequestElevationForAction("open-engine");
            return;
        }

        bool skipBackup = !_createBackupBeforeUpdate;
        await RunOperationAsync(async (progress, ct) =>
        {
            ConfigLoadResult cfg = _getConfig();
            UpdateResult result = await _maintenanceService
                .UpdateAsync(cfg, new UpdateOptions(SkipBackup: skipBackup), progress, ct)
                .ConfigureAwait(false);

            AppendConsoleLine(result.Message);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Message);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UninstallEngineAsync(CancellationToken cancellationToken = default)
    {
        if (!_confirmUninstall)
        {
            return;
        }

        if (!_trayVm.ShowAdminBadge)
        {
            _trayVm.RequestElevationForAction("open-engine");
            return;
        }

        bool deleteData = _deleteDockerDataOnUninstall;
        bool removeConfig = _removeConfigOnUninstall;

        await RunOperationAsync(async (progress, ct) =>
        {
            ConfigLoadResult cfg = _getConfig();
            UninstallResult result = await _maintenanceService
                .UninstallAsync(
                    cfg,
                    new UninstallOptions(
                        DeleteDockerData: deleteData,
                        RemoveConfiguration: removeConfig,
                        NonInteractive: true),
                    progress,
                    ct)
                .ConfigureAwait(false);

            AppendConsoleLine(result.Message);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Message);
            }
        }, cancellationToken).ConfigureAwait(false);

        _uiPost(() => ConfirmUninstall = false);
    }

    public void RefreshSystemLog()
    {
        try
        {
            ConfigLoadResult cfg = _getConfig();
            string fileName = AvailableLogFiles[_selectedLogFileIndex];
            string path = Path.Combine(cfg.Paths.Logs, fileName);

            if (!File.Exists(path))
            {
                SystemLogContent = L.NoLogsYet;
                return;
            }

            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader reader = new(fs);
            List<string> tail = [];
            while (reader.ReadLine() is { } line)
            {
                tail.Add(line);
                if (tail.Count > 500)
                {
                    tail.RemoveAt(0);
                }
            }

            SystemLogContent = tail.Count == 0
                ? L.NoLogsYet
                : string.Join(Environment.NewLine, tail);
        }
        catch (Exception ex)
        {
            SystemLogContent = ex.Message;
        }
    }

    public void CopySystemLog()
    {
        if (!string.IsNullOrWhiteSpace(SystemLogContent))
        {
            _trayVm.CopyText(SystemLogContent);
            ProgressMessage = L.StatusCopied(AvailableLogFiles[_selectedLogFileIndex]);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancellationTokenSource? cts = Interlocked.Exchange(ref _opCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private async Task RunOperationAsync(
        Func<IProgress<OperationProgress>, CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        if (_disposed || _isBusy)
        {
            return;
        }

        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previous = Interlocked.Exchange(ref _opCts, linkedCts);
        previous?.Dispose();

        _uiPost(() =>
        {
            IsBusy = true;
            ConsoleLines.Clear();
            OnPropertyChanged(nameof(HasConsoleOutput));
            ProgressPercent = 0;
            ProgressMessage = string.Empty;
        });

        Progress<OperationProgress> progress = new(update =>
        {
            _uiPost(() =>
            {
                if (update.CurrentStep.HasValue && update.TotalSteps is > 0)
                {
                    ProgressPercent = Math.Clamp(update.CurrentStep.Value * 100.0 / update.TotalSteps.Value, 0, 100);
                }

                ProgressMessage = update.Message;
                AppendConsoleLine($"[{update.Stage}] {update.Message}");
            });
        });

        try
        {
            await action(progress, linkedCts.Token).ConfigureAwait(false);
            _uiPost(() => ProgressPercent = 100);
            await RefreshAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linkedCts.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(LogChannel.App, "maintenance", ex.Message);
            _uiPost(() =>
            {
                ProgressMessage = L.StatusOperationFailed(ex.Message);
                AppendConsoleLine($"ERROR: {ex.Message}");
            });
        }
        finally
        {
            try
            {
                await _trayVm.RefreshStateAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore refresh failures on teardown.
            }

            _uiPost(() =>
            {
                IsBusy = false;
                RefreshSystemLog();
            });
        }
    }

    private void RefreshDiskSummary()
    {
        ConfigLoadResult cfg = _getConfig();
        DistroName = cfg.Config.DistributionName;

        string ext4Path = Path.Combine(cfg.Paths.DistributionDirectory, "ext4.vhdx");
        DistroDiskPath = ext4Path;
        DistroDiskSizeText = FormatFileSizeOrMissing(ext4Path);

        DataDiskPath = cfg.Paths.DataVhdx;
        DataDiskSizeText = FormatFileSizeOrMissing(cfg.Paths.DataVhdx);
        MaxSizeText = $"{cfg.Config.Storage.MaximumSizeGB} GB";
    }

    private string FormatFileSizeOrMissing(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return L.DiskNotCreated;
            }

            long bytes = new FileInfo(path).Length;
            double gb = bytes / (1024.0 * 1024.0 * 1024.0);
            return gb >= 1.0
                ? string.Create(CultureInfo.InvariantCulture, $"{gb:F2} GB")
                : string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MB");
        }
        catch
        {
            return L.DiskNotCreated;
        }
    }

    private void AppendConsoleLine(string line)
    {
        ConsoleLines.Add(line);
        if (ConsoleLines.Count > 500)
        {
            ConsoleLines.RemoveAt(0);
        }

        OnPropertyChanged(nameof(HasConsoleOutput));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
