// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using Xunit;

namespace LinFan.Conformance;

/// <summary>
/// Ausführbare Spezifikation des Backend-Vertrags (<see cref="ISensorBackend"/> + <see cref="IFanController"/>).
/// Sie nagelt die Fail-Safe-relevanten Verhaltenszusagen als Invarianten INV-1..INV-10 fest, die die
/// Doku in <c>Abstractions/</c> beschreibt. Ein vertragstreues-aber-verhaltensabweichendes Backend fällt hier durch.
/// <para>
/// Ein neues Backend leitet diese Basis in seinem <em>eigenen</em> Test-Projekt ab und liefert die Hooks
/// (Linux: <c>LinuxHwmonConformanceTests</c> über ein Fake-sysfs je hwmon-Baum; Windows, macOS über ihre Fakes).
/// Schema:
/// <code>
/// public sealed class LinuxHwmonConformanceTests : BackendConformanceTests
/// {
///     protected override BackendUnderTest CreateBackend()
///     {
///         var backend = new LinuxHwmonBackend(); // ISensorBackend + IFanController in einem
///         return new BackendUnderTest(backend, backend, backend);
///     }
/// }
/// </code>
/// Core.Tests referenziert <c>LinFan.Hardware.*</c> bewusst NICHT (Schichtgrenze) - der Linux/Windows-
/// Beweis lebt in <c>Hardware.Linux.Tests</c> bzw. später <c>Hardware.Windows.Tests</c>. Das hiesige
/// <see cref="ConformanceReferenceBackend"/> hält die Spezifikation hardwarefrei in CI grün.
/// </para>
/// </summary>
public abstract class BackendConformanceTests
{
    /// <summary>Das zu prüfende Backend plus die Test-Hooks, die zum Aufbau der Szenarien nötig sind.</summary>
    /// <param name="Sensors">Sensor-Rolle des Backends.</param>
    /// <param name="Fans">Fan-Steuer-Rolle des Backends.</param>
    /// <param name="Disposable">Gemeinsam zu entsorgendes Objekt (oft = Backend selbst, eine Instanz für beide Rollen).</param>
    protected sealed record BackendUnderTest(ISensorBackend Sensors, IFanController Fans, IDisposable Disposable);

    /// <summary>
    /// Liefert ein einsatzbereites Backend mit mindestens: einem steuerbaren Lüfter, einem nicht-steuerbaren
    /// Lüfter, einem lesbaren Sensor und einem Sensor, der gerade <see cref="double.NaN"/> liefert.
    /// </summary>
    protected abstract BackendUnderTest CreateBackend();

    /// <summary>Obere Zeitschranke für einen einzelnen Vertrags-Call (INV-7). Großzügig für CI-Jitter.</summary>
    protected virtual TimeSpan MaxCallLatency => TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Erlaubte Abweichung beim PWM-Round-Trip (<c>SetPwm(v)</c> → <c>GetPwm()</c>) in INV-4. <b>0</b> für
    /// exakte Backends (Linux sysfs, Referenz). Ein Backend, das intern verlustbehaftet auf Prozent mappt
    /// (Windows/LHM: 0..255 → % → 0..255), überschreibt das mit z. B. <b>3</b>. Betrifft nur den exakten
    /// Round-Trip-Wert - die Sicherheits-Asserts (Auto bzw. exakt 255, das auch über Prozent verlustfrei
    /// zurückkommt) bleiben bewusst exakt.
    /// </summary>
    protected virtual int PwmRoundTripTolerance => 0;

    // --- Auswahl-Helfer: erster steuerbarer / nicht-steuerbarer Kanal --------

    private static FanId FirstControllable(IFanController fans) =>
        fans.DiscoverFans().First(f => f.CanControl).Id;

    // === INV-1: RestoreDefaults landet kühlungs-sicher, NIE auf dem vorherigen niedrigen Wert ==========

    [Fact]
    public void Inv1_RestoreDefaults_LeavesControllableChannelsSafe_NotPreviousLowPwm()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        foreach (var fan in b.Fans.DiscoverFans().Where(f => f.CanControl))
            b.Fans.SetPwm(fan.Id, 1); // niedrig: Lüfter quasi aus

        b.Fans.RestoreDefaults();

        foreach (var fan in b.Fans.DiscoverFans().Where(f => f.CanControl))
        {
            var mode = b.Fans.GetMode(fan.Id);
            byte pwm = b.Fans.GetPwm(fan.Id);

            bool safe = mode == FanMode.Auto || pwm == 255;
            Assert.True(safe, $"Kanal {fan.Id} nach RestoreDefaults weder Auto (war {mode}) noch Volllast (pwm {pwm}).");

            // Explizit: NIE auf dem vorher gesetzten niedrigen Wert hängen geblieben (der gefährliche Fall).
            if (mode == FanMode.Manual)
                Assert.NotEqual((byte)1, pwm);
        }
    }

    // === INV-2: best-effort über mehrere Kanäle, ein Write-Fehler stoppt die übrigen nicht ============
    // Mit einem eigens fehlerinjizierenden Backend (ein Kanal wirft beim Write) statt CreateBackend().

    [Fact]
    public void Inv2_RestoreDefaults_IsBestEffort_AcrossChannels_AndDoesNotThrow()
    {
        var (_, fans) = FaultBackends.WithOneFailingWrite();
        using var _ = fans;

        var ok = new FanId("ok");
        var broken = new FanId("broken");
        fans.SetPwm(ok, 1); // gesunder Kanal niedrig

        var ex = Record.Exception(() => fans.RestoreDefaults());
        Assert.Null(ex); // wirft nicht, obwohl ein Kanal beim Write scheitert

        // Der gesunde Kanal landet sicher, obwohl der kaputte davor/danach scheiterte.
        Assert.True(fans.GetMode(ok) == FanMode.Auto || fans.GetPwm(ok) == 255);
        Assert.True(fans.CanControl(broken)); // der kaputte Kanal bleibt sichtbar/bekannt
    }

    // === INV-2b: Dispose nach einem Write stellt den sicheren Zustand best-effort her und WIRFT NIE - ==
    // auch wenn ein Kanal beim Restore-Write fehlschlägt. Genau der Shutdown-Pfad (using/SIGTERM), der den
    // Fail-Safe garantiert erreichen muss; eine durchschlagende Exception aus Dispose würde ihn vereiteln.

    [Fact]
    public void Inv2b_Dispose_DoesNotThrow_EvenIfAChannelFailsToRestore()
    {
        var (_, fans) = FaultBackends.WithOneFailingWrite();

        var ok = new FanId("ok");
        var broken = new FanId("broken");
        fans.SetPwm(ok, 1); // gesunder Kanal niedrig - Dispose muss ihn trotzdem sicher hinterlassen

        var ex = Record.Exception(() => fans.Dispose());
        Assert.Null(ex); // Dispose wirft nicht, obwohl der kaputte Kanal beim Restore-Write scheitert

        // Best-effort erfüllt: der gesunde Kanal ist nach Dispose sicher (Auto oder Volllast).
        Assert.True(fans.GetMode(ok) == FanMode.Auto || fans.GetPwm(ok) == 255);
    }

    // === INV-2c: Dispose after a write restores on its own - no RestoreDefaults before it ================
    // An instance that never wrote may leave the fans alone on Dispose (a read-only CLI command next to a running
    // daemon); one that did - SetPwm, or SetMode to manual - must leave every channel it wrote safe.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inv2c_Dispose_AfterAWrite_LeavesTheChannelsSafe_WithoutAnExplicitRestore(bool viaSetMode)
    {
        var b = CreateBackend();
        var controllable = b.Fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToArray();
        foreach (var id in controllable)
        {
            if (viaSetMode)
                b.Fans.SetMode(id, FanMode.Manual);
            else
                b.Fans.SetPwm(id, 1);
        }

        b.Disposable.Dispose();

        foreach (var id in controllable)
        {
            var mode = b.Fans.GetMode(id);
            byte pwm = b.Fans.GetPwm(id);
            Assert.True(mode == FanMode.Auto || pwm == 255,
                $"Kanal {id} nach Write + Dispose weder Auto (war {mode}) noch Volllast (pwm {pwm}).");
        }
    }

    // === INV-2d: no manual write after Dispose ==========================================================
    // Dispose has handed every channel back; a manual write after it would run with nothing left to undo it. Going back
    // to auto (SetMode Auto, RestoreDefaults) is not refused for that - the safe direction (INV-3), even where the closed
    // device can no longer take the write.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inv2d_AManualWriteAfterDispose_IsRefused_AndTheChannelsStaySafe(bool viaSetMode)
    {
        var b = CreateBackend();
        var controllable = b.Fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToArray();
        foreach (var id in controllable)
            b.Fans.SetPwm(id, 1);

        b.Disposable.Dispose();

        foreach (var id in controllable)
        {
            Assert.Throws<ObjectDisposedException>(() =>
            {
                if (viaSetMode)
                    b.Fans.SetMode(id, FanMode.Manual);
                else
                    b.Fans.SetPwm(id, 1);
            });
            var mode = b.Fans.GetMode(id);
            byte pwm = b.Fans.GetPwm(id);
            Assert.True(mode == FanMode.Auto || pwm == 255,
                $"Kanal {id} nach Write-Versuch nach Dispose weder Auto (war {mode}) noch Volllast (pwm {pwm}).");
        }
    }

    // === INV-11: a held channel (a water pump) is never handed back to firmware auto ====================
    // Backends that implement IHeldChannels skip such a channel in RestoreDefaults, in the restore of Dispose and in
    // the roll-back of a failed write; it keeps the value written to it (full speed, by the caller). Other channels
    // behave as before, and a held channel the instance never wrote is not touched at all.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inv11_AHeldChannel_StaysManualOnItsValue_WhileTheOthersAreRestored(bool viaDispose)
    {
        var b = CreateBackend();
        if (b.Fans is not IHeldChannels held)
            return; // the capability is optional
        var controllable = b.Fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToArray();
        Assert.NotEmpty(controllable); // never vacuously green
        var pump = controllable[0];
        held.SetHeldChannels(new HashSet<string> { pump.Value });
        foreach (var id in controllable)
            b.Fans.SetPwm(id, id == pump ? (byte)255 : (byte)1);

        if (viaDispose)
            b.Disposable.Dispose();
        else
            b.Fans.RestoreDefaults();

        Assert.Equal(FanMode.Manual, b.Fans.GetMode(pump));
        Assert.True(b.Fans.GetPwm(pump) >= 255 - PwmRoundTripTolerance, $"Pumpe {pump} verlor ihren Wert.");
        foreach (var id in controllable.Where(i => i != pump))
        {
            var mode = b.Fans.GetMode(id);
            byte pwm = b.Fans.GetPwm(id);
            Assert.True(mode == FanMode.Auto || pwm == 255, $"Kanal {id} nicht sicher (Modus {mode}, pwm {pwm}).");
        }
        b.Disposable.Dispose();
    }

    [Fact]
    public void Inv11_AHeldChannelTheInstanceNeverWrote_IsNotTouched()
    {
        var b = CreateBackend();
        if (b.Fans is not IHeldChannels held)
            return;
        var controllable = b.Fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToArray();
        Assert.NotEmpty(controllable);
        var untouched = controllable[0];
        var written = controllable.Length > 1 ? controllable[1] : (FanId?)null; // a one-fan backend: restore only
        var modeBefore = b.Fans.GetMode(untouched);
        byte pwmBefore = b.Fans.GetPwm(untouched);
        held.SetHeldChannels(new HashSet<string> { untouched.Value });
        if (written is { } other)
            b.Fans.SetPwm(other, 1);

        b.Fans.RestoreDefaults();
        b.Disposable.Dispose();

        Assert.Equal(modeBefore, b.Fans.GetMode(untouched));
        Assert.Equal(pwmBefore, b.Fans.GetPwm(untouched));
    }

    [Fact]
    public void Inv11_TheHeldSet_IsReplacedAsAWhole()
    {
        var b = CreateBackend();
        if (b.Fans is not IHeldChannels held)
            return;
        using var lifetime = b.Disposable;
        var controllable = b.Fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToArray();
        Assert.NotEmpty(controllable);
        var first = controllable[0];
        foreach (var id in controllable)
            b.Fans.SetPwm(id, 128); // below full speed: a channel still held would stay manual at 128

        held.SetHeldChannels(new HashSet<string> { first.Value });
        held.SetHeldChannels(new HashSet<string>()); // released again: the channel is restored like any other
        b.Fans.RestoreDefaults();

        // Like any other: firmware auto, or full speed on a channel without an auto mode (INV-1).
        var mode = b.Fans.GetMode(first);
        byte pwm = b.Fans.GetPwm(first);
        Assert.True(mode == FanMode.Auto || pwm >= 255 - PwmRoundTripTolerance,
            $"Channel {first} not safe after its release (mode {mode}, pwm {pwm}).");
    }

    // === INV-3: idempotent + nach Dispose wiederholbar, Endzustand sicher =============================

    [Fact]
    public void Inv3_RestoreDefaults_And_Dispose_AreIdempotent_NoThrow()
    {
        var b = CreateBackend();

        var controllable = b.Fans.DiscoverFans().Where(f => f.CanControl).Select(f => f.Id).ToArray();
        foreach (var id in controllable)
            b.Fans.SetPwm(id, 1);

        var ex = Record.Exception(() =>
        {
            b.Fans.RestoreDefaults();
            b.Fans.RestoreDefaults();
            b.Disposable.Dispose();
            b.Disposable.Dispose();
            // Vertrag: RestoreDefaults ist „nach Dispose wiederholbar" - NACH Dispose erneut aufrufen
            // darf NICHT werfen (ein Shutdown-Pfad kann den Fail-Safe nach dem Dispose noch anstoßen).
            b.Fans.RestoreDefaults();
        });

        Assert.Null(ex);

        // Endzustand bleibt sicher, auch nach dem Restore nach Dispose: jeder steuerbare Kanal Auto oder 255.
        foreach (var id in controllable)
        {
            var mode = b.Fans.GetMode(id);
            byte pwm = b.Fans.GetPwm(id);
            Assert.True(mode == FanMode.Auto || pwm == 255,
                $"Kanal {id} nach RestoreDefaults-nach-Dispose weder Auto (war {mode}) noch Volllast (pwm {pwm}).");
        }
    }

    // === INV-4: SetPwm erzwingt Manual, ohne vorheriges SetMode =======================================

    [Fact]
    public void Inv4_SetPwm_ForcesManual_WithoutPriorSetMode()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        var id = FirstControllable(b.Fans);
        Assert.Equal(FanMode.Auto, b.Fans.GetMode(id)); // Ausgangsannahme: steuerbarer Kanal startet in Auto

        b.Fans.SetPwm(id, 123); // KEIN SetMode(Manual) davor

        Assert.Equal(FanMode.Manual, b.Fans.GetMode(id));
        // Round-Trip soweit lesbar; verlustbehaftete (Prozent-)Backends innerhalb der Toleranz (siehe Hook).
        Assert.InRange((int)b.Fans.GetPwm(id), 123 - PwmRoundTripTolerance, 123 + PwmRoundTripTolerance);
    }

    // === INV-5: Discovery ↔ Steuerung-Konsistenz; wiederholte Discovery liefert stabile IDs ===========

    [Fact]
    public void Inv5_EveryDiscoveredId_IsValidAcrossAllCalls()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        foreach (var sensor in b.Sensors.DiscoverSensors())
            Assert.False(double.IsPositiveInfinity(b.Sensors.ReadValue(sensor.Id))); // gültig (Wert oder NaN), kein Throw

        foreach (var fan in b.Fans.DiscoverFans())
        {
            // Alle Lese-Abfragen sind für jede gemeldete id gültig.
            _ = b.Fans.CanControl(fan.Id);
            _ = b.Fans.GetMode(fan.Id);
            _ = b.Fans.GetPwm(fan.Id);
            if (fan.CanControl)
            {
                var ex = Record.Exception(() => b.Fans.SetPwm(fan.Id, 100));
                Assert.Null(ex);
            }
        }
    }

    [Fact]
    public void Inv5_Discovery_YieldsStableIds_AcrossRepeatedCalls()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        var fans1 = b.Fans.DiscoverFans().Select(f => f.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        var fans2 = b.Fans.DiscoverFans().Select(f => f.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(fans1, fans2);

        var s1 = b.Sensors.DiscoverSensors().Select(s => s.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        var s2 = b.Sensors.DiscoverSensors().Select(s => s.Id.Value).OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(s1, s2);
    }

    /// <summary>
    /// A rescan with nothing new reports no change and leaves every descriptor as it was, and it writes nothing - the
    /// loop runs it every few seconds next to its own writes.
    /// </summary>
    [Fact]
    public void Inv5_ARescanWithNothingNew_ChangesNoDescriptor_AndWritesNothing()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;
        if (b.Sensors is not IHardwareRescan rescan)
            return; // a backend without rescans keeps its discovery anyway

        var fans = b.Fans.DiscoverFans().ToList();
        var sensors = b.Sensors.DiscoverSensors().ToList();
        var pwm = fans.Where(f => f.CanControl).ToDictionary(f => f.Id, f => b.Fans.GetPwm(f.Id));

        Assert.Null(rescan.Rescan());

        Assert.Equal(fans, b.Fans.DiscoverFans());
        Assert.Equal(sensors, b.Sensors.DiscoverSensors());
        Assert.All(pwm, p => Assert.Equal(p.Value, b.Fans.GetPwm(p.Key)));
    }

    // === INV-6: bekannter Sensor-Kanal wirft nie, liefert immer double (auch NaN) =====================

    [Fact]
    public void Inv6_ReadValue_KnownChannel_NeverThrows_ReturnsDouble()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        foreach (var sensor in b.Sensors.DiscoverSensors())
        {
            double value = double.NegativeInfinity;
            var ex = Record.Exception(() => value = b.Sensors.ReadValue(sensor.Id));
            Assert.Null(ex);
            Assert.False(double.IsPositiveInfinity(value)); // ein double (ggf. NaN), kein „nie geschrieben"-Sentinel
        }
    }

    [Fact]
    public void Inv6_ReadValue_NaNCapableChannel_YieldsNaN_NotException()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        // Mindestens ein Sensor liefert laut Vertrag des CreateBackend NaN (gerade nicht lesbar).
        bool sawNaN = b.Sensors.DiscoverSensors().Any(s => double.IsNaN(b.Sensors.ReadValue(s.Id)));
        Assert.True(sawNaN, "CreateBackend muss einen NaN-fähigen Sensor bereitstellen (Vertrag der Hook).");
    }

    // === INV-7 (Windows-Risiko): jeder Vertrags-Call unter der Latenz-Obergrenze ======================

    [Fact]
    public void Inv7_AllContractCalls_StayUnderLatencyBound()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        var sensorId = b.Sensors.DiscoverSensors().First().Id;
        var fanId = FirstControllable(b.Fans);

        AssertUnderBound(() => b.Sensors.DiscoverSensors(), nameof(ISensorBackend.DiscoverSensors));
        AssertUnderBound(() => b.Sensors.ReadValue(sensorId), nameof(ISensorBackend.ReadValue));
        AssertUnderBound(() => b.Fans.DiscoverFans(), nameof(IFanController.DiscoverFans));
        AssertUnderBound(() => b.Fans.CanControl(fanId), nameof(IFanController.CanControl));
        AssertUnderBound(() => b.Fans.GetMode(fanId), nameof(IFanController.GetMode));
        AssertUnderBound(() => b.Fans.GetPwm(fanId), nameof(IFanController.GetPwm));
        AssertUnderBound(() => b.Fans.SetPwm(fanId, 100), nameof(IFanController.SetPwm));
        AssertUnderBound(() =>
        {
            try
            {
                b.Fans.SetMode(fanId, FanMode.Auto);
            }
            catch (NotSupportedException)
            {
                // a channel without an auto mode (IFanController.SetMode) - the call still has to return in time
            }
        }, nameof(IFanController.SetMode));
        AssertUnderBound(() => b.Fans.RestoreDefaults(), nameof(IFanController.RestoreDefaults));
    }

    private void AssertUnderBound(Action call, string name)
    {
        var sw = Stopwatch.StartNew();
        call();
        sw.Stop();
        Assert.True(sw.Elapsed <= MaxCallLatency,
            $"{name} brauchte {sw.ElapsedMilliseconds} ms (> {MaxCallLatency.TotalMilliseconds} ms) - blockierendes Backend?");
    }

    // === INV-8: CanControl stabil + deckungsgleich mit FanDescriptor; true ⇒ SetPwm wirft nicht ========

    [Fact]
    public void Inv8_CanControl_IsStable_AndMatchesDescriptor()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        foreach (var fan in b.Fans.DiscoverFans())
        {
            bool first = b.Fans.CanControl(fan.Id);
            Assert.Equal(fan.CanControl, first); // deckungsgleich mit dem Descriptor-Feld

            for (int i = 0; i < 5; i++)
                Assert.Equal(first, b.Fans.CanControl(fan.Id)); // stabil über die Instanzlebensdauer
        }
    }

    [Fact]
    public void Inv8_CanControlTrue_Implies_SetPwm_DoesNotThrow()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        foreach (var fan in b.Fans.DiscoverFans().Where(f => f.CanControl))
        {
            var ex = Record.Exception(() => b.Fans.SetPwm(fan.Id, 128));
            Assert.Null(ex);
        }
    }

    // === INV-10: GetPwm für bekannte id wirft nie (Fallback); GetMode höchstens IOException (unlesbar) ===

    [Fact]
    public void Inv10_GetPwm_NeverThrows_GetMode_OnlyAnIOException_ForAKnownId()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        foreach (var fan in b.Fans.DiscoverFans()) // explizit AUCH die nicht-steuerbaren Kanäle
        {
            var exMode = Record.Exception(() => b.Fans.GetMode(fan.Id));
            var exPwm = Record.Exception(() => b.Fans.GetPwm(fan.Id));
            Assert.True(exMode is null or IOException, $"GetMode({fan.Id}) threw {exMode?.GetType().Name}");
            Assert.Null(exPwm);
        }
    }

    // === INV-9 (Windows-Risiko): nebenläufiges Hämmern ohne Crash/State-Korruption ====================
    // Hintergrund: ReadValue läuft NICHT durch das Fan-Lock - muss parallel zu Fan-Writes sicher sein.

    [Fact]
    public void Inv9_ConcurrentReadValue_SetPwm_RestoreDefaults_DoNotCrash()
    {
        var b = CreateBackend();
        using var lifetime = b.Disposable;

        var sensorId = b.Sensors.DiscoverSensors().First().Id;
        var fanId = FirstControllable(b.Fans);

        var failures = HammerConcurrently(b.Sensors, b.Fans, sensorId, fanId);

        Assert.Empty(failures);

        // Endzustand konsistent: bekannter Kanal weiter abfragbar, Sensor weiter lesbar.
        Assert.False(double.IsPositiveInfinity(b.Sensors.ReadValue(sensorId)));
        _ = b.Fans.GetMode(fanId);
        _ = b.Fans.GetPwm(fanId);
    }

    /// <summary>
    /// Hämmert <see cref="ISensorBackend.ReadValue"/> nebenläufig zu <see cref="IFanController.SetPwm"/>/
    /// <see cref="IFanController.RestoreDefaults"/> und sammelt alle Worker-Exceptions ein. Extrahiert, damit
    /// INV-9 sowohl positiv (Referenz-Backend → leer) als auch im Negativ-Beweis (racy Backend → reißt) gegen
    /// ein <em>beliebiges</em> Backend laufen kann. Großzügig dimensioniert (8 Threads × 1000 Iterationen), damit
    /// ein nicht thread-sicheres Backend die Race verlässlich auslöst statt nur sporadisch.
    /// </summary>
    protected static IReadOnlyList<Exception> HammerConcurrently(
        ISensorBackend sensors, IFanController fans, SensorId sensorId, FanId fanId,
        int threads = 8, int iterations = 1000)
    {
        var failures = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        using var start = new ManualResetEventSlim(false);

        var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            start.Wait();
            try
            {
                for (int i = 0; i < iterations; i++)
                {
                    switch ((t + i) % 3)
                    {
                        case 0: _ = sensors.ReadValue(sensorId); break;
                        case 1: fans.SetPwm(fanId, (byte)(i % 256)); break;
                        default: fans.RestoreDefaults(); break;
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        })).ToArray();

        foreach (var w in workers) w.Start();
        start.Set();
        foreach (var w in workers) w.Join();

        return failures.ToArray();
    }
}
