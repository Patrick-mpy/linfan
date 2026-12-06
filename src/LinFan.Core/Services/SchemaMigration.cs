// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;

namespace LinFan.Core.Services;

/// <summary>
/// Lifts a config of an older schema to <see cref="AppConfig.CurrentSchemaVersion"/> - the daemon's file at start and an
/// imported backup alike. Pure: no hardware, no I/O.
/// </summary>
public static class SchemaMigration
{
    /// <summary>
    /// Schema 3 → 4: hiding a fan used to change the display only - a curve assigned to it kept driving it. Since
    /// schema 4 LinFan does not control a hidden fan. So a hidden fan that any profile gives a curve is shown again
    /// and keeps its curve; one without a curve was on hardware auto already and stays hidden, now as "not controlled".
    /// A config of the current schema (or a newer one) comes back as it is. Lists or entries a hand-edited file left
    /// null are passed over here - the sanitizer judges them.
    /// </summary>
    /// <param name="shown">How many hidden fans were shown again.</param>
    public static AppConfig Upgrade(AppConfig config, out int shown)
    {
        ArgumentNullException.ThrowIfNull(config);
        shown = 0;
        if (config.SchemaVersion >= AppConfig.CurrentSchemaVersion)
            return config;

        IReadOnlyList<FanConfig> fans = config.Fans ?? [];
        var withCurve = new HashSet<string>(
            fans.Where(f => f?.AssignedCurveId is not null && f.FanId is not null).Select(f => f.FanId), StringComparer.Ordinal);
        foreach (Profile profile in config.Profiles ?? [])
        {
            foreach (ProfileAssignment assignment in profile?.Assignments ?? [])
            {
                if (assignment is { CurveId: not null, FanId: not null })
                    withCurve.Add(assignment.FanId);
            }
        }

        var upgraded = new List<FanConfig>(fans.Count);
        foreach (FanConfig fan in fans)
        {
            bool show = fan is { Hidden: true, FanId: not null } && withCurve.Contains(fan.FanId);
            upgraded.Add(show ? fan with { Hidden = false } : fan);
            if (show)
                shown++;
        }
        return config with { SchemaVersion = AppConfig.CurrentSchemaVersion, Fans = upgraded };
    }
}
