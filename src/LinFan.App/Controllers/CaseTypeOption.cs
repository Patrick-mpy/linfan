// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using LinFan.Core.Models;

namespace LinFan.App.Controllers;

/// <summary>
/// A choice of the assistant's „Was für ein Gerät?" switch: a case type with its name. Made once and
/// relabelled in place - the switch always has a selection, and a list whose items are replaced writes its first one
/// back as the case type.
/// </summary>
public sealed partial class CaseTypeOption(CaseType value) : ObservableObject
{
    public CaseType Value { get; } = value;

    [ObservableProperty] private string _display = "";

    /// <summary>Every case type in the menu's order, labelled in the current UI language.</summary>
    public static IReadOnlyList<CaseTypeOption> Build()
    {
        CaseTypeOption[] all = CaseTypeText.All.Select(t => new CaseTypeOption(t)).ToArray();
        foreach (CaseTypeOption option in all)
            option.Relabel();
        return all;
    }

    public void Relabel() => Display = CaseTypeText.Name(Value);

    public override string ToString() => Display;
}
