using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Eslinga.Gui.Localization;
using Eslinga.Gui.Security;
using Eslinga.Core.Configuration;
using Eslinga.Core.Ipc;

namespace Eslinga.Gui.UI.Workbench;

/// <summary>
/// Validated settings editor for UI language, theme, and <c>etc/config.json</c>.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly TrayFlyoutViewModel _trayVm;
    private readonly ConfigStore _configStore;
    private readonly Action<int>? _applyTheme;
    private readonly Action<Action> _uiPost;

    private ConfigLoadResult _baseline;
    private int _selectedLanguageIndex;
    private int _selectedThemeIndex;
    private string _distributionName = string.Empty;
    private string _distributionDirectory = string.Empty;
    private string _dataVhdx = string.Empty;
    private string _downloads = string.Empty;
    private string _logs = string.Empty;
    private string _backups = string.Empty;
    private string _clientCertificates = string.Empty;
    private string _maximumSizeGbText = "256";
    private string _storageLabel = string.Empty;
    private string _mountPoint = string.Empty;
    private string _dockerDataRoot = string.Empty;
    private string _startupTaskName = string.Empty;
    private string _startupDelaySecondsText = "30";
    private bool _lanEnabled = true;
    private string _lanTaskName = string.Empty;
    private string _lanRuleNamePrefix = string.Empty;
    private string _lanFirewallProfile = string.Empty;
    private bool _installWithWinget = true;
    private string _tlsPortText = "2376";
    private bool _setEnvironmentVariables = true;
    private string _composeExecutable = string.Empty;
    private string _tlsValidityDaysText = "3650";
    private string _alpineMirror = string.Empty;
    private string _alpineReleaseChannel = string.Empty;
    private string _alpineArchitecture = string.Empty;
    private string _alpineVersion = string.Empty;
    private string _alpineBranch = string.Empty;
    private bool _isSaving;
    private string? _statusMessage;

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event Action? UninstallCompleted;

    public SettingsViewModel(
        TrayFlyoutViewModel trayVm,
        ConfigStore? configStore = null,
        Action<int>? applyTheme = null,
        Action<Action>? uiPost = null)
    {
        _trayVm = trayVm ?? throw new ArgumentNullException(nameof(trayVm));
        _configStore = configStore ?? new ConfigStore();
        _applyTheme = applyTheme;
        _uiPost = uiPost ?? (action => action());

        _baseline = _trayVm.CurrentConfig;
        _selectedLanguageIndex = (int)L.Preference;
        LoadFromConfig(_baseline.Config);

        L.PropertyChanged += (_, _) => _uiPost(() =>
        {
            _selectedLanguageIndex = (int)L.Preference;
            OnPropertyChanged(nameof(SelectedLanguageIndex));
            OnPropertyChanged(nameof(L));
        });
    }

    public LocalizationService L => _trayVm.L;
    public ObservableCollection<string> ValidationErrors { get; } = [];
    public bool HasValidationErrors => ValidationErrors.Count > 0;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(_statusMessage);

    public int SelectedLanguageIndex
    {
        get => _selectedLanguageIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            if (_selectedLanguageIndex == clamped) return;
            _selectedLanguageIndex = clamped;
            OnPropertyChanged();
            L.SetLanguage((AppLanguagePreference)clamped);
        }
    }

    public int SelectedThemeIndex
    {
        get => _selectedThemeIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            if (_selectedThemeIndex == clamped) return;
            _selectedThemeIndex = clamped;
            OnPropertyChanged();
            _applyTheme?.Invoke(clamped);
        }
    }

    public string DistributionName { get => _distributionName; set => SetField(ref _distributionName, value); }
    public string DistributionDirectory { get => _distributionDirectory; set => SetField(ref _distributionDirectory, value); }
    public string DataVhdx { get => _dataVhdx; set => SetField(ref _dataVhdx, value); }
    public string Downloads { get => _downloads; set => SetField(ref _downloads, value); }
    public string Logs { get => _logs; set => SetField(ref _logs, value); }
    public string Backups { get => _backups; set => SetField(ref _backups, value); }
    public string ClientCertificates { get => _clientCertificates; set => SetField(ref _clientCertificates, value); }
    public string MaximumSizeGbText { get => _maximumSizeGbText; set => SetField(ref _maximumSizeGbText, value); }
    public string StorageLabel { get => _storageLabel; set => SetField(ref _storageLabel, value); }
    public string MountPoint { get => _mountPoint; set => SetField(ref _mountPoint, value); }
    public string DockerDataRoot { get => _dockerDataRoot; set => SetField(ref _dockerDataRoot, value); }
    public string StartupTaskName { get => _startupTaskName; set => SetField(ref _startupTaskName, value); }
    public string StartupDelaySecondsText { get => _startupDelaySecondsText; set => SetField(ref _startupDelaySecondsText, value); }
    public bool LanEnabled { get => _lanEnabled; set => SetField(ref _lanEnabled, value); }
    public string LanTaskName { get => _lanTaskName; set => SetField(ref _lanTaskName, value); }
    public string LanRuleNamePrefix { get => _lanRuleNamePrefix; set => SetField(ref _lanRuleNamePrefix, value); }
    public string LanFirewallProfile { get => _lanFirewallProfile; set => SetField(ref _lanFirewallProfile, value); }
    public bool InstallWithWinget { get => _installWithWinget; set => SetField(ref _installWithWinget, value); }
    public string TlsPortText { get => _tlsPortText; set => SetField(ref _tlsPortText, value); }
    public bool SetEnvironmentVariables { get => _setEnvironmentVariables; set => SetField(ref _setEnvironmentVariables, value); }
    public string ComposeExecutable { get => _composeExecutable; set => SetField(ref _composeExecutable, value); }
    public string TlsValidityDaysText { get => _tlsValidityDaysText; set => SetField(ref _tlsValidityDaysText, value); }
    public string AlpineMirror { get => _alpineMirror; set => SetField(ref _alpineMirror, value); }
    public string AlpineReleaseChannel { get => _alpineReleaseChannel; set => SetField(ref _alpineReleaseChannel, value); }
    public string AlpineArchitecture { get => _alpineArchitecture; set => SetField(ref _alpineArchitecture, value); }
    public string AlpineVersion { get => _alpineVersion; set => SetField(ref _alpineVersion, value); }
    public string AlpineBranch { get => _alpineBranch; set => SetField(ref _alpineBranch, value); }

    public bool IsSaving
    {
        get => _isSaving;
        private set
        {
            if (_isSaving == value) return;
            _isSaving = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSave));
        }
    }

    public bool CanSave => !_isSaving && !HasValidationErrors;

    public bool RequiresEngineRestart => ComputeRequiresEngineRestart();

    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (_statusMessage == value) return;
            _statusMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    public EslingaConfig BuildDraftConfig()
    {
        int maxSizeGb = ParseIntOrInvalid(_maximumSizeGbText, 0);
        int delaySeconds = ParseIntOrInvalid(_startupDelaySecondsText, -1);
        int tlsPort = ParseIntOrInvalid(_tlsPortText, 0);
        int tlsDays = ParseIntOrInvalid(_tlsValidityDaysText, 0);

        return new EslingaConfig
        {
            SchemaVersion = _baseline.Config.SchemaVersion,
            DistributionName = _distributionName.Trim(),
            Paths = new PathsConfig
            {
                DistributionDirectory = _distributionDirectory.Trim(),
                DataVhdx = _dataVhdx.Trim(),
                Downloads = _downloads.Trim(),
                Logs = _logs.Trim(),
                Backups = _backups.Trim(),
                ClientCertificates = _clientCertificates.Trim()
            },
            Storage = new StorageConfig
            {
                MaximumSizeGB = maxSizeGb,
                Label = _storageLabel.Trim(),
                MountPoint = _mountPoint.Trim(),
                DockerDataRoot = _dockerDataRoot.Trim()
            },
            StartupTask = new StartupTaskConfig
            {
                Name = _startupTaskName.Trim(),
                DelaySeconds = delaySeconds
            },
            LanExposure = new LanExposureConfig
            {
                Enabled = _lanEnabled,
                TaskName = _lanTaskName.Trim(),
                RuleNamePrefix = _lanRuleNamePrefix.Trim(),
                FirewallProfile = _lanFirewallProfile.Trim()
            },
            WindowsCli = new WindowsCliConfig
            {
                InstallWithWinget = _installWithWinget,
                TlsPort = tlsPort,
                SetEnvironmentVariables = _setEnvironmentVariables,
                ComposeExecutable = _composeExecutable.Trim()
            },
            Tls = new TlsConfig
            {
                ValidityDays = tlsDays
            },
            Alpine = new AlpineConfig
            {
                Mirror = _alpineMirror.Trim(),
                ReleaseChannel = _alpineReleaseChannel.Trim(),
                Architecture = _alpineArchitecture.Trim(),
                Version = string.IsNullOrWhiteSpace(_alpineVersion) ? null : _alpineVersion.Trim(),
                Branch = string.IsNullOrWhiteSpace(_alpineBranch) ? null : _alpineBranch.Trim(),
                RootfsUrl = _baseline.Config.Alpine.RootfsUrl,
                RootfsSha256 = _baseline.Config.Alpine.RootfsSha256
            }
        };
    }

    public bool ValidateDraft()
    {
        ValidationErrors.Clear();
        EslingaConfig draft = BuildDraftConfig();

        try
        {
            ConfigValidator.Validate(draft);
        }
        catch (ConfigValidationException ex)
        {
            foreach (string err in ex.Errors)
            {
                ValidationErrors.Add(err);
            }
        }

        OnPropertyChanged(nameof(HasValidationErrors));
        OnPropertyChanged(nameof(CanSave));
        return ValidationErrors.Count == 0;
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        StatusMessage = null;
        if (!ValidateDraft())
        {
            return;
        }

        IsSaving = true;
        try
        {
            EslingaConfig draft = BuildDraftConfig();
            string configPath = _baseline.ConfigPath;
            await _configStore.SaveAtomicAsync(configPath, draft, cancellationToken).ConfigureAwait(false);
            ConfigLoadResult reloaded = _configStore.LoadOrDefault(configPath);

            _uiPost(() =>
            {
                _baseline = reloaded;
                _trayVm.UpdateConfigSnapshot(reloaded);
                StatusMessage = L.SettingsSavedMessage;
                OnPropertyChanged(nameof(RequiresEngineRestart));
            });

            await _trayVm.RefreshStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _uiPost(() => StatusMessage = L.StatusOperationFailed(ex.Message));
        }
        finally
        {
            _uiPost(() => IsSaving = false);
        }
    }

    public async Task<(bool Succeeded, string? ErrorMessage)> UninstallEslingaAsync(
        bool deleteDockerData,
        bool deleteBackups,
        bool removeConfiguration,
        CancellationToken cancellationToken = default)
    {
        if (_trayVm.GanchoClient is not { } gancho)
        {
            return (false, L.StatusUacFailed);
        }

        GanchoEnsureResult ensure = await _trayVm.EnsureGanchoAsync(cancellationToken).ConfigureAwait(false);
        if (!ensure.IsReady)
        {
            return (false, ensure.ErrorMessage ?? L.StatusUacFailed);
        }

        try
        {
            GanchoResponse resp = await gancho
                .SendAsync(
                    new GanchoRequest(
                        GanchoCommands.Uninstall,
                        ConfigPath: _baseline.ConfigPath,
                        DeleteDockerData: deleteDockerData,
                        DeleteBackups: deleteBackups,
                        RemoveConfiguration: removeConfiguration),
                    TimeSpan.FromMinutes(10),
                    cancellationToken)
                .ConfigureAwait(false);

            if (!resp.Ok)
            {
                return (false, string.IsNullOrWhiteSpace(resp.Message) ? "Uninstallation failed." : resp.Message);
            }

            try
            {
                await gancho
                    .SendAsync(
                        new GanchoRequest(GanchoCommands.Shutdown, BoolArg: false, ConfigPath: _baseline.ConfigPath),
                        TimeSpan.FromSeconds(10),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort shutdown: Gancho may close the pipe immediately upon exiting.
            }

            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    internal void NotifyUninstallCompleted() => _uiPost(() => UninstallCompleted?.Invoke());

    public void ResetDraft()
    {
        _baseline = _trayVm.CurrentConfig;
        LoadFromConfig(_baseline.Config);
        StatusMessage = null;
        ValidateDraft();
    }

    private void LoadFromConfig(EslingaConfig cfg)
    {
        _distributionName = cfg.DistributionName;
        _distributionDirectory = cfg.Paths.DistributionDirectory;
        _dataVhdx = cfg.Paths.DataVhdx;
        _downloads = cfg.Paths.Downloads;
        _logs = cfg.Paths.Logs;
        _backups = cfg.Paths.Backups;
        _clientCertificates = cfg.Paths.ClientCertificates;
        _maximumSizeGbText = cfg.Storage.MaximumSizeGB.ToString(CultureInfo.InvariantCulture);
        _storageLabel = cfg.Storage.Label;
        _mountPoint = cfg.Storage.MountPoint;
        _dockerDataRoot = cfg.Storage.DockerDataRoot;
        _startupTaskName = cfg.StartupTask.Name;
        _startupDelaySecondsText = cfg.StartupTask.DelaySeconds.ToString(CultureInfo.InvariantCulture);
        _lanEnabled = cfg.LanExposure.Enabled;
        _lanTaskName = cfg.LanExposure.TaskName;
        _lanRuleNamePrefix = cfg.LanExposure.RuleNamePrefix;
        _lanFirewallProfile = cfg.LanExposure.FirewallProfile;
        _installWithWinget = cfg.WindowsCli.InstallWithWinget;
        _tlsPortText = cfg.WindowsCli.TlsPort.ToString(CultureInfo.InvariantCulture);
        _setEnvironmentVariables = cfg.WindowsCli.SetEnvironmentVariables;
        _composeExecutable = cfg.WindowsCli.ComposeExecutable;
        _tlsValidityDaysText = cfg.Tls.ValidityDays.ToString(CultureInfo.InvariantCulture);
        _alpineMirror = cfg.Alpine.Mirror;
        _alpineReleaseChannel = cfg.Alpine.ReleaseChannel;
        _alpineArchitecture = cfg.Alpine.Architecture;
        _alpineVersion = cfg.Alpine.Version ?? string.Empty;
        _alpineBranch = cfg.Alpine.Branch ?? string.Empty;

        OnPropertyChanged(string.Empty);
    }

    private bool ComputeRequiresEngineRestart()
    {
        EslingaConfig current = _baseline.Config;
        return !string.Equals(_distributionName.Trim(), current.DistributionName, StringComparison.Ordinal) ||
               !string.Equals(_distributionDirectory.Trim(), current.Paths.DistributionDirectory, StringComparison.Ordinal) ||
               !string.Equals(_dataVhdx.Trim(), current.Paths.DataVhdx, StringComparison.Ordinal) ||
               !string.Equals(_clientCertificates.Trim(), current.Paths.ClientCertificates, StringComparison.Ordinal) ||
               !string.Equals(_mountPoint.Trim(), current.Storage.MountPoint, StringComparison.Ordinal) ||
               !string.Equals(_dockerDataRoot.Trim(), current.Storage.DockerDataRoot, StringComparison.Ordinal) ||
               ParseIntOrInvalid(_tlsPortText, current.WindowsCli.TlsPort) != current.WindowsCli.TlsPort;
    }

    private void SetField(ref string field, string value, [CallerMemberName] string? name = null)
    {
        string next = value ?? string.Empty;
        if (string.Equals(field, next, StringComparison.Ordinal))
        {
            return;
        }

        field = next;
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(RequiresEngineRestart));
        ValidateDraft();
    }

    private void SetField(ref bool field, bool value, [CallerMemberName] string? name = null)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(RequiresEngineRestart));
    }

    private static int ParseIntOrInvalid(string raw, int fallback)
        => int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : fallback;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
