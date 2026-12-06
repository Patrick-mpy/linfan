// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinFan.App.Localization;

namespace LinFan.App.Controllers;

/// <summary>
/// One line of Settings › Diagnostics › Locations: a file or folder (copy, open its folder) or a command (copy only). Copying
/// is the view's (the clipboard is a view service); it calls <see cref="MarkCopied"/> when it worked.
/// </summary>
public sealed partial class ProgramPathRow : ObservableObject
{
    /// <summary>How long the copy button shows its tick.</summary>
    public static readonly TimeSpan CopiedFeedback = TimeSpan.FromSeconds(2);

    private readonly string _labelKey;
    private readonly bool _isFolder;
    private readonly Func<string, Task<bool>> _open;
    private readonly DelayedAction _copiedReset;

    public ProgramPathRow(
        string labelKey, string path, bool isFolder, bool isCommand, Func<string, Task<bool>> open, TimeProvider clock)
    {
        _labelKey = labelKey;
        Path = path;
        _isFolder = isFolder;
        IsCommand = isCommand;
        _open = open;
        _copiedReset = new DelayedAction(clock);
    }

    public string Label => Localizer.Instance[_labelKey];

    /// <summary>What is shown and copied.</summary>
    public string Path { get; }

    /// <summary>A command to run, not a place: nothing to open.</summary>
    public bool IsCommand { get; }

    public string CopyTooltip => Localizer.Instance[IsCopied ? "Program.Copied" : IsCommand ? "Program.CopyCommand" : "Program.CopyPath"];

    public string CopyName => Localizer.Instance.Format("Program.CopyName", Label);

    public string OpenName => Localizer.Instance.Format("Program.OpenName", Label);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyTooltip))]
    private bool _isCopied;

    /// <summary>
    /// Opens the folder in the file manager - for a file, the folder it lies in. Only a folder that exists goes to the
    /// shell: a log folder appears with the first entry, and a path from the service is opened as a folder or not at all.
    /// </summary>
    [RelayCommand]
    private Task Open()
    {
        string? folder = _isFolder ? Path : System.IO.Path.GetDirectoryName(Path);
        return folder is not null && Directory.Exists(folder) ? _open(folder) : Task.CompletedTask;
    }

    public void MarkCopied()
    {
        IsCopied = true;
        _copiedReset.Schedule(CopiedFeedback, () => IsCopied = false);
    }

    internal void Relabel()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(CopyTooltip));
        OnPropertyChanged(nameof(CopyName));
        OnPropertyChanged(nameof(OpenName));
    }
}
