// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LinFan.App.Controllers;

/// <summary>
/// Transient status message backing one status toast: successes fade out after the auto-hide
/// interval, errors stay until dismissed (the toast's X). Shared by the editor and backup
/// controllers. The auto-hide is a <see cref="DelayedAction"/> (no dispatcher), so plain [Fact]
/// controller tests stay valid.
/// </summary>
public sealed partial class TransientStatus : ObservableObject
{
    /// <summary>How long a message with an action stays - long enough to reach its button.</summary>
    public static readonly TimeSpan ActionAutoHide = TimeSpan.FromSeconds(7);

    private readonly TimeSpan _autoHide;
    private readonly DelayedAction _hide;

    /// <param name="autoHide">How long an auto-hiding message stays visible (default 4 s; injectable for tests).</param>
    /// <param name="clock">Time source of the auto-hide delays (injectable, so tests advance time instead of waiting).</param>
    public TransientStatus(TimeSpan? autoHide = null, TimeProvider? clock = null)
    {
        _autoHide = autoHide ?? TimeSpan.FromSeconds(4);
        _hide = new DelayedAction(clock);
    }

    [ObservableProperty] private string _text = "";

    /// <summary>True while the current message is an error (toast turns red, no auto-hide).</summary>
    [ObservableProperty] private bool _isError;

    /// <summary>Label of the toast's action button (e.g. “Undo”); empty without an action.</summary>
    [ObservableProperty] private string _actionLabel = "";

    /// <summary>What the action button does; <c>null</c> = the toast has no action button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAction))]
    private ICommand? _actionCommand;

    public bool HasAction => ActionCommand is not null;

    /// <summary>The toast's symbol besides its severity - only a message with an action brings its own (never an error).</summary>
    [ObservableProperty] private StatusIcon _icon;

    /// <summary>Dismisses the toast (its X button).</summary>
    [RelayCommand]
    private void Dismiss() => Set("");

    public void Set(string text, bool autoHide = false, bool isError = false) =>
        Show(text, isError, autoHide ? _autoHide : null, "", null, StatusIcon.Default);

    /// <summary>A message with an action button (delete → “Undo”). Always fades out, after <see cref="ActionAutoHide"/>.</summary>
    public void SetWithAction(string text, string actionLabel, ICommand action, StatusIcon icon = StatusIcon.Default) =>
        Show(text, isError: false, ActionAutoHide, actionLabel, action, icon);

    private void Show(string text, bool isError, TimeSpan? hideAfter, string actionLabel, ICommand? action, StatusIcon icon)
    {
        Text = text;
        IsError = isError;
        ActionLabel = actionLabel;
        ActionCommand = action;
        Icon = icon;
        if (hideAfter is not { } delay)
        {
            _hide.Cancel(); // a previous auto-hide must not clear this message
            return;
        }
        _hide.Schedule(delay, () =>
        {
            Text = "";
            ActionLabel = "";
            ActionCommand = null;
            Icon = StatusIcon.Default;
        });
    }
}
