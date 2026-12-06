// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Styling;

namespace LinFan.App.Services;

/// <summary>
/// A place among the app's resources whose content is swapped as a whole and announced once - the accent override, which
/// a colour dragged through the picker replaces many times a second. Each announcement re-resolves the dynamic resources
/// of every control. A resource dictionary added or taken out instead announces itself and each of its theme
/// dictionaries apart (Avalonia 12.0.4): with the override's seven, 8 passes over all controls to take it out and 8 to
/// add it, where this takes one.
/// </summary>
/// <remarks>The content never gets an owner, so it never announces anything itself; it is only read through the slot.</remarks>
internal sealed class ResourceSlot : ResourceProvider
{
    private IResourceProvider? _content;

    // Not the content's own: a dictionary holding only theme dictionaries reports none (12.0.4), and the slot added or
    // taken out with it would then not announce it.
    public override bool HasResources => _content is not null;

    /// <summary>Puts <paramref name="content"/> in place of what the slot holds; <c>null</c> empties it.</summary>
    public void Show(IResourceProvider? content)
    {
        if (ReferenceEquals(content, _content))
            return;
        _content = content;
        RaiseResourcesChanged();
    }

    public override bool TryGetResource(object key, ThemeVariant? theme, out object? value)
    {
        value = null;
        return _content is not null && _content.TryGetResource(key, theme, out value);
    }
}
