// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.Core.Tests;

public class SchemaMigrationTests
{
    private static AppConfig Schema3(params FanConfig[] fans) => new()
    {
        SchemaVersion = 3,
        Fans = fans,
        Profiles = new[]
        {
            new Profile
            {
                Id = "a", Name = "A",
                Assignments = new[] { new ProfileAssignment("in-other-profile", null), new ProfileAssignment("no-curve", null) },
            },
            new Profile { Id = "b", Name = "B", Assignments = new[] { new ProfileAssignment("in-other-profile", "c") } },
        },
        ActiveProfileId = "a",
    };

    [Fact]
    public void AHiddenFanWithACurve_IsShownAgain_SoItKeepsRunningOnIt()
    {
        AppConfig config = Schema3(new FanConfig { FanId = "f", AssignedCurveId = "c", Hidden = true });

        AppConfig upgraded = SchemaMigration.Upgrade(config, out int shown);

        Assert.False(Assert.Single(upgraded.Fans).Hidden);
        Assert.Equal(1, shown);
        Assert.Equal(AppConfig.CurrentSchemaVersion, upgraded.SchemaVersion);
    }

    [Fact]
    public void ACurveInAnyProfile_Counts_NotOnlyInTheRunningOne()
    {
        // Switching to that profile used to drive the hidden fan as well.
        AppConfig config = Schema3(new FanConfig { FanId = "in-other-profile", Hidden = true });

        AppConfig upgraded = SchemaMigration.Upgrade(config, out _);

        Assert.False(Assert.Single(upgraded.Fans).Hidden);
    }

    [Fact]
    public void AHiddenFanWithoutACurve_StaysHidden_TheFirmwareRanItAlready()
    {
        AppConfig config = Schema3(new FanConfig { FanId = "no-curve", Hidden = true });

        AppConfig upgraded = SchemaMigration.Upgrade(config, out int shown);

        Assert.True(Assert.Single(upgraded.Fans).Hidden);
        Assert.Equal(0, shown);
        Assert.Equal(AppConfig.CurrentSchemaVersion, upgraded.SchemaVersion);
    }

    [Fact]
    public void AConfigOfTheCurrentSchema_IsLeftAsItIs()
    {
        // Since schema 4 a hidden fan with a curve is one the user switched off - it must stay off.
        AppConfig config = Schema3(new FanConfig { FanId = "f", AssignedCurveId = "c", Hidden = true })
            with
        { SchemaVersion = AppConfig.CurrentSchemaVersion };

        AppConfig upgraded = SchemaMigration.Upgrade(config, out int shown);

        Assert.Same(config, upgraded);
        Assert.Equal(0, shown);

        AppConfig newer = config with { SchemaVersion = AppConfig.CurrentSchemaVersion + 1 }; // from a later version
        Assert.Same(newer, SchemaMigration.Upgrade(newer, out _));
    }

    [Fact]
    public void NullEntriesOfAHandEditedFile_AreLeftForTheSanitizer()
    {
        AppConfig config = new AppConfig
        {
            SchemaVersion = 3,
            Fans = new FanConfig[] { null!, new() { FanId = "f", AssignedCurveId = "c", Hidden = true } },
            Profiles = new Profile[] { null!, new() { Id = "p", Assignments = null! } },
        };

        AppConfig upgraded = SchemaMigration.Upgrade(config, out int shown);

        Assert.Null(upgraded.Fans[0]);
        Assert.False(upgraded.Fans[1].Hidden);
        Assert.Equal(1, shown);
    }
}
