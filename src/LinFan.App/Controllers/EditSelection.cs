// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Controllers;

/// <summary>
/// Where an edit happened: the profile and curve open in the curve editor, which of its two panes was shown and which of the
/// curve's points was selected (<c>-1</c>: none).
/// Stored with every history step, so undo brings the user back to the place of the change.
/// </summary>
public sealed record EditSelection(string? ProfileId, string? CurveId, CurveTabPane Pane, int PointIndex = -1);
