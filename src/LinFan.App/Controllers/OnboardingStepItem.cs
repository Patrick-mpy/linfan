// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LinFan.App.Controllers;

/// <summary>
/// One segment of the assistant's step indicator ("2 · Airflow &amp; Profil"), which is also the navigation. Made once and
/// updated in place: a rebuilt button would lose the keyboard focus it was activated with.
/// </summary>
public sealed partial class OnboardingStepItem(OnboardingStep step, ICommand go) : ObservableObject
{
    public OnboardingStep Step { get; } = step;

    /// <summary>Goes to <see cref="Step"/> (the controller's command, the step is the parameter).</summary>
    public ICommand Go { get; } = go;

    [ObservableProperty] private string _label = "";

    [ObservableProperty] private bool _isDone;

    [ObservableProperty] private bool _isCurrent;

    /// <summary>The step can be gone to now - not the current one, not while calibrating, done only once saved.</summary>
    [ObservableProperty] private bool _isEnabled;

    /// <summary>Where it leads, or why it is locked; empty for the current step.</summary>
    [ObservableProperty] private string _tooltip = "";
}
