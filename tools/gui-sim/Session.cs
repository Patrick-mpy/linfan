// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia.Headless;
using Avalonia.Threading;

namespace LinFan.GuiSim;

/// <summary>
/// One simulator run: starts the stack, shows the main window and answers the commands one by one on the UI thread -
/// payload lines (two spaces in front) first, then exactly one <c>ok …</c> or <c>error …</c>. Things that happen
/// between commands (a GUI error, the daemon failing) come as <c>! …</c> lines before the next answer.
/// </summary>
internal sealed partial class Session
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    private readonly SimOptions _options;
    private readonly ConcurrentQueue<string> _events = new();
    private readonly StringBuilder _payload = new();
    private SimStack _stack = null!;
    private Screens _screens = null!;
    private bool _quit;
    private bool _failed;

    private Session(SimOptions options) => _options = options;

    private bool Headless => !_options.Window;

    /// <summary>Runs the session to its end; the process exit code.</summary>
    public static async Task<int> RunAsync(SimOptions options)
    {
        var session = new Session(options);
        try
        {
            return await session.RunAsync();
        }
        catch (Exception ex)
        {
            Answer($"error startup failed: {ex}");
            return 1;
        }
    }

    private async Task<int> RunAsync()
    {
        Scenario scenario = Scenario.Load(_options.Scenario);
        var source = new CommandSource(_options.Script, _options.Stdin);
        _stack = await SimStack.StartAsync(scenario, _options, e => _events.Enqueue(e));
        bool keepState = true;
        try
        {
            Dispatcher.UIThread.UnhandledException += _stack.OnUnhandled;
            Info($"state {_stack.Dir.FullName} (config, ui settings, gui.log, daemon.log)");
            Info($"shots {_options.Out}");
            Info($"endpoint {_stack.Endpoint} (private to this run)");
            _screens = new Screens(_stack.ShowWindow(), Headless);
            var closed = new TaskCompletionSource();
            _stack.Window!.Closed += (_, _) => closed.TrySetResult();

            var sw = Stopwatch.StartNew();
            while (!_stack.Controller.Connected)
            {
                if (_stack.DaemonFailure is { } failure)
                    throw new InvalidOperationException("The daemon failed at start.", failure);
                if (sw.Elapsed > ConnectTimeout)
                    throw new TimeoutException($"The GUI did not connect within {ConnectTimeout.TotalSeconds:0} s.");
                await Task.Delay(20);
            }
            await Ticks(2);
            Answer(string.Create(CultureInfo.InvariantCulture,
                $"ok ready scenario={scenario.Name} mode={(Headless ? "headless" : "window")} speed={_options.Speed} tick={_stack.Clock.Second.TotalMilliseconds:0}ms"));

            while (!_quit)
            {
                Task<(string Line, bool FromScript)?> waiting = source.NextAsync();
                if (await Task.WhenAny(waiting, closed.Task) != waiting || await waiting is not { } next)
                    break;
                if (next.FromScript)
                    Console.WriteLine("> " + next.Line);
                bool ok = await ExecuteAsync(next.Line);
                if (!ok && next.FromScript && !_options.KeepGoing)
                {
                    _failed = true;
                    break;
                }
                _failed |= !ok && next.FromScript;
            }
            // A real window stays until it is closed: a desktop agent may start the run with nothing on stdin.
            if (!Headless && !_quit && !closed.Task.IsCompleted)
            {
                Info("no more commands - the run ends when the window is closed");
                await closed.Task;
            }
            keepState = _failed;
            return _failed ? 1 : 0;
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= _stack.OnUnhandled;
            await _stack.DisposeAsync();
            if (!keepState)
                TryDelete(_stack.Dir);
            else
                Info($"state kept: {_stack.Dir.FullName}");
        }
    }

    private async Task<bool> ExecuteAsync(string line)
    {
        _payload.Clear();
        string answer;
        bool ok;
        try
        {
            answer = "ok " + await DispatchAsync(line);
            ok = true;
        }
        catch (CommandException ex)
        {
            answer = "error " + ex.Message;
            ok = false;
        }
        catch (Exception ex)
        {
            answer = $"error {ex.GetType().Name}: {ex.Message}";
            ok = false;
        }
        if (_stack.DaemonFailure is { } failure)
            _events.Enqueue("daemon-failed " + failure.InnerException?.Message);
        if (_payload.Length > 0)
            Console.Write(_payload.ToString());
        bool reported = false;
        while (_events.TryDequeue(out string? e))
        {
            Console.WriteLine("! " + e);
            reported = true;
        }
        // The GUI only shows a toast for an error it caught, the daemon goes on without a word: either fails the command.
        if (reported && ok)
        {
            answer = "error " + answer[3..] + " - but errors were reported (! lines)";
            ok = false;
        }
        Answer(answer);
        return ok;
    }

    private Task<string> DispatchAsync(string line)
    {
        List<string> args = Tokens(line);
        string rest = args.Count > 1 ? line[(line.IndexOf(args[0], StringComparison.Ordinal) + args[0].Length)..].Trim() : "";
        return args[0].ToLowerInvariant() switch
        {
            "help" => Task.FromResult(Help()),
            "quit" or "exit" => Quit(),
            "wait" => Wait(Int(Arg(args, 1, "wait <ms>"))),
            "ticks" => TicksCommand(Int(Arg(args, 1, "ticks <n>"))),
            "settle" => SettleCommand(),
            "size" => Size(Number(Arg(args, 1, "size <w> <h>")), Number(Arg(args, 2, "size <w> <h>"))),
            "scale" => Scale(Number(Arg(args, 1, "scale <factor>"))),
            "theme" => Theme(Arg(args, 1, "theme <name> [accent]"), args.Count > 2 ? args[2] : null),
            "lang" => Language(Arg(args, 1, "lang en|de|system")),
            "windows" => Task.FromResult(Windows()),
            "focus" => Task.FromResult(FocusCommand(Arg(args, 1, "focus <index|type|main|auto>"))),
            "close" => Close(args.Count > 1 ? args[1] : null),
            "click" => Click(Need(rest, "click <selector>"), Avalonia.Input.MouseButton.Left, 1),
            "doubleclick" => Click(Need(rest, "doubleclick <selector>"), Avalonia.Input.MouseButton.Left, 2),
            "rightclick" => Click(Need(rest, "rightclick <selector>"), Avalonia.Input.MouseButton.Right, 1),
            "hover" => Hover(Need(rest, "hover <selector>")),
            "drag" => Drag(args),
            "scroll" => Scroll(args),
            "clickat" => ClickAt(Number(Arg(args, 1, "clickat <x> <y>")), Number(Arg(args, 2, "clickat <x> <y>"))),
            "type" => TypeText(Need(rest, "type <text>")),
            "key" => Key(Arg(args, 1, "key <gesture>")),
            "shot" => Shot(Arg(args, 1, "shot <name> [window]"), args.Count > 2 ? args[2] : null),
            "tree" => Task.FromResult(Tree(rest)),
            "get" => Task.FromResult(Get(args)),
            "assert" => Task.FromResult(Assert(args)),
            "hw" => Task.FromResult(Hardware(args)),
            _ => throw new CommandException($"Unknown command '{args[0]}' (try 'help')."),
        };
    }

    private Task<string> Quit()
    {
        _quit = true;
        return Task.FromResult("bye");
    }

    private async Task<string> Wait(int ms)
    {
        await Task.Delay(ms);
        await Settle();
        return $"waited {ms} ms";
    }

    private async Task<string> TicksCommand(int n)
    {
        await Ticks(n);
        return $"{n} ticks, passes={_stack.Hardware.Passes}";
    }

    private async Task<string> SettleCommand()
    {
        await Ticks(1);
        return "settled";
    }

    /// <summary>
    /// Waits until the daemon has run <paramref name="n"/> more ticks and the GUI has had time to apply the last one (a
    /// poll interval and a bit), then lets layout and rendering catch up.
    /// </summary>
    private async Task Ticks(int n)
    {
        long until = _stack.Hardware.Passes + n + 1; // the pass after the n-th tick: that tick's snapshot is out
        var limit = Stopwatch.StartNew();
        TimeSpan timeout = TimeSpan.FromSeconds(10) + 3 * n * _stack.Clock.Second;
        while (_stack.Hardware.Passes < until)
        {
            if (_stack.DaemonFailure is not null)
                throw new CommandException("The daemon's loop has failed (see daemon.log in the state folder).");
            if (limit.Elapsed > timeout)
                throw new CommandException($"The daemon ran no {n} ticks within {timeout.TotalSeconds:0} s.");
            await Task.Delay(5);
        }
        await Task.Delay(_stack.Clock.Second * 1.5);
        await Settle();
    }

    /// <summary>Lets the dispatcher, layout and rendering catch up: a few frames.</summary>
    private async Task Settle()
    {
        for (int i = 0; i < 4; i++)
        {
            RenderFrame();
            await Task.Delay(16);
        }
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        RenderFrame();
    }

    private void RenderFrame()
    {
        if (Headless)
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private void Line(string text) => _payload.Append("  ").AppendLine(text);

    private static void Info(string text) => Console.WriteLine("# " + text);

    private static void Answer(string text)
    {
        Console.WriteLine(text);
        Console.Out.Flush();
    }

    private static string Help() =>
        """
        commands (see tools/gui-sim/README.md):
          size W H | scale F | theme NAME [ACCENT] | lang en|de|system
          click SEL | doubleclick SEL | rightclick SEL | hover SEL | drag SEL DX DY | scroll SEL DY | clickat X Y
          type TEXT | key GESTURE (Ctrl+S, Escape, Tab, Down...)
          wait MS | ticks N | settle
          shot NAME [WINDOW] | tree [SEL] | get SEL PROP | assert SEL PROP VALUE
          windows | focus INDEX|TYPE|main|auto | close [WINDOW] | quit
          hw [status] | hw temp ID C | hw rpm FAN FACTOR | hw unplug FAN [zero|none] | hw plug FAN
          hw writefail on|off | hw remove FAN | hw return FAN | hw add FAN [NAME] | hw sensor ID gone|back
          selectors: #Name  @AutomationId  text:Visible text  tip:Tooltip  Type  - each with [n]; A >> B = B inside A
        """.TrimEnd();

    /// <summary>Splits a command line at blanks; "double quotes" keep blanks inside one argument.</summary>
    private static List<string> Tokens(string line)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool quoted = false, any = false;
        foreach (char ch in line)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (any)
                    tokens.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else
            {
                current.Append(ch);
                any = true;
            }
        }
        if (any)
            tokens.Add(current.ToString());
        return tokens;
    }

    private static string Arg(List<string> args, int i, string usage) =>
        i < args.Count ? args[i] : throw new CommandException("usage: " + usage);

    private static string Need(string rest, string usage) =>
        rest.Length > 0 ? rest.Trim('"') : throw new CommandException("usage: " + usage);

    private static int Int(string s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : throw new CommandException($"Not a whole number: {s}");

    private static double Number(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : throw new CommandException($"Not a number: {s}");

    private static void TryDelete(DirectoryInfo dir)
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { } // a leftover temp folder harms nothing
        catch (UnauthorizedAccessException) { }
    }
}
