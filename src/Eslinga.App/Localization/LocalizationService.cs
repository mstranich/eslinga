using System.ComponentModel;
using System.Globalization;

namespace Eslinga.App.Localization;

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

    public string ActiveServicesHeader => IsSpanish ? "Servicios accesibles en LAN" : "LAN-accessible services";
    public string NoExposedServices => IsSpanish ? "Sin servicios expuestos actualmente." : "No exposed services right now.";
    public string EngineStoppedHint => IsSpanish ? "El motor está detenido." : "Engine is stopped.";

    public string OpenButton => IsSpanish ? "Abrir" : "Open";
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
