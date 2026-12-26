// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;

namespace LinFan.App.Controls;

/// <summary>
/// The app's number field: a <see cref="NumericUpDown"/> (used with the Stepper theme in Theme/Layout.axaml) that always
/// has a number. NumericUpDown itself turns an emptied field into <c>null</c>, which no bound number takes - the raw
/// conversion error then showed below the field - and leaves rejected text standing on Enter.
/// </summary>
public sealed class Stepper : NumericUpDown
{
    protected override Type StyleKeyOverride => typeof(NumericUpDown);

    // Emptied while typing: the value stays, and losing the focus or Enter brings its text back.
    protected override decimal? OnCoerceValue(decimal? baseValue) => base.OnCoerceValue(baseValue ?? Value);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Enter && TextConverter is { } converter)
            SetCurrentValue(TextProperty, converter.ConvertBack(Value, typeof(string), null, CultureInfo.InvariantCulture) as string);
    }
}
