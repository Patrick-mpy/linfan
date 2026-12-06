// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Erzeugt die drei vordefinierten Onboarding-Profile (silent / balanced / performance) als reine,
/// seiteneffektfreie Factory-Methode. Keine externen Abhängigkeiten - jederzeit unit-testbar.
/// </summary>
public static class DefaultProfiles
{
    /// <summary>
    /// Builds the three default onboarding profiles for the given fans and the primary sensor.
    /// </summary>
    /// <param name="fans">
    /// Fans taken into the profile assignments. An empty list is allowed (→ no assignments).
    /// </param>
    /// <param name="primarySensorId">
    /// Id of the main temperature sensor that feeds every curve. Must not be <c>null</c> or empty.
    /// </param>
    /// <param name="silentName">Display name of the "silent" profile and curve - the GUI passes the localized
    /// version in here; Core stays language-neutral (English default).</param>
    /// <param name="balancedName">Display name of "balanced" (see <paramref name="silentName"/>).</param>
    /// <param name="performanceName">Display name of "performance" (see <paramref name="silentName"/>).</param>
    /// <returns>Exactly three profiles in this order: silent, balanced, performance.</returns>
    public static IReadOnlyList<Profile> Build(
        IReadOnlyList<FanConfig> fans,
        string primarySensorId,
        string silentName = "Silent",
        string balancedName = "Balanced",
        string performanceName = "Performance")
    {
        ArgumentNullException.ThrowIfNull(fans);
        if (string.IsNullOrEmpty(primarySensorId))
            throw new ArgumentException("primarySensorId must not be null or empty.", nameof(primarySensorId));

        return new[]
        {
            BuildProfile("silent", silentName, primarySensorId, fans, CurvePresets.Silent),
            BuildProfile("balanced", balancedName, primarySensorId, fans, CurvePresets.Balanced),
            BuildProfile("performance", performanceName, primarySensorId, fans, CurvePresets.Performance),
        };
    }

    private static Profile BuildProfile(
        string id,
        string name,
        string primarySensorId,
        IReadOnlyList<FanConfig> fans,
        IReadOnlyList<CurvePoint> points)
    {
        string curveId = $"{id}-curve";

        var curve = new CurveConfig
        {
            Id = curveId,
            Name = name,
            SourceSensorIds = new[] { primarySensorId },
            Aggregation = SensorAggregation.Max,
            InterpolationMode = InterpolationMode.Linear,
            HysteresisC = 2.0,
            Points = points,
        };

        var assignments = fans
            .Select(f => new ProfileAssignment(f.FanId, curveId))
            .ToList();

        return new Profile
        {
            Id = id,
            Name = name,
            Curves = new[] { curve },
            Assignments = assignments,
        };
    }
}
