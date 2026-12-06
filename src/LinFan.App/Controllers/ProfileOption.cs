// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.App.Localization;

namespace LinFan.App.Controllers;

/// <summary>
/// A profile of the assistant (id + name + short description). Made once and relabelled in place on a language change:
/// the profile switch always has a selection, and a list whose items are replaced selects its first one and writes it
/// back.
/// </summary>
public sealed partial class ProfileOption(string id, string nameKey, string descriptionKey) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty] private string _displayName = Localizer.Instance[nameKey];

    [ObservableProperty] private string _description = Localizer.Instance[descriptionKey];

    /// <summary>Reads name and description again in the current UI language.</summary>
    public void Relabel()
    {
        DisplayName = Localizer.Instance[nameKey];
        Description = Localizer.Instance[descriptionKey];
    }

    public override string ToString() => DisplayName;
}
