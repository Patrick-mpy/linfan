// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.GuiSim;

/// <summary>A command that could not do what it was asked: its message is the answer's <c>error</c> line.</summary>
internal sealed class CommandException(string message) : Exception(message);
