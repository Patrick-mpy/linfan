// SPDX-License-Identifier: GPL-3.0-or-later

using System.Threading.Channels;

namespace LinFan.GuiSim;

/// <summary>
/// The commands to run, in order: the script's lines, then (with <c>--stdin</c>) stdin's. Stdin is read on a thread of
/// its own, so the UI thread keeps running - and the GUI keeps polling - while nobody types.
/// </summary>
internal sealed class CommandSource
{
    private readonly Channel<(string Line, bool FromScript)> _lines = Channel.CreateUnbounded<(string, bool)>();

    public CommandSource(string? script, bool stdin)
    {
        if (script is not null)
        {
            foreach (string line in File.ReadAllLines(script))
                _lines.Writer.TryWrite((line, true));
        }
        if (!stdin)
        {
            _lines.Writer.TryComplete();
            return;
        }
        var reader = new Thread(() =>
        {
            while (Console.In.ReadLine() is { } line)
                _lines.Writer.TryWrite((line, false));
            _lines.Writer.TryComplete();
        })
        { IsBackground = true, Name = "stdin" };
        reader.Start();
    }

    /// <summary>The next command (blank lines and <c>#</c> comments skipped), <c>null</c> at the end.</summary>
    public async Task<(string Line, bool FromScript)?> NextAsync()
    {
        while (await _lines.Reader.WaitToReadAsync())
        {
            if (!_lines.Reader.TryRead(out var item))
                continue;
            string line = item.Line.Trim();
            if (line.Length > 0 && !line.StartsWith('#'))
                return (line, item.FromScript);
        }
        return null;
    }
}
