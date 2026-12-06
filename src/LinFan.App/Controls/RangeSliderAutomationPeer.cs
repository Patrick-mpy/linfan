// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;

namespace LinFan.App.Controls;

/// <summary>
/// A <see cref="RangeSlider"/> for screen readers: a slider whose value is the single thumb's while
/// <see cref="RangeSlider.IsSingleValue"/>, settable then. As a range it is read-only here - its keyboard path are the
/// steppers beside it - and reports the lower thumb.
/// </summary>
internal sealed class RangeSliderAutomationPeer(RangeSlider owner) : ControlAutomationPeer(owner), IRangeValueProvider
{
    private RangeSlider Slider => (RangeSlider)Owner;

    public bool IsReadOnly => !Slider.IsSingleValue || !Slider.IsEffectivelyEnabled;
    public double Minimum => Slider.Minimum;
    public double Maximum => Slider.Maximum;
    public double Value => Slider.IsSingleValue ? Slider.Value : Slider.LowerValue;
    public double SmallChange => 1;
    public double LargeChange => RangeSlider.LargeChange;

    public void SetValue(double value)
    {
        if (!IsReadOnly)
            Slider.SetSingleValue(value);
    }

    internal void RaiseValueChanged(double oldValue, double newValue) =>
        RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, oldValue, newValue);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
}
