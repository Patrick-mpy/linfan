// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;

namespace LinFan.App.Controls;

/// <summary>
/// The heading of a <c>Border.block</c>: its title and the faint line under it (<c>TextBlock.blockTitle</c>/<c>blockSub</c>
/// in Theme/Layout.axaml). Only the heading - the block's frame and layout stay in the view, so every
/// <c>Border.block</c> rule keeps applying.
/// </summary>
public sealed class BlockHeader : StackPanel
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<BlockHeader, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubProperty =
        AvaloniaProperty.Register<BlockHeader, string?>(nameof(Sub));

    private readonly TextBlock _title = new() { Classes = { "blockTitle" } };
    private readonly TextBlock _sub = new() { Classes = { "blockSub" } };

    static BlockHeader() => SpacingProperty.OverrideDefaultValue<BlockHeader>(2);

    public BlockHeader() => Children.AddRange(new Control[] { _title, _sub });

    // Styled as a StackPanel, like the panel it replaces.
    protected override Type StyleKeyOverride => typeof(StackPanel);

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Sub
    {
        get => GetValue(SubProperty);
        set => SetValue(SubProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleProperty)
            _title.Text = Title;
        else if (change.Property == SubProperty)
            _sub.Text = Sub;
    }
}
