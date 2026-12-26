// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LinFan.App.Controllers;

/// <summary>Editierbarer Kurven-Stützpunkt (°C → %). <see cref="RemoveCommand"/> setzt der Besitzer.</summary>
public partial class PointRow : ObservableObject
{
    [ObservableProperty] private decimal _temperature;
    [ObservableProperty] private decimal _percent;

    /// <summary>Entfernt diesen Punkt aus der Kurve; wird von <see cref="CurveEditRow"/> verdrahtet.</summary>
    public ICommand? RemoveCommand { get; set; }

    public PointRow(decimal temperature, decimal percent)
    {
        _temperature = temperature;
        _percent = percent;
    }

    /// <summary>
    /// How far the temperature may go while the point stays between its neighbours among <paramref name="points"/>, at least
    /// 1 °C from each, and within 0 to <paramref name="max"/>. <c>Lo &gt; Hi</c>: no room, it stays where it is.
    /// </summary>
    public (decimal Lo, decimal Hi) TemperatureBounds(IEnumerable<PointRow> points, decimal max)
    {
        // The config allows points beyond the chart's axis (up to 120 °C): such a point may be nudged back towards it, but
        // a bound of the axis' end would pull it there on any key.
        decimal lo = 0, hi = Math.Max(max, Temperature);
        foreach (PointRow other in points)
        {
            // A point at the very same temperature (an existing duplicate) is no neighbour: once this one moves off it,
            // it becomes one and keeps it from coming back.
            if (other.Temperature < Temperature)
                lo = Math.Max(lo, Math.Ceiling(other.Temperature + 1));
            else if (other.Temperature > Temperature)
                hi = Math.Min(hi, Math.Floor(other.Temperature - 1));
        }
        return (lo, hi);
    }
}
