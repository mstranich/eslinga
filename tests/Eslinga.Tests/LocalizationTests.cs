using System.Globalization;
using Eslinga.App.Localization;
using Xunit;

namespace Eslinga.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void AutoLanguage_DetectsSpanishAndEnglishFromSystemCulture()
    {
        LocalizationService esService = new(AppLanguagePreference.Auto, () => new CultureInfo("es-AR"));
        Assert.Equal(ResolvedLanguage.Spanish, esService.CurrentLanguage);
        Assert.Equal("Abrir ventana completa", esService.OpenFullWindow);
        Assert.Equal("Iniciar con Windows", esService.AutostartTitle);

        LocalizationService enService = new(AppLanguagePreference.Auto, () => new CultureInfo("en-US"));
        Assert.Equal(ResolvedLanguage.English, enService.CurrentLanguage);
        Assert.Equal("Open full window", enService.OpenFullWindow);
        Assert.Equal("Start with Windows", enService.AutostartTitle);
    }

    [Fact]
    public void SetLanguage_UpdatesStringsLiveAndNotifiesSubscribers()
    {
        LocalizationService service = new(AppLanguagePreference.English);
        int notifications = 0;
        service.PropertyChanged += (_, _) => notifications++;

        service.SetLanguage(AppLanguagePreference.Spanish);

        Assert.Equal(ResolvedLanguage.Spanish, service.CurrentLanguage);
        Assert.Equal("Exponer puertos en la red local", service.LanExposureTitle);
        Assert.Equal("1 Contenedores", service.TabContainers);
        Assert.Equal("2 Puertos LAN", service.TabLanPorts);
        Assert.Equal("3 Motor y Mantenimiento", service.TabEngineMaintenance);
        Assert.Equal("4 Configuración", service.TabSettings);
        Assert.Equal("Eslinga v0.1", service.FooterVersion);
        Assert.True(notifications > 0);
    }

    [Fact]
    public void WorkbenchStrings_NeverExposeInternalJargonInEitherLanguage()
    {
        string[] forbiddenTerms = ["Proxy C#", "Avalonia", "vNext", "netsh", "COM ", "COM)"];

        foreach (AppLanguagePreference pref in new[] { AppLanguagePreference.Spanish, AppLanguagePreference.English })
        {
            LocalizationService service = new(pref);
            string[] visibleStrings =
            [
                service.AppTitle,
                service.FooterVersion,
                service.TabContainers,
                service.TabLanPorts,
                service.TabEngineMaintenance,
                service.TabSettings,
                service.LanExposureTitle,
                service.LanExposureDescription,
                service.AutostartTitle,
                service.AutostartDescription,
                service.InstallRepairDesc,
                service.UpdateDesc,
                service.UninstallDesc,
                service.LanReadOnlyHint
            ];

            foreach (string text in visibleStrings)
            {
                foreach (string forbidden in forbiddenTerms)
                {
                    Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }
}
