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
        Assert.True(notifications > 0);
    }
}
