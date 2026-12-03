using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Eslinga.Core.Configuration;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Security;
using Eslinga.Gui.Security;

namespace Eslinga.Gui.UI;

/// <summary>
/// 3-step ViewModel for the first-run setup wizard (GUI analogue of <c>eslinga install</c>).
/// Always persists configuration at <c>%LOCALAPPDATA%\Eslinga\etc\config.json</c> while allowing
/// the user to configure runtime folders, <c>data.vhdx</c> (fresh or backup), Windows CLI/Winget
/// dependencies, and Alpine WSL 2 settings for Docker Engine (CE).
/// </summary>
public sealed class FirstRunWizardViewModel : INotifyPropertyChanged
{
    private static readonly IBrush ActiveStepBorderBrush = new SolidColorBrush(Color.Parse("#0078D4"));
    private static readonly IBrush CompletedStepBorderBrush = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush UpcomingStepBorderBrush = new SolidColorBrush(Color.Parse("#4064748B"));
    private static readonly IBrush ActiveBadgeBgBrush = new SolidColorBrush(Color.Parse("#0078D4"));
    private static readonly IBrush CompletedBadgeBgBrush = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush UpcomingBadgeBgBrush = new SolidColorBrush(Color.Parse("#2064748B"));
    private static readonly IBrush WhiteBrush = Brushes.White;
    private static readonly IBrush MutedStepBrush = new SolidColorBrush(Color.Parse("#64748B"));
    private static readonly IBrush SuccessStatusBrush = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush WarningStatusBrush = new SolidColorBrush(Color.Parse("#D97706"));

    private readonly ConfigStore _configStore;
    private readonly IInstallService _installService;
    private readonly IElevationRelauncher? _elevationRelauncher;
    private readonly IGanchoIpcClient? _ganchoClient;
    private readonly Action<Action> _uiPost;

    private int _currentStep = 1;
    private string _runtimeDirectory;
    private bool _customizeSubPaths;
    private bool _subPathsEditedManually;

    private string _distributionDirectory = string.Empty;
    private string _downloadsDirectory = string.Empty;
    private string _logsDirectory = string.Empty;
    private string _backupsDirectory = string.Empty;
    private string _clientCertificatesDirectory = string.Empty;

    private bool _useExistingBackup;
    private int _maximumSizeGB = 256;
    private string _backupVhdxPath = string.Empty;

    private string _wingetStatus = "Verificando...";
    private string _dockerCliStatus = "Verificando...";
    private string _composeStatus = "Verificando...";
    private bool _installWithWinget = true;
    private bool _setEnvironmentVariables = true;

    private string _distributionName = "Eslinga-Marco";
    private int _alpineChannelIndex; // 0 = latest-stable, 1 = edge
    private string _alpineMirror = "https://dl-cdn.alpinelinux.org/alpine";
    private int _alpineArchIndex; // 0 = x86_64, 1 = aarch64

    private bool _isInstalling;
    private string _statusMessage = string.Empty;
    private string _errorMessage = string.Empty;
    private double _progressPercent;
    private bool _isProgressIndeterminate;

    public FirstRunWizardViewModel(
        ConfigStore configStore,
        IInstallService installService,
        Action<Action>? uiPost = null,
        string? defaultRuntimeDirectory = null,
        IElevationService? elevationService = null,
        IElevationRelauncher? elevationRelauncher = null,
        IGanchoIpcClient? ganchoClient = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _installService = installService ?? throw new ArgumentNullException(nameof(installService));
        _ = elevationService;
        _elevationRelauncher = elevationRelauncher;
        _ganchoClient = ganchoClient;
        _uiPost = uiPost ?? (action => action());

        _runtimeDirectory = string.IsNullOrWhiteSpace(defaultRuntimeDirectory)
            ? Path.Combine(PathResolver.GetDefaultAppDataDirectory(), "runtime")
            : Path.GetFullPath(defaultRuntimeDirectory);

        SyncSubPathsFromRuntime();
        if (string.IsNullOrWhiteSpace(defaultRuntimeDirectory))
        {
            TryPreloadPreservedConfig();
        }
        _ = CheckDependenciesAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<ConfigLoadResult>? InstallCompleted;
    public event Action? Cancelled;

    // --- Step Navigation ---
    public int CurrentStep
    {
        get => _currentStep;
        private set
        {
            if (SetField(ref _currentStep, value))
            {
                OnPropertyChanged(nameof(IsStep1));
                OnPropertyChanged(nameof(IsStep2));
                OnPropertyChanged(nameof(IsStep3));
                OnPropertyChanged(nameof(CanGoBack));
                OnPropertyChanged(nameof(ShowNextButton));
                OnPropertyChanged(nameof(ShowInstallButton));
                OnPropertyChanged(nameof(CanAdvance));
                OnPropertyChanged(nameof(Step1BorderBrush));
                OnPropertyChanged(nameof(Step2BorderBrush));
                OnPropertyChanged(nameof(Step3BorderBrush));
                OnPropertyChanged(nameof(Step1BadgeBackground));
                OnPropertyChanged(nameof(Step2BadgeBackground));
                OnPropertyChanged(nameof(Step3BadgeBackground));
                OnPropertyChanged(nameof(Step1BadgeForeground));
                OnPropertyChanged(nameof(Step2BadgeForeground));
                OnPropertyChanged(nameof(Step3BadgeForeground));
            }
        }
    }

    public IBrush Step1BorderBrush => GetStepBorderBrush(1);
    public IBrush Step2BorderBrush => GetStepBorderBrush(2);
    public IBrush Step3BorderBrush => GetStepBorderBrush(3);

    public IBrush Step1BadgeBackground => GetStepBadgeBackground(1);
    public IBrush Step2BadgeBackground => GetStepBadgeBackground(2);
    public IBrush Step3BadgeBackground => GetStepBadgeBackground(3);

    public IBrush Step1BadgeForeground => GetStepBadgeForeground(1);
    public IBrush Step2BadgeForeground => GetStepBadgeForeground(2);
    public IBrush Step3BadgeForeground => GetStepBadgeForeground(3);

    private IBrush GetStepBorderBrush(int step) =>
        _currentStep == step ? ActiveStepBorderBrush :
        _currentStep > step ? CompletedStepBorderBrush : UpcomingStepBorderBrush;

    private IBrush GetStepBadgeBackground(int step) =>
        _currentStep == step ? ActiveBadgeBgBrush :
        _currentStep > step ? CompletedBadgeBgBrush : UpcomingBadgeBgBrush;

    private IBrush GetStepBadgeForeground(int step) =>
        _currentStep >= step ? WhiteBrush : MutedStepBrush;

    public bool IsStep1 => _currentStep == 1;
    public bool IsStep2 => _currentStep == 2;
    public bool IsStep3 => _currentStep == 3;
    public bool CanGoBack => _currentStep > 1 && !_isInstalling;
    public bool ShowNextButton => _currentStep < 3;
    public bool ShowInstallButton => _currentStep == 3;

    public bool CanAdvance => !_isInstalling && _currentStep switch
    {
        1 => !string.IsNullOrWhiteSpace(_runtimeDirectory),
        2 => _useExistingBackup
            ? !string.IsNullOrWhiteSpace(_backupVhdxPath)
            : _maximumSizeGB >= 16,
        3 => !string.IsNullOrWhiteSpace(_distributionName),
        _ => false
    };

    // --- Step 1: Runtime & Subpaths ---
    public string RuntimeDirectory
    {
        get => _runtimeDirectory;
        set
        {
            if (SetField(ref _runtimeDirectory, value))
            {
                _subPathsEditedManually = false;
                SyncSubPathsFromRuntime();
                OnPropertyChanged(nameof(CanAdvance));
            }
        }
    }

    public bool CustomizeSubPaths
    {
        get => _customizeSubPaths;
        set => SetField(ref _customizeSubPaths, value);
    }

    public string DistributionDirectory
    {
        get => _distributionDirectory;
        set
        {
            if (SetField(ref _distributionDirectory, value))
            {
                _subPathsEditedManually = true;
            }
        }
    }

    public string DownloadsDirectory
    {
        get => _downloadsDirectory;
        set
        {
            if (SetField(ref _downloadsDirectory, value))
            {
                _subPathsEditedManually = true;
            }
        }
    }

    public string LogsDirectory
    {
        get => _logsDirectory;
        set
        {
            if (SetField(ref _logsDirectory, value))
            {
                _subPathsEditedManually = true;
            }
        }
    }

    public string BackupsDirectory
    {
        get => _backupsDirectory;
        set
        {
            if (SetField(ref _backupsDirectory, value))
            {
                _subPathsEditedManually = true;
            }
        }
    }

    public string ClientCertificatesDirectory
    {
        get => _clientCertificatesDirectory;
        set
        {
            if (SetField(ref _clientCertificatesDirectory, value))
            {
                _subPathsEditedManually = true;
            }
        }
    }

    // --- Step 2: data.vhdx ---
    public bool IsFreshInstall
    {
        get => !_useExistingBackup;
        set
        {
            if (value && _useExistingBackup)
            {
                UseExistingBackup = false;
            }
        }
    }

    public bool UseExistingBackup
    {
        get => _useExistingBackup;
        set
        {
            if (SetField(ref _useExistingBackup, value))
            {
                OnPropertyChanged(nameof(IsFreshInstall));
                OnPropertyChanged(nameof(CanAdvance));
                ErrorMessage = string.Empty;
            }
        }
    }

    public int MaximumSizeGB
    {
        get => _maximumSizeGB;
        set
        {
            int clamped = Math.Clamp(value, 16, 4096);
            if (SetField(ref _maximumSizeGB, clamped))
            {
                OnPropertyChanged(nameof(CanAdvance));
            }
        }
    }

    public string BackupVhdxPath
    {
        get => _backupVhdxPath;
        set
        {
            if (SetField(ref _backupVhdxPath, value))
            {
                OnPropertyChanged(nameof(CanAdvance));
                ErrorMessage = string.Empty;
            }
        }
    }

    // --- Step 3: Dependencies & Alpine ---
    public string WingetStatus
    {
        get => _wingetStatus;
        private set
        {
            if (SetField(ref _wingetStatus, value))
            {
                OnPropertyChanged(nameof(WingetStatusBrush));
            }
        }
    }

    public string DockerCliStatus
    {
        get => _dockerCliStatus;
        private set
        {
            if (SetField(ref _dockerCliStatus, value))
            {
                OnPropertyChanged(nameof(DockerCliStatusBrush));
            }
        }
    }

    public string ComposeStatus
    {
        get => _composeStatus;
        private set
        {
            if (SetField(ref _composeStatus, value))
            {
                OnPropertyChanged(nameof(ComposeStatusBrush));
            }
        }
    }

    public IBrush WingetStatusBrush => GetDependencyStatusBrush(_wingetStatus);
    public IBrush DockerCliStatusBrush => GetDependencyStatusBrush(_dockerCliStatus);
    public IBrush ComposeStatusBrush => GetDependencyStatusBrush(_composeStatus);

    private static IBrush GetDependencyStatusBrush(string status) => status switch
    {
        "Disponible" or "Instalado" => SuccessStatusBrush,
        "No encontrado" => WarningStatusBrush,
        _ => MutedStepBrush
    };

    public bool InstallWithWinget
    {
        get => _installWithWinget;
        set => SetField(ref _installWithWinget, value);
    }

    public bool SetEnvironmentVariables
    {
        get => _setEnvironmentVariables;
        set => SetField(ref _setEnvironmentVariables, value);
    }

    public string DistributionName
    {
        get => _distributionName;
        set
        {
            if (SetField(ref _distributionName, value))
            {
                if (!_subPathsEditedManually)
                {
                    SyncSubPathsFromRuntime();
                }
                OnPropertyChanged(nameof(CanAdvance));
            }
        }
    }

    public int AlpineChannelIndex
    {
        get => _alpineChannelIndex;
        set => SetField(ref _alpineChannelIndex, value);
    }

    public string AlpineMirror
    {
        get => _alpineMirror;
        set => SetField(ref _alpineMirror, value);
    }

    public int AlpineArchIndex
    {
        get => _alpineArchIndex;
        set => SetField(ref _alpineArchIndex, value);
    }

    // --- Installation State ---
    public bool IsInstalling
    {
        get => _isInstalling;
        private set
        {
            if (SetField(ref _isInstalling, value))
            {
                OnPropertyChanged(nameof(IsEditable));
                OnPropertyChanged(nameof(CanGoBack));
                OnPropertyChanged(nameof(CanAdvance));
            }
        }
    }

    public bool IsEditable => !_isInstalling;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetField(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetField(ref _progressPercent, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetField(ref _isProgressIndeterminate, value);
    }

    public void PreviousStep()
    {
        if (CanGoBack)
        {
            ErrorMessage = string.Empty;
            CurrentStep--;
        }
    }

    public void NextStep()
    {
        if (!CanAdvance || CurrentStep >= 3)
        {
            return;
        }

        if (CurrentStep == 2 && UseExistingBackup)
        {
            string vhdx = BackupVhdxPath.Trim();
            if (!vhdx.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
            {
                ErrorMessage = "El archivo seleccionado debe tener extensión .vhdx.";
                return;
            }

            if (!File.Exists(vhdx))
            {
                ErrorMessage = "El archivo VHDX de backup seleccionado no existe.";
                return;
            }
        }

        ErrorMessage = string.Empty;
        CurrentStep++;
    }

    public void Cancel()
    {
        if (!IsInstalling)
        {
            Cancelled?.Invoke();
        }
    }

    public Task CheckDependenciesAsync()
    {
        return Task.Run(() =>
        {
            string winget = IsExecutableInPath("winget.exe") ? "Disponible" : "No encontrado";
            string docker = IsExecutableInPath("docker.exe") ? "Instalado" : "No encontrado";
            string compose = IsExecutableInPath("docker-compose.exe") ? "Instalado" : "No encontrado";

            _uiPost(() =>
            {
                WingetStatus = winget;
                DockerCliStatus = docker;
                ComposeStatus = compose;
            });
        });
    }

    public async Task RunInstallAsync(CancellationToken cancellationToken = default)
    {
        if (!CanAdvance || CurrentStep != 3)
        {
            return;
        }

        string distro = DistributionName.Trim();
        string? backupVhdx = UseExistingBackup ? BackupVhdxPath.Trim() : null;

        if (UseExistingBackup && (string.IsNullOrWhiteSpace(backupVhdx) || !File.Exists(backupVhdx)))
        {
            ErrorMessage = "El archivo VHDX de backup seleccionado no existe.";
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = "Guardando configuración inicial...";
        ProgressPercent = 0;
        IsProgressIndeterminate = true;
        IsInstalling = true;

        bool wroteConfigBeforeElevation = false;
        string? savedConfigPath = null;

        try
        {
            string appDataBase = PathResolver.GetDefaultAppDataDirectory();
            ConfigLocations locations = PathResolver.ResolveConfigLocations(workspaceBaseOverride: appDataBase);
            savedConfigPath = locations.ConfigPath;

            ConfigLoadResult initial = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);

            string runtimeBase = Path.GetFullPath(RuntimeDirectory.Trim());
            string distroDir = string.IsNullOrWhiteSpace(DistributionDirectory)
                ? Path.Combine(runtimeBase, distro)
                : Path.GetFullPath(DistributionDirectory.Trim());
            string downloadsDir = string.IsNullOrWhiteSpace(DownloadsDirectory)
                ? Path.Combine(runtimeBase, "downloads")
                : Path.GetFullPath(DownloadsDirectory.Trim());
            string logsDir = string.IsNullOrWhiteSpace(LogsDirectory)
                ? Path.Combine(runtimeBase, "logs")
                : Path.GetFullPath(LogsDirectory.Trim());
            string backupsDir = string.IsNullOrWhiteSpace(BackupsDirectory)
                ? Path.Combine(runtimeBase, "backups")
                : Path.GetFullPath(BackupsDirectory.Trim());
            string certsDir = string.IsNullOrWhiteSpace(ClientCertificatesDirectory)
                ? Path.Combine(runtimeBase, "certs", "client")
                : Path.GetFullPath(ClientCertificatesDirectory.Trim());
            string dataVhdxFull = UseExistingBackup && !string.IsNullOrWhiteSpace(backupVhdx)
                ? Path.GetFullPath(backupVhdx)
                : Path.Combine(runtimeBase, "data.vhdx");

            EslingaConfig customConfig = new()
            {
                SchemaVersion = initial.Config.SchemaVersion,
                DistributionName = distro,
                Paths = new PathsConfig
                {
                    DistributionDirectory = PathResolver.ConvertToPortablePath(locations.EtcDirectory, distroDir),
                    DataVhdx = PathResolver.ConvertToPortablePath(locations.EtcDirectory, dataVhdxFull),
                    Downloads = PathResolver.ConvertToPortablePath(locations.EtcDirectory, downloadsDir),
                    Logs = PathResolver.ConvertToPortablePath(locations.EtcDirectory, logsDir),
                    Backups = PathResolver.ConvertToPortablePath(locations.EtcDirectory, backupsDir),
                    ClientCertificates = PathResolver.ConvertToPortablePath(locations.EtcDirectory, certsDir)
                },
                Storage = new StorageConfig
                {
                    MaximumSizeGB = MaximumSizeGB,
                    Label = initial.Config.Storage.Label,
                    MountPoint = initial.Config.Storage.MountPoint,
                    DockerDataRoot = initial.Config.Storage.DockerDataRoot
                },
                StartupTask = initial.Config.StartupTask,
                LanExposure = initial.Config.LanExposure,
                WindowsCli = new WindowsCliConfig
                {
                    InstallWithWinget = InstallWithWinget,
                    TlsPort = initial.Config.WindowsCli.TlsPort,
                    SetEnvironmentVariables = SetEnvironmentVariables,
                    ComposeExecutable = initial.Config.WindowsCli.ComposeExecutable
                },
                Tls = initial.Config.Tls,
                Alpine = new AlpineConfig
                {
                    Mirror = string.IsNullOrWhiteSpace(AlpineMirror) ? initial.Config.Alpine.Mirror : AlpineMirror.Trim(),
                    ReleaseChannel = AlpineChannelIndex == 1 ? "edge" : "latest-stable",
                    Architecture = AlpineArchIndex == 1 ? "aarch64" : "x86_64",
                    Version = initial.Config.Alpine.Version,
                    Branch = initial.Config.Alpine.Branch,
                    RootfsUrl = initial.Config.Alpine.RootfsUrl,
                    RootfsSha256 = initial.Config.Alpine.RootfsSha256
                }
            };

            bool existedBefore = File.Exists(locations.ConfigPath);
            await _configStore.SaveAtomicAsync(locations.ConfigPath, customConfig, cancellationToken).ConfigureAwait(false);
            wroteConfigBeforeElevation = !existedBefore;

            if (_ganchoClient is not null)
            {
                _uiPost(() => StatusMessage = "Solicitando permisos de administrador para Eslinga Gancho (UAC)...");
                GanchoEnsureResult ensure = await GanchoSessionHelper.EnsureGanchoAvailableAsync(
                    _ganchoClient,
                    _elevationRelauncher,
                    locations.ConfigPath,
                    "Se canceló la solicitud de permisos de administrador (UAC). Aceptá el UAC para completar la instalación.",
                    "Eslinga Gancho no respondió a tiempo tras iniciar con UAC.",
                    TimeSpan.FromSeconds(15),
                    cancellationToken).ConfigureAwait(false);

                if (!ensure.IsReady)
                {
                    TryDeleteNewlyCreatedConfig(wroteConfigBeforeElevation, savedConfigPath);
                    _uiPost(() =>
                    {
                        IsInstalling = false;
                        IsProgressIndeterminate = false;
                        StatusMessage = string.Empty;
                        ErrorMessage = ensure.ErrorMessage ?? "No se pudo iniciar eslinga-gancho.exe con permisos de administrador.";
                    });
                    return;
                }

                _uiPost(() => StatusMessage = "Instalando entorno Docker en WSL 2 vía Eslinga Gancho (puede tardar unos minutos)...");
                GanchoResponse response = await _ganchoClient
                    .SendAsync(new GanchoRequest(GanchoCommands.Install, ConfigPath: locations.ConfigPath), TimeSpan.FromMinutes(15), cancellationToken)
                    .ConfigureAwait(false);

                _uiPost(() =>
                {
                    IsInstalling = false;
                    IsProgressIndeterminate = false;

                    if (!response.Ok)
                    {
                        TryDeleteNewlyCreatedConfig(wroteConfigBeforeElevation, savedConfigPath);
                        ErrorMessage = string.IsNullOrWhiteSpace(response.Message)
                            ? "La instalación en Eslinga Gancho no pudo completarse."
                            : response.Message;
                        StatusMessage = string.Empty;
                        return;
                    }

                    ProgressPercent = 100;
                    StatusMessage = response.Message ?? "Instalación completada.";
                    ConfigLoadResult reloaded = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);
                    InstallCompleted?.Invoke(reloaded);
                });
                return;
            }

            Progress<OperationProgress> progress = new(update =>
            {
                _uiPost(() =>
                {
                    StatusMessage = string.IsNullOrWhiteSpace(update.Stage)
                        ? update.Message
                        : $"[{update.Stage}] {update.Message}";

                    if (update.CurrentStep is int step && update.TotalSteps is int total && total > 0)
                    {
                        IsProgressIndeterminate = false;
                        ProgressPercent = Math.Clamp((double)step / total * 100.0, 0, 100);
                    }
                    else
                    {
                        IsProgressIndeterminate = true;
                    }
                });
            });

            InstallOptions options = new(
                DataVhdxPath: backupVhdx,
                NonInteractive: true);

            InstallResult result = await _installService
                .InstallAsync(locations, options, progress, cancellationToken)
                .ConfigureAwait(false);

            _uiPost(() =>
            {
                IsInstalling = false;
                IsProgressIndeterminate = false;

                if (!result.Succeeded)
                {
                    ErrorMessage = string.IsNullOrWhiteSpace(result.Message)
                        ? "La instalación no pudo completarse."
                        : result.Message;
                    StatusMessage = string.Empty;
                    return;
                }

                ProgressPercent = 100;
                StatusMessage = result.Message;
                ConfigLoadResult reloaded = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);
                InstallCompleted?.Invoke(reloaded);
            });
        }
        catch (Exception ex)
        {
            _uiPost(() =>
            {
                IsInstalling = false;
                IsProgressIndeterminate = false;
                ErrorMessage = ex.Message;
                StatusMessage = string.Empty;
            });
        }
    }

    private void TryPreloadPreservedConfig()
    {
        try
        {
            string appDataBase = PathResolver.GetDefaultAppDataDirectory();
            ConfigLocations locations = PathResolver.ResolveConfigLocations(workspaceBaseOverride: appDataBase);
            if (!File.Exists(locations.ConfigPath))
            {
                return;
            }

            ConfigLoadResult loaded = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);
            if (!loaded.LoadedFromUserFile)
            {
                return;
            }

            _distributionName = string.IsNullOrWhiteSpace(loaded.Config.DistributionName)
                ? _distributionName
                : loaded.Config.DistributionName;
            _distributionDirectory = loaded.Paths.DistributionDirectory;
            _downloadsDirectory = loaded.Paths.Downloads;
            _logsDirectory = loaded.Paths.Logs;
            _backupsDirectory = loaded.Paths.Backups;
            _clientCertificatesDirectory = loaded.Paths.ClientCertificates;

            string? runtimeParent = Path.GetDirectoryName(loaded.Paths.DistributionDirectory);
            if (!string.IsNullOrWhiteSpace(runtimeParent))
            {
                _runtimeDirectory = runtimeParent;
            }

            _subPathsEditedManually = true;
            _maximumSizeGB = loaded.Config.Storage.MaximumSizeGB;
            if (!string.IsNullOrWhiteSpace(loaded.Paths.DataVhdx) && File.Exists(loaded.Paths.DataVhdx))
            {
                _useExistingBackup = true;
                _backupVhdxPath = loaded.Paths.DataVhdx;
            }

            _installWithWinget = loaded.Config.WindowsCli.InstallWithWinget;
            _setEnvironmentVariables = loaded.Config.WindowsCli.SetEnvironmentVariables;
            if (!string.IsNullOrWhiteSpace(loaded.Config.Alpine.Mirror))
            {
                _alpineMirror = loaded.Config.Alpine.Mirror;
            }
            _alpineChannelIndex = string.Equals(loaded.Config.Alpine.ReleaseChannel, "edge", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _alpineArchIndex = string.Equals(loaded.Config.Alpine.Architecture, "aarch64", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }
        catch
        {
            // Keep default values if preserved config cannot be read.
        }
    }

    private void SyncSubPathsFromRuntime()
    {
        string baseDir = _runtimeDirectory.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string distro = string.IsNullOrWhiteSpace(_distributionName) ? "Eslinga-Marco" : _distributionName.Trim();

        _distributionDirectory = string.IsNullOrEmpty(baseDir) ? string.Empty : Path.Combine(baseDir, distro);
        _downloadsDirectory = string.IsNullOrEmpty(baseDir) ? string.Empty : Path.Combine(baseDir, "downloads");
        _logsDirectory = string.IsNullOrEmpty(baseDir) ? string.Empty : Path.Combine(baseDir, "logs");
        _backupsDirectory = string.IsNullOrEmpty(baseDir) ? string.Empty : Path.Combine(baseDir, "backups");
        _clientCertificatesDirectory = string.IsNullOrEmpty(baseDir) ? string.Empty : Path.Combine(baseDir, "certs", "client");

        OnPropertyChanged(nameof(DistributionDirectory));
        OnPropertyChanged(nameof(DownloadsDirectory));
        OnPropertyChanged(nameof(LogsDirectory));
        OnPropertyChanged(nameof(BackupsDirectory));
        OnPropertyChanged(nameof(ClientCertificatesDirectory));
    }

    private static void TryDeleteNewlyCreatedConfig(bool wroteConfigBeforeElevation, string? savedConfigPath)
    {
        if (!wroteConfigBeforeElevation || string.IsNullOrWhiteSpace(savedConfigPath))
        {
            return;
        }

        try
        {
            if (File.Exists(savedConfigPath))
            {
                File.Delete(savedConfigPath);
            }
        }
        catch
        {
            // Best-effort cleanup when elevation or Gancho install fails.
        }
    }

    private static bool IsExecutableInPath(string executableName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, executableName)))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore invalid PATH entries.
            }
        }

        return false;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
