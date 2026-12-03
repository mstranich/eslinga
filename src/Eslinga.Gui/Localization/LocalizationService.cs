using System.ComponentModel;
using System.Globalization;

namespace Eslinga.Gui.Localization;

public enum AppLanguagePreference
{
    Auto,
    Spanish,
    English
}

public enum ResolvedLanguage
{
    Spanish,
    English
}

/// <summary>
/// Trim-safe, reflection-free localization service providing English and Spanish UI strings
/// with automatic OS culture detection and live switching.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    private readonly Func<CultureInfo> _uiCultureProvider;
    private AppLanguagePreference _preference;
    private ResolvedLanguage _currentLanguage;

    public event PropertyChangedEventHandler? PropertyChanged;

    public LocalizationService(
        AppLanguagePreference initialPreference = AppLanguagePreference.Auto,
        Func<CultureInfo>? uiCultureProvider = null)
    {
        _uiCultureProvider = uiCultureProvider ?? (() => CultureInfo.CurrentUICulture);
        _preference = initialPreference;
        _currentLanguage = ResolveLanguage(initialPreference, _uiCultureProvider);
    }

    public AppLanguagePreference Preference
    {
        get => _preference;
        set
        {
            if (_preference == value)
            {
                return;
            }

            _preference = value;
            UpdateResolvedLanguage();
        }
    }

    public ResolvedLanguage CurrentLanguage => _currentLanguage;
    public bool IsSpanish => _currentLanguage == ResolvedLanguage.Spanish;

    public void SetLanguage(AppLanguagePreference preference) => Preference = preference;

    public void RefreshAutoLanguage() => UpdateResolvedLanguage();

    public string AppTitle => "Eslinga";
    public string AdminBadge => "Admin";

    public string StateRunning => IsSpanish ? "En ejecución" : "Running";
    public string StateTransitioning => IsSpanish ? "Procesando..." : "Working...";
    public string StateStopped => IsSpanish ? "Detenido" : "Stopped";
    public string StateWarning => IsSpanish ? "Requiere atención" : "Needs attention";

    public string StartButton => IsSpanish ? "Iniciar" : "Start";
    public string StopButton => IsSpanish ? "Detener" : "Stop";
    public string RestartButton => IsSpanish ? "Reiniciar" : "Restart";

    public string StartEngineMenu => IsSpanish ? "Iniciar motor" : "Start engine";
    public string StopEngineMenu => IsSpanish ? "Detener motor" : "Stop engine";
    public string RestartEngineMenu => IsSpanish ? "Reiniciar motor" : "Restart engine";
    public string OpenFullWindow => IsSpanish ? "Abrir ventana completa" : "Open full window";
    public string ManageLanPorts => IsSpanish ? "Ver puertos LAN" : "Manage LAN ports";
    public string ExitMenu => IsSpanish ? "Salir" : "Exit";

    public string AutostartTitle => IsSpanish ? "Iniciar con Windows" : "Start with Windows";
    public string AutostartDescription => IsSpanish ? "Arranca automáticamente al iniciar sesión" : "Launch automatically when signing in";

    public string LanExposureTitle => IsSpanish ? "Exponer puertos en la red local" : "Expose ports on local network";
    public string LanExposureDescription => IsSpanish ? "Permite acceso LAN (TCP y UDP)" : "Allow LAN access (TCP & UDP)";

    public string ActiveServicesHeader => IsSpanish ? "Servicios activos" : "Active services";
    public string NoExposedServices => IsSpanish ? "Sin servicios expuestos actualmente." : "No exposed services right now.";
    public string EngineStoppedHint => IsSpanish ? "El motor está detenido." : "Engine is stopped.";

    public string OpenButton => IsSpanish ? "Abrir" : "Open";
    public string OpenDropdownButton => IsSpanish ? "Abrir ▾" : "Open ▾";
    public string FormatOpenPortItem(int port) => IsSpanish ? $"Abrir :{port}" : $"Open :{port}";
    public string FormatOpenScopedPortItem(int port, bool isLocal) => isLocal
        ? (IsSpanish ? $"Abrir :{port} (Local)" : $"Open :{port} (Local)")
        : FormatOpenPortItem(port);
    public string PortScopeLan => "LAN";
    public string PortScopeLocal => "Local";
    public string PortScopeInternal => IsSpanish ? "Interno" : "Internal";
    public string PortInternalOnlyHint => IsSpanish
        ? "Solo red interna de Docker (sin publicar en Windows)"
        : "Internal Docker network only (not published to Windows)";
    public string CopyButton => IsSpanish ? "Copiar" : "Copy";

    public string StatusUacCancelled => IsSpanish
        ? "Se canceló la solicitud de permisos de administrador."
        : "Administrator permission request was cancelled.";

    public string StatusUacFailed => IsSpanish
        ? "No se pudo solicitar permisos de administrador."
        : "Could not request administrator permissions.";

    public string StatusCopied(string text) => IsSpanish ? $"Copiado: {text}" : $"Copied: {text}";
    public string StatusWorkbenchPending => IsSpanish
        ? "La ventana completa estará disponible en la próxima etapa."
        : "Full window workbench is coming in the next milestone.";

    public string StatusOperationFailed(string detail) => IsSpanish ? $"Error: {detail}" : $"Error: {detail}";
    public string StatusAutostartUpdated(bool enabled) => enabled
        ? (IsSpanish ? "Inicio automático con Windows activado." : "Start with Windows enabled.")
        : (IsSpanish ? "Inicio automático con Windows desactivado." : "Start with Windows disabled.");

    public string StatusLanUpdated(bool enabled) => enabled
        ? (IsSpanish ? "Exposición LAN (TCP y UDP) activada." : "LAN exposure (TCP & UDP) enabled.")
        : (IsSpanish ? "Exposición LAN desactivada." : "LAN exposure disabled.");

    public string FormatCounts(int runningContainers, int totalContainers, int tcpPorts, int udpPorts)
        => $"{runningContainers}/{totalContainers} · {tcpPorts} TCP · {udpPorts} UDP";

    // Workbench shell
    public string TabContainers => IsSpanish ? "1 Contenedores" : "1 Containers";
    public string TabLanPorts => IsSpanish ? "2 Puertos LAN" : "2 LAN Ports";
    public string TabEngineMaintenance => IsSpanish ? "3 Motor y Mantenimiento" : "3 Engine & Maintenance";
    public string TabSettings => IsSpanish ? "4 Configuración" : "4 Settings";
    public string MinimizeToTray => IsSpanish ? "Minimizar a bandeja" : "Minimize to tray";
    public string FooterVersion => "Eslinga v0.1";

    public string FormatWorkbenchCounts(int runningContainers, int totalContainers, int lanPortsCount)
        => IsSpanish
            ? $"{runningContainers}/{totalContainers} corriendo · {lanPortsCount} puertos LAN"
            : $"{runningContainers}/{totalContainers} running · {lanPortsCount} LAN ports";

    public string ShortcutHintsContainers => IsSpanish
        ? "S: Start/Stop · r: Reiniciar · p: Pausar · b: Abrir en navegador · c: Copiar logs · /: Filtrar"
        : "S: Start/Stop · r: Restart · p: Pause · b: Open in browser · c: Copy logs · /: Filter";

    public string ShortcutHintsOtherTabs => IsSpanish
        ? "1-4: Cambiar pestaña · Ctrl+R: Actualizar"
        : "1-4: Switch tab · Ctrl+R: Refresh";

    // Containers tab
    public string RunningSection => "RUNNING";
    public string StoppedSection => "STOPPED";
    public string SearchContainersPlaceholder => IsSpanish ? "Filtrar contenedores..." : "Filter containers...";
    public string SelectContainerHint => IsSpanish
        ? "Selecciona un contenedor de la lista para ver sus registros, puertos y métricas."
        : "Select a container from the list to inspect logs, ports, and metrics.";

    public string SubTabLogs => "Logs";
    public string SubTabLanPorts => IsSpanish ? "Puertos" : "Ports";
    public string SubTabStats => "Stats";
    public string SubTabEnv => "Env";
    public string SubTabConfig => "Config";
    public string SubTabLabels => "Labels";

    public string PauseButton => IsSpanish ? "Pausar" : "Pause";
    public string UnpauseButton => IsSpanish ? "Reanudar" : "Resume";
    public string RemoveButton => IsSpanish ? "Eliminar" : "Remove";
    public string ConfirmRemoveButton => IsSpanish ? "Confirmar eliminación" : "Confirm removal";
    public string ConfirmRemovePrompt => IsSpanish
        ? "¿Eliminar este contenedor de forma permanente?"
        : "Permanently remove this container?";
    public string CancelButton => IsSpanish ? "Cancelar" : "Cancel";
    public string OpenInBrowserButton => IsSpanish ? "Abrir en navegador" : "Open in browser";

    public string FilterLogsPlaceholder => IsSpanish ? "Filtrar registros..." : "Filter logs...";
    public string ExactMatchLabel => IsSpanish ? "Exacto" : "Exact";
    public string AutoScrollLabel => "Auto-scroll";
    public string CopyLogsButton => IsSpanish ? "Copiar" : "Copy";
    public string ClearLogsButton => IsSpanish ? "Limpiar" : "Clear";
    public string NoLogsYet => IsSpanish ? "Sin registros para mostrar." : "No logs to display.";
    public string NoItemsLabel => IsSpanish ? "Sin elementos disponibles." : "No items available.";
    public string EngineUnavailableHint => IsSpanish
        ? "El motor está detenido o no responde."
        : "Engine is stopped or unreachable.";

    public string StatsCpuLabel => "CPU";
    public string StatsMemoryLabel => IsSpanish ? "Memoria" : "Memory";
    public string StatsNetworkRxLabel => IsSpanish ? "Red entrada (RX)" : "Network RX";
    public string StatsNetworkTxLabel => IsSpanish ? "Red salida (TX)" : "Network TX";
    public string StatsStoppedHint => IsSpanish
        ? "Las métricas en vivo están disponibles mientras el contenedor está en ejecución."
        : "Live metrics are available while the container is running.";

    // LAN Ports tab
    public string LanListenAddressLabel => IsSpanish ? "IP LAN:" : "LAN IP:";
    public string LanLastReconciledLabel => IsSpanish ? "Última sincronización:" : "Last sync:";
    public string ResyncButton => IsSpanish ? "Resincronizar" : "Resync";
    public string ClearRulesButton => IsSpanish ? "Limpiar reglas" : "Clear rules";
    public string ColContainer => IsSpanish ? "Contenedor" : "Container";
    public string ColInternalPort => IsSpanish ? "Interno" : "Internal";
    public string ColExternalPort => IsSpanish ? "Externo" : "External";
    public string ColProtocol => IsSpanish ? "Protocolo" : "Protocol";
    public string ColListenAddress => IsSpanish ? "Dirección LAN" : "Listen IP";
    public string ColFirewallRule => IsSpanish ? "Regla Firewall" : "Firewall Rule";
    public string ColStatus => IsSpanish ? "Estado" : "Status";
    public string ColActions => IsSpanish ? "Acciones" : "Actions";

    public string LanStatusActive => IsSpanish ? "Activo" : "Active";
    public string LanStatusConflict => IsSpanish ? "Conflicto" : "Conflict";
    public string LanStatusError => "Error";
    public string LanStatusPendingElevation => IsSpanish ? "Pendiente de permisos" : "Needs elevation";
    public string NoLanPortsMessage => IsSpanish
        ? "No hay puertos publicados en red local actualmente."
        : "No container ports are currently published for LAN access.";
    public string LanReadOnlyHint => IsSpanish
        ? "La sincronización activa de reenvío y firewall requiere permisos de administrador."
        : "Active forwarding and firewall synchronization requires administrator permissions.";
    public string LanScopePolicyHint => IsSpanish
        ? "Aquí solo aparecen los puertos compartidos con otros equipos de la red local (publicados en 0.0.0.0). Los servicios privados de esta PC (en 127.0.0.1) siguen accesibles desde Contenedores o la bandeja."
        : "Only ports shared with other devices on your local network (published on 0.0.0.0) appear here. Services private to this PC (on 127.0.0.1) remain accessible from Containers or the tray.";

    // Engine & Maintenance tab
    public string StorageSectionTitle => IsSpanish ? "Almacenamiento y motor" : "Storage & Engine";
    public string DistroDiskLabel => IsSpanish ? "Disco del sistema" : "System disk";
    public string DataDiskLabel => IsSpanish ? "Disco de datos" : "Data disk";
    public string MaxSizeLabel => IsSpanish ? "Máximo configurado" : "Configured limit";
    public string EngineVersionLabel => IsSpanish ? "Versión de Docker" : "Docker version";
    public string DiskNotCreated => IsSpanish ? "No creado todavía" : "Not created yet";

    public string InstallRepairTitle => IsSpanish ? "Instalar / Reparar entorno" : "Install / Repair environment";
    public string InstallRepairDesc => IsSpanish
        ? "Prepara el subsistema Linux, los certificados de conexión segura y el disco de datos."
        : "Sets up the Linux subsystem, secure connection certificates, and the data disk.";
    public string InstallRepairButton => IsSpanish ? "Instalar / Reparar" : "Install / Repair";

    public string UpdateTitle => IsSpanish ? "Actualizar entorno y Docker" : "Update environment & Docker";
    public string UpdateDesc => IsSpanish
        ? "Actualiza los paquetes del sistema y el motor Docker conservando tus datos y contenedores."
        : "Updates system packages and the Docker engine while preserving your data and containers.";
    public string UpdateBackupCheckbox => IsSpanish
        ? "Crear respaldo (.tar) previo a la actualización"
        : "Create backup (.tar) before updating";
    public string UpdateButton => IsSpanish ? "Actualizar ahora" : "Update now";

    public string UninstallTitle => IsSpanish ? "Desinstalar entorno" : "Uninstall environment";
    public string UninstallDesc => IsSpanish
        ? "Elimina la distribución y las tareas programadas. Por defecto conserva el disco de datos."
        : "Removes the distribution and scheduled tasks. Preserves the data disk by default.";
    public string UninstallDeleteDataCheckbox => IsSpanish
        ? "Eliminar también el disco de datos (imágenes y volúmenes)"
        : "Also delete the data disk (images and volumes)";
    public string UninstallRemoveConfigCheckbox => IsSpanish
        ? "Eliminar también el archivo de configuración personal"
        : "Also remove personal configuration file";
    public string UninstallConfirmCheckbox => IsSpanish
        ? "Confirmo que deseo desinstalar el entorno"
        : "I confirm I want to uninstall the environment";
    public string UninstallButton => IsSpanish ? "Desinstalar" : "Uninstall";
    public string EngineGoToDangerZoneLink => IsSpanish
        ? "¿Querés desinstalar Eslinga? Ir a Configuración → Danger Zone"
        : "Want to uninstall Eslinga? Go to Settings → Danger Zone";

    public string OperationOutputTitle => IsSpanish ? "Progreso de la operación" : "Operation output";
    public string SystemLogsTitle => IsSpanish ? "Registros del sistema" : "System logs";
    public string RefreshButton => IsSpanish ? "Actualizar" : "Refresh";

    // Settings tab
    public string AppearanceSectionTitle => IsSpanish ? "Apariencia e idioma" : "Appearance & Language";
    public string LanguageLabel => IsSpanish ? "Idioma" : "Language";
    public string LanguageAuto => IsSpanish ? "Automático (Windows)" : "Automatic (Windows)";
    public string LanguageSpanish => "Español";
    public string LanguageEnglish => "English";
    public string ThemeLabel => IsSpanish ? "Tema" : "Theme";
    public string ThemeSystem => IsSpanish ? "Según Windows" : "System default";
    public string ThemeLight => IsSpanish ? "Claro" : "Light";
    public string ThemeDark => IsSpanish ? "Oscuro" : "Dark";

    public string EnginePathsSectionTitle => IsSpanish ? "Distribución y rutas" : "Distribution & Paths";
    public string DistributionNameLabel => IsSpanish ? "Nombre de distribución" : "Distribution name";
    public string DistributionDirLabel => IsSpanish ? "Carpeta de distribución" : "Distribution directory";
    public string DataVhdxPathLabel => IsSpanish ? "Archivo del disco de datos" : "Data disk file";
    public string DownloadsDirLabel => IsSpanish ? "Carpeta de descargas" : "Downloads directory";
    public string LogsDirLabel => IsSpanish ? "Carpeta de registros" : "Logs directory";
    public string BackupsDirLabel => IsSpanish ? "Carpeta de respaldos" : "Backups directory";
    public string CertsDirLabel => IsSpanish ? "Carpeta de certificados" : "Certificates directory";

    public string StorageSettingsSectionTitle => IsSpanish ? "Almacenamiento" : "Storage";
    public string StorageMaxGbLabel => IsSpanish ? "Tamaño máximo al crear disco (GB)" : "Max size on disk creation (GB)";
    public string StorageVolumeLabel => IsSpanish ? "Etiqueta del volumen" : "Volume label";
    public string StorageMountPointLabel => IsSpanish ? "Punto de montaje Linux" : "Linux mount point";
    public string StorageDataRootLabel => IsSpanish ? "Raíz de datos de Docker" : "Docker data root";

    public string StartupLanSectionTitle => IsSpanish ? "Inicio automático y red local" : "Autostart & Local Network";
    public string StartupTaskNameLabel => IsSpanish ? "Nombre de tarea de inicio" : "Startup task name";
    public string StartupDelayLabel => IsSpanish ? "Demora al iniciar sesión (seg)" : "Sign-in delay (sec)";
    public string LanTaskNameLabel => IsSpanish ? "Nombre de tarea de exposición LAN" : "LAN task name";
    public string LanRulePrefixLabel => IsSpanish ? "Prefijo de reglas Firewall" : "Firewall rule prefix";
    public string LanProfileLabel => IsSpanish ? "Perfil de red Firewall" : "Firewall network profile";

    public string CliTlsSectionTitle => IsSpanish ? "Conexión segura y CLI" : "Secure Connection & CLI";
    public string TlsPortLabel => IsSpanish ? "Puerto seguro TLS" : "TLS secure port";
    public string TlsValidityLabel => IsSpanish ? "Validez de certificados (días)" : "Certificate validity (days)";
    public string ComposeExecutableLabel => IsSpanish ? "Ejecutable de Compose" : "Compose executable";
    public string InstallWithWingetLabel => IsSpanish ? "Instalar herramientas CLI automáticamente" : "Install CLI tools automatically";
    public string SetEnvVarsLabel => IsSpanish ? "Configurar variables de entorno del usuario" : "Set user environment variables";

    public string AlpineSectionTitle => IsSpanish ? "Origen de imagen base Linux" : "Linux Base Image Source";
    public string AlpineMirrorLabel => IsSpanish ? "Servidor espejo" : "Mirror URL";
    public string AlpineChannelLabel => IsSpanish ? "Canal de versión" : "Release channel";
    public string AlpineArchLabel => IsSpanish ? "Arquitectura" : "Architecture";
    public string AlpineVersionLabel => IsSpanish ? "Versión fijada (opcional)" : "Pinned version (optional)";
    public string AlpineBranchLabel => IsSpanish ? "Rama fijada (opcional)" : "Pinned branch (optional)";

    public string SaveSettingsButton => IsSpanish ? "Guardar cambios" : "Save changes";
    public string ResetSettingsButton => IsSpanish ? "Descartar cambios" : "Reset changes";
    public string SettingsSavedMessage => IsSpanish
        ? "Configuración guardada correctamente en etc/config.json."
        : "Settings saved successfully to etc/config.json.";
    public string RestartRequiredWarning => IsSpanish
        ? "Algunos cambios modifican rutas, disco, TLS o red y requieren reiniciar el motor para aplicarse."
        : "Some pending changes affect paths, disk, TLS, or network settings and require restarting the engine to apply.";
    public string ValidationErrorHeader => IsSpanish
        ? "Corrige los siguientes errores antes de guardar:"
        : "Fix the following errors before saving:";

    // Exit confirmation dialog
    public string ExitConfirmWindowTitle => IsSpanish ? "Salir de Eslinga" : "Exit Eslinga";
    public string ExitConfirmHeading => IsSpanish
        ? "El motor de Docker sigue activo"
        : "Docker Engine is still active";
    public string ExitConfirmBody => IsSpanish
        ? "Si solo cerrás la interfaz, eslinga-gancho.exe y el motor Docker seguirán ejecutándose en segundo plano (sin ícono en la bandeja) para mantener activos los contenedores y los puertos LAN. Podés volver a abrir la ventana ejecutando eslinga gui."
        : "If you close only the UI, eslinga-gancho.exe and Docker Engine will continue running in the background (with no tray icon) to keep containers and LAN ports active. You can reopen the window anytime by running eslinga gui.";
    public string ExitCloseUiOnlyButton => IsSpanish ? "Solo cerrar interfaz" : "Close UI only";
    public string ExitStopEngineButton => IsSpanish ? "Detener motor y salir" : "Stop engine and exit";
    public string ExitCancelButton => IsSpanish ? "Cancelar" : "Cancel";

    // Settings Danger Zone & Uninstall modal
    public string DangerZoneTitle => "Danger Zone";
    public string DangerZoneUninstallTitle => IsSpanish ? "Desinstalar Eslinga" : "Uninstall Eslinga";
    public string DangerZoneUninstallDesc => IsSpanish
        ? "Elimina la distribución WSL 2, tareas programadas, reglas de red local, certificados y registros. Por defecto conserva data.vhdx y respaldos."
        : "Removes the WSL 2 distribution, scheduled tasks, LAN rules, certificates, and logs. Preserves data.vhdx and backups by default.";
    public string DangerZoneUninstallButton => IsSpanish ? "Desinstalar Eslinga" : "Uninstall Eslinga";

    public string UninstallModalWindowTitle => IsSpanish ? "Desinstalar Eslinga" : "Uninstall Eslinga";
    public string UninstallModalHeading => IsSpanish
        ? "¿Seguro que querés desinstalar Eslinga?"
        : "Are you sure you want to uninstall Eslinga?";
    public string UninstallModalItemsHeader => IsSpanish
        ? "Esta acción eliminará permanentemente:"
        : "This action will permanently remove:";
    public string UninstallModalItemTasksLan => IsSpanish
        ? "• Tareas programadas de inicio y reglas de firewall / LAN"
        : "• Startup scheduled tasks and firewall / LAN rules";
    public string UninstallModalItemDistro => IsSpanish
        ? "• Distribución WSL 2 y su carpeta física en disco"
        : "• WSL 2 distribution and its directory on disk";
    public string UninstallModalItemCertsLogsEnv => IsSpanish
        ? "• Certificados TLS cliente, archivos de logs y variables de entorno"
        : "• Client TLS certificates, log files, and environment variables";
    public string UninstallModalDeleteDataCheckbox => IsSpanish
        ? "Eliminar también datos de Docker (data.vhdx — imágenes y volúmenes)"
        : "Also delete Docker data disk (data.vhdx — images and volumes)";
    public string UninstallModalDeleteBackupsCheckbox => IsSpanish
        ? "Eliminar también carpeta de respaldos (backups)"
        : "Also delete backups folder (backups)";
    public string UninstallModalRemoveConfigCheckbox => IsSpanish
        ? "Eliminar archivo de configuración (config.json)"
        : "Remove configuration file (config.json)";
    public string UninstallModalConfirmCheckbox => IsSpanish
        ? "Entiendo el impacto y confirmo que quiero desinstalar Eslinga"
        : "I understand the impact and confirm I want to uninstall Eslinga";
    public string UninstallModalCancelButton => IsSpanish ? "Cancelar" : "Cancel";
    public string UninstallModalConfirmButton => IsSpanish ? "Sí, desinstalar Eslinga" : "Yes, uninstall Eslinga";
    public string UninstallModalRunningStatus => IsSpanish
        ? "Solicitando permisos vía Eslinga Gancho y desinstalando..."
        : "Requesting permissions via Eslinga Gancho and uninstalling...";

    private void UpdateResolvedLanguage()
    {
        ResolvedLanguage next = ResolveLanguage(_preference, _uiCultureProvider);
        if (next == _currentLanguage)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preference)));
            return;
        }

        _currentLanguage = next;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private static ResolvedLanguage ResolveLanguage(AppLanguagePreference preference, Func<CultureInfo> cultureProvider)
    {
        return preference switch
        {
            AppLanguagePreference.Spanish => ResolvedLanguage.Spanish,
            AppLanguagePreference.English => ResolvedLanguage.English,
            _ => string.Equals(cultureProvider().TwoLetterISOLanguageName, "es", StringComparison.OrdinalIgnoreCase)
                ? ResolvedLanguage.Spanish
                : ResolvedLanguage.English
        };
    }
}
