// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;

namespace LinFan.App.Controllers;

/// <summary>A tile of the assistant's done page („4 / 5 · Lüfter kalibriert") - a click leads back to its step.</summary>
/// <param name="IconKey">The icon's resource key in <c>Icons.axaml</c>.</param>
public sealed record OnboardingDoneTile(string IconKey, string Value, string Label, ICommand Go);
