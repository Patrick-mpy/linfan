// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.Core.Tests;

/// <summary>
/// <see cref="FanLocation.NotConnected"/>: an output with nothing plugged in has no part in the airflow - no balance, no
/// notice, no suggestion, no proposed change, no assignment in the assistant's profiles - and the mark survives the
/// service's config file.
/// </summary>
public sealed class NotConnectedLocationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"linfan-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static FanConfig Fan(string id, FanLocation location, bool hidden = false) =>
        new() { FanId = id, Name = id, Location = location, Hidden = hidden };

    // One intake against an exhaust, plus an empty header marked as such - managed and left to hardware auto.
    private static AppConfig Config() => AppConfig.Empty with
    {
        Fans =
        [
            Fan("front", FanLocation.CaseFrontIntake),
            Fan("rear", FanLocation.CaseRearExhaust),
            Fan("empty", FanLocation.NotConnected),
            Fan("empty-auto", FanLocation.NotConnected, hidden: true),
        ],
    };

    [Fact]
    public void Analyze_LeavesAnOutputMarkedNotConnectedOut_EvenWhenItIsControllable()
    {
        AirflowTuneResult result = AirflowTuneService.Analyze(Config(),
            controllableFanIds: new HashSet<string>(["front", "rear", "empty", "empty-auto"], StringComparer.Ordinal));

        Assert.Equal(["front", "rear"], result.Fans.Select(f => f.FanId));
        Assert.Equal(1, result.IntakeFans);
        Assert.Equal(1, result.ExhaustFans);
        Assert.Equal(PressureVerdict.Balanced, result.Verdict);
        Assert.DoesNotContain("empty", result.UncalibratedCaseFanIds);
        Assert.DoesNotContain("empty", result.OutOfCaseFanIds);
        Assert.DoesNotContain(result.SuggestedCurves, c => c.Id == "airflow-default"); // it would be the only one on it
    }

    [Fact]
    public void Analyze_AnOutputMarkedNotConnected_RaisesNoLayoutNotice()
    {
        // Alone it would be a fan without a position - and so a „no case fans" balance with a default curve.
        AirflowTuneResult result = AirflowTuneService.Analyze(AppConfig.Empty with
        {
            CaseType = CaseType.Server,
            Fans = [Fan("front", FanLocation.CaseFrontIntake), Fan("empty", FanLocation.NotConnected)],
        });

        Assert.DoesNotContain(AirflowHint.PositionNotInCase, result.Hints);
        Assert.Equal(["front"], result.Fans.Select(f => f.FanId));
    }

    [Fact]
    public void Propose_SkipsAnOutputMarkedNotConnected()
    {
        var target = new Profile { Id = "p", Name = "P", Assignments = [new ProfileAssignment("empty", "mine")] };

        AirflowProposal proposal = AirflowTuneService.Propose(Config(), target, ["front", "empty"]);

        Assert.Equal("front", Assert.Single(proposal.Changes).FanId);
    }

    [Fact]
    public void BuildProfiles_AssignsNothingToAnOutputMarkedNotConnected()
    {
        IReadOnlyList<Profile> profiles = AirflowTuneService.BuildProfiles(Config(), ["front", "rear", "empty"]);

        Assert.All(profiles, p => Assert.DoesNotContain(p.Assignments, a => a.FanId == "empty"));
        Assert.All(profiles, p => Assert.Contains(p.Assignments, a => a.FanId == "front"));
    }

    [Fact]
    public void ThePosition_HasNoRoleOrDirection_AndExistsInEveryCaseType()
    {
        Assert.True(AirflowTuneService.IsNotConnected(FanLocation.NotConnected));
        Assert.False(AirflowTuneService.IsNotConnected(FanLocation.Unspecified));
        Assert.False(AirflowTuneService.HasRoleSpecificCurve(FanLocation.NotConnected));
        Assert.Equal(AirflowDirection.Unknown, AirflowTuneService.DirectionOf(FanLocation.NotConnected));
        Assert.All(Enum.GetValues<CaseType>(), t => Assert.True(AirflowTuneService.IsInCase(FanLocation.NotConnected, t)));
    }

    [Fact]
    public void TheMark_SurvivesTheSanitizer_AndTheConfigFile_AsANumberAnOlderVersionResets()
    {
        AppConfig clean = ConfigSanitizer.Sanitize(Config() with { FailSafeTempC = 85 }, out IReadOnlyList<string> warnings);
        Assert.Equal(FanLocation.NotConnected, clean.Fans.Single(f => f.FanId == "empty").Location);
        Assert.Empty(warnings);

        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "config.json");
        var store = new JsonConfigStore(path);
        store.Save(clean);

        Assert.Equal(FanLocation.NotConnected, store.Load().Fans.Single(f => f.FanId == "empty").Location);
        // Stored as its number, appended last: an older version reads an undefined value and its sanitizer resets it to
        // „no position" with a warning, instead of failing on an unknown name.
        Assert.Contains($"\"location\": {(int)FanLocation.NotConnected}", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal(FanLocation.NotConnected, Enum.GetValues<FanLocation>().Max());
    }
}
