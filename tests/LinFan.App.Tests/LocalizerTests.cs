// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Localization;
using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>
/// Verhalten des <see cref="Localizer"/>: bekannte Keys lösen auf, unbekannte fallen sichtbar auf den
/// Key selbst zurück, und <see cref="Localizer.SetLanguage"/> schaltet die Auflösung live zwischen
/// Deutsch und Englisch um. Mutiert das prozessweite Singleton - stellt deshalb am Ende die für die
/// übrigen Tests gepinnte deutsche Kultur wieder her (siehe TestCulture; Parallelität ist deaktiviert).
/// </summary>
public sealed class LocalizerTests : IDisposable
{
    public void Dispose() => Localizer.Instance.SetLanguage(LanguageChoice.German);

    [Fact]
    public void KnownKey_ResolvesToGerman()
    {
        Localizer.Instance.SetLanguage(LanguageChoice.German);
        Assert.Equal("Verwerfen", Localizer.Instance["MainWindow.Revert"]);
    }

    [Fact]
    public void UnknownKey_FallsBackToKeyItself()
    {
        const string key = "Does.Not.Exist";
        Assert.Equal(key, Localizer.Instance[key]);
    }

    [Fact]
    public void SetLanguage_SwitchesRepresentativeLookupBetweenGermanAndEnglish()
    {
        Localizer.Instance.SetLanguage(LanguageChoice.German);
        Assert.Equal("Verwerfen", Localizer.Instance["MainWindow.Revert"]);

        Localizer.Instance.SetLanguage(LanguageChoice.English);
        Assert.Equal("Discard", Localizer.Instance["MainWindow.Revert"]);
    }

    [Fact]
    public void Format_AppliesArgumentsInActiveCulture()
    {
        Localizer.Instance.SetLanguage(LanguageChoice.German);
        Assert.Equal("3 Hinweise", Localizer.Instance.Format("Overview.StatusNotices", 3));
    }

    [Fact]
    public void UngroupedLabel_FollowsLanguage()
    {
        // Was a hardcoded German const before - the fallback group label must switch with the language.
        Localizer.Instance.SetLanguage(LanguageChoice.German);
        Assert.Equal("Ungruppiert", Controllers.GroupLabels.Ungrouped);

        Localizer.Instance.SetLanguage(LanguageChoice.English);
        Assert.Equal("Ungrouped", Controllers.GroupLabels.Ungrouped);
    }

    [Fact]
    public void ThemeOptions_FollowLanguage()
    {
        // Were hardcoded German ("Hell"/"Dunkel") before - they showed up in the English UI.
        Localizer.Instance.SetLanguage(LanguageChoice.German);
        Assert.Equal("Hell", Controllers.ThemeOption.DisplayOf(ThemeChoice.Light));
        Assert.Equal("Dunkel", Controllers.ThemeOption.DisplayOf(ThemeChoice.Dark));

        Localizer.Instance.SetLanguage(LanguageChoice.English);
        Assert.Equal("Light", Controllers.ThemeOption.DisplayOf(ThemeChoice.Light));
        Assert.Equal("Dark", Controllers.ThemeOption.DisplayOf(ThemeChoice.Dark));
    }

}
