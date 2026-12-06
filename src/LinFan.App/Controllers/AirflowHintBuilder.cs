// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows.Input;
using LinFan.App.Localization;
using LinFan.Core.Models;
using LinFan.Core.Services;

namespace LinFan.App.Controllers;

/// <summary>
/// The notices of an airflow analysis, each with the action that resolves it - shared by Settings › Airflow and the
/// assistant's airflow step, which differ only in where the actions lead (<see cref="AirflowHintActions"/>).
/// </summary>
public static class AirflowHintBuilder
{
    /// <param name="fans">The fans that move air, in list order.</param>
    /// <param name="calibrationBlocked">Calibrating cannot start right now (offline, dry run, another device action).</param>
    public static IReadOnlyList<AirflowHintRow> Build(AirflowTuneResult result, IReadOnlyList<AirflowHintFan> fans,
                                                      CaseType caseType, bool calibrationBlocked, AirflowHintActions actions)
    {
        var hints = new List<AirflowHintRow>();

        // A fan turns on an output marked as not connected: someone plugged one in. The position stays until the user picks
        // one - a fan in the firmware's zero-RPM mode marked by hand would otherwise lose its mark whenever it spins up.
        foreach (AirflowHintFan fan in fans.Where(f => f.TurnsOnEmptyMark))
        {
            hints.Add(new AirflowHintRow(Localizer.Instance.Format("Airflow.HintNotConnectedTurns", fan.Name),
                IsWarn: true, Localizer.Instance["Airflow.SetPosition"], actions.Open(fan), actions.PositionTooltip));
        }

        // Only a fan on its curves falls back to the default one; a read-only one or one on hardware auto has none.
        foreach (AirflowHintFan fan in fans.Where(f => f.Location == FanLocation.Unspecified))
        {
            hints.Add(new AirflowHintRow(
                Localizer.Instance.Format(fan.IsControlled ? "Airflow.HintNoPosition" : "Airflow.HintNoPositionReadOnly", fan.Name),
                IsWarn: true, Localizer.Instance["Airflow.SetPosition"], actions.Open(fan), actions.PositionTooltip));
        }

        var uncalibrated = RowsOf(result.UncalibratedCaseFanIds);
        if (uncalibrated.Count > 0)
        {
            string text = uncalibrated.Count == 1
                ? Localizer.Instance.Format("Airflow.HintUncalibratedOne", uncalibrated[0].Name)
                : Localizer.Instance.Format("Airflow.HintUncalibrated", uncalibrated.Count);
            // Calibrating belongs to a fan LinFan controls: a fan on hardware auto is named, but not offered. While
            // calibrating cannot start the notice offers no action either.
            AirflowHintFan? calibratable = uncalibrated.FirstOrDefault(f => f.IsControlled);
            (string Label, ICommand? Command) calibrate = actions.CalibrateAll is { } all
                ? (Localizer.Instance["MainWindow.Calibrate"], all)
                : (uncalibrated.Count == 1 ? Localizer.Instance["MainWindow.Calibrate"]
                       : Localizer.Instance.Format("Airflow.CalibrateFan", calibratable?.Name ?? ""),
                   calibratable?.Calibrate);
            hints.Add(calibrationBlocked || calibratable is null || calibrate.Command is null
                ? new AirflowHintRow(text, IsWarn: false)
                : new AirflowHintRow(text, IsWarn: false, calibrate.Label, calibrate.Command, actions.CalibrateTooltip));
        }

        if (result.IntakeFans == 0 && result.ExhaustFans > 0 && fans.FirstOrDefault(IsExhaust) is { } exhaust)
            hints.Add(DirectionHint("Airflow.HintNoIntake", exhaust));
        if (result.ExhaustFans == 0 && result.IntakeFans > 0 && fans.FirstOrDefault(IsIntake) is { } intake)
            hints.Add(DirectionHint("Airflow.HintNoExhaust", intake));

        if (result.Hints.Contains(AirflowHint.NoCaseFans))
        {
            hints.Add(new AirflowHintRow(Localizer.Instance["Airflow.HintNoCaseFans"], IsWarn: false,
                Localizer.Instance["Airflow.ToFans"], actions.ToFans));
        }

        // The case type: positions it lacks, sides with both directions, a server fan against the flow.
        string caseName = CaseTypeText.Name(caseType);
        List<AirflowHintFan> outside = RowsOf(result.OutOfCaseFanIds);
        if (outside.Count > 0)
        {
            // What it costs differs: a tower or a server leaves the fan out of the balance, an open bench counts component
            // fans only, a laptop has no balance to leave.
            string suffix = caseType switch
            {
                CaseType.Open => "Open",
                CaseType.Laptop => "Laptop",
                _ => "",
            };
            string text = outside.Count == 1
                ? Localizer.Instance.Format("Airflow.HintNotInCaseOne" + suffix, outside[0].Name, caseName)
                : Localizer.Instance.Format("Airflow.HintNotInCase" + suffix, outside.Count, caseName);
            hints.Add(new AirflowHintRow(text, IsWarn: true, Localizer.Instance["Airflow.SetPosition"],
                actions.Open(outside[0]), actions.InCaseTooltip(caseName)));
        }
        foreach (AirflowMixedSide side in result.MixedSides)
        {
            // The fewer ones are the likelier mistake - that is the fan the action opens.
            List<AirflowHintFan> minority = RowsOf(side.IntakeFanIds.Count <= side.ExhaustFanIds.Count ? side.IntakeFanIds : side.ExhaustFanIds);
            if (minority.Count == 0)
                continue;
            hints.Add(DirectionHintFor(Localizer.Instance.Format("Airflow.HintMixedSide",
                CaseSchema.SideName(side.Side, caseType), side.IntakeFanIds.Count, side.ExhaustFanIds.Count), isWarn: false, minority[0]));
        }
        List<AirflowHintFan> against = RowsOf(result.AgainstFlowFanIds);
        if (against.Count > 0)
        {
            hints.Add(DirectionHintFor(against.Count == 1
                ? Localizer.Instance.Format("Airflow.HintAgainstFlowOne", against[0].Name)
                : Localizer.Instance.Format("Airflow.HintAgainstFlow", against.Count), isWarn: true, against[0]));
        }

        // The role curves' sources are guessed from sensor names - say so when none looks like the CPU.
        if (result.Hints.Contains(AirflowHint.NoCpuSensorDetected))
            hints.Add(new AirflowHintRow(Localizer.Instance["CurveEditorCtrl.AirflowHintNoCpuSensor"], IsWarn: false));
        if (result.Hints.Contains(AirflowHint.NoSensorsConfigured))
            hints.Add(new AirflowHintRow(Localizer.Instance["CurveEditorCtrl.AirflowHintNoSensors"], IsWarn: true));
        return hints;

        AirflowHintRow DirectionHint(string key, AirflowHintFan fan) => DirectionHintFor(Localizer.Instance[key], isWarn: true, fan);

        AirflowHintRow DirectionHintFor(string text, bool isWarn, AirflowHintFan fan) => new(
            text, isWarn, Localizer.Instance["Airflow.CheckDirection"], actions.Open(fan), actions.DirectionTooltip);

        List<AirflowHintFan> RowsOf(IEnumerable<string> ids) =>
            ids.Select(id => fans.FirstOrDefault(f => f.FanId == id)).OfType<AirflowHintFan>().ToList();

        // Only fans the balance counts - one at a position the type lacks is not what the notice is about.
        bool IsIntake(AirflowHintFan f) => IsCaseFan(f, AirflowDirection.Intake);
        bool IsExhaust(AirflowHintFan f) => IsCaseFan(f, AirflowDirection.Exhaust);
        bool IsCaseFan(AirflowHintFan f, AirflowDirection direction) =>
            FanLocationOption.DirectionOf(f.Location) == direction && CaseSchema.IsInSchema(f.Location, caseType);
    }
}
