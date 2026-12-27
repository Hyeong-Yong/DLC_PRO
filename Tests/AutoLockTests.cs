using System.Globalization;
using System.Text.RegularExpressions;
using DLWC_Duo.Core;
using DLWC_Duo.Core.AutoLock;
using DLWC_Duo.Core.Calibration;

// 자동 락: 한계값 제한, 실측 PS 파형 피팅, 모드호핑이 있는 가상 레이저에서 찾기/재락. 루프백 시뮬레이터만 사용한다.
internal static class AutoLockTests
{
    private static int _count;
    private static void Check(bool value, string message) {
        if (!value) throw new Exception("FAIL AUTOLOCK " + message);
        _count++; Console.WriteLine("PASS AUTOLOCK " + message);
    }

    private static readonly LimitInput Good = new(18, 22, 91, 98, 40, 100, 1, 6);

    public static async Task RunAsync() {
        string dir = Path.Combine(Path.GetTempPath(), "autolock-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            Limits(dir);
            RealSpectra();
            History(dir);
            await DeviceAsync(dir);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        Console.WriteLine($"AUTOLOCK PASS: {_count} assertions");
    }

    // ---------------- 한계값을 적용하지 않으면 동작하지 않는다 ----------------
    private static void Limits(string dir) {
        var blank = new LimitInput(null, null, null, null, null, null, null, null);
        Check(AutoLockLimits.TryCreate(blank, null, out var e) == null && e.Count == 4, "blank limits are rejected with a reason per item");
        foreach (var (input, name) in new[] {
            (Good with { TempMax = null }, "missing temperature max"), (Good with { CurrentMin = null }, "missing current min"),
            (Good with { PztMax = null }, "missing PZT max"), (Good with { SweepMax = null }, "missing sweep max"),
            (Good with { TempMin = 22, TempMax = 22 }, "min = max"), (Good with { PztMin = 100, PztMax = 40 }, "reversed range"),
            (Good with { CurrentMax = double.NaN }, "NaN"), (Good with { SweepMin = 0 }, "zero sweep"), (Good with { SweepMax = 61 }, "sweep wider than PZT range") })
            Check(AutoLockLimits.TryCreate(input, null, out _) == null, "rejected: " + name);
        var device = new DeviceLimits(new ValueRange(15, 30), 106, new ValueRange(-1, 140));
        Check(AutoLockLimits.TryCreate(Good, device, out _) != null, "valid limits accepted");
        Check(AutoLockLimits.TryCreate(Good with { CurrentMax = 107 }, device, out e) == null && e[0].Contains("Maximum Current"), "current above device clip rejected");
        Check(AutoLockLimits.TryCreate(Good with { TempMin = 10 }, device, out _) == null, "temperature outside device range rejected");
        Check(AutoLockLimits.TryCreate(Good with { PztMax = 141 }, device, out _) == null, "PZT outside device range rejected");

        string path = Path.Combine(dir, "limits.ini");
        Check(AutoLockLimits.Load(path) == null, "no saved file = not applied");
        AutoLockLimits.TryCreate(Good, null, out _)!.Save(path);
        Check(AutoLockLimits.Load(path)!.ToInput() == Good, "applied limits survive restart");
        string text = File.ReadAllText(path);
        File.WriteAllText(path, text.Replace("PztMax=100", "PztMax="));
        Check(AutoLockLimits.Load(path) == null, "damaged file = not applied");
        File.WriteAllText(path, Regex.Replace(text, "AppliedAt=.*", ""));
        Check(AutoLockLimits.Load(path) == null, "values without apply mark = not applied");

        bool blocked = false;
        try { _ = new AutoLocker(null!, null!, new AutoLockOptions { GhzPerVolt = 0.328 }, null!, null!, null!); }
        catch (ArgumentNullException) { blocked = true; }
        Check(blocked, "engine cannot be created without applied limits");
        blocked = false;
        try { _ = new DlcLockLaser(new DlcDevice(), null!, _ => Task.FromResult(0.0), new SystemLockClock()); }
        catch (ArgumentNullException) { blocked = true; }
        Check(blocked, "device link cannot be created without applied limits");
    }

    private static SweepTrace Load(string file) {
        SpectrumData d = SpectrumCsv.Load(CalibrationTests.DataFile(file));
        var o = d.X.Zip(d.Y).OrderBy(p => p.First).ToArray();
        return new SweepTrace(o.Select(p => p.First).ToArray(), o.Select(p => p.Second).ToArray());
    }

    private static void RealSpectra() {
        foreach (var (file, center) in new[] { ("PS_D2_line2.csv", 25.1245), ("PS_D2_line3.csv", 25.7815) })
            foreach (double k in new[] { 0.31, 0.328, 0.345 }) {
                PsFitResult r = PsFit.Fit(Load(file), k, out string error);
                Check(r != null && Math.Abs(r.CenterV - center) < 0.01 && r.R2 > 0.98, $"{file} with {k} GHz/V finds F'=5 ({error}{r?.CenterV:F4} V, R² {r?.R2:F3})");
            }
        SweepTrace t = Load("PS_D2_line3.csv");
        var rnd = new Random(1);
        Check(PsFit.Fit(new SweepTrace(t.Volt, t.Volt.Select(_ => rnd.NextDouble()).ToArray()), 0.328, out _) is not { R2: > 0.8 }, "noise is not accepted as a line");
        Check(PsFit.Fit(new SweepTrace(t.Volt.Take(400).ToArray(), t.Ps.Take(400).ToArray()), 0.328, out _) == null, "sweep that misses part of the pattern is rejected");
    }

    private static void History(string dir) {
        var rnd = new Random(2);
        foreach (bool related in new[] { true, false }) {
            var h = new LockHistory(Path.Combine(dir, "h" + related + ".json"));
            Check(h.PredictPzt(22, 1013) == null, "no history, no prediction");
            for (int i = 0; i < 40; i++) {
                double room = 20 + 4 * rnd.NextDouble(), hpa = 1000 + 25 * rnd.NextDouble();
                double v = 60 + (related ? 1.2 * (room - 22) + 0.15 * (hpa - 1013) : 0.02 * i) + 0.05 * rnd.NextDouble();
                h.Add(new LockRecord(DateTime.Now, 20, 94, v, room, hpa, 1, 0));
            }
            var p = new LockHistory(Path.Combine(dir, "h" + related + ".json")).PredictPzt(24, 1020)!.Value;
            Check(p.Learned == related, related ? "learns room temperature/pressure relation" : "keeps last value when nothing can be learned");
            if (related) Check(Math.Abs(p.PztV - 63.47) < 0.3, $"learned start voltage {p.PztV:F2} V");
        }
    }

    // ---------------- 가상 레이저: 온도·전류·PZT에 따라 주파수가 변하고 모드호핑이 있다 ----------------
    private sealed class FastClock : ILockClock {
        private DateTime _now = new(2027, 1, 1, 9, 0, 0);
        public DateTime Now => _now;
        public Task Delay(double s, CancellationToken ct) { _now = _now.AddSeconds(s); return Task.Delay((int)Math.Clamp(s * 40, 1, 400), ct); }
    }

    internal sealed class VirtualLaser {
        private readonly DlcSim.Sim _sim; private readonly double _off, _phase, _mix; public double Shift;
        private readonly Random _r; private readonly ILockClock _clock; private DateTime _at; private double _temp = 20;
        public VirtualLaser(DlcSim.Sim sim, int seed, ILockClock clock) {
            _sim = sim; _clock = clock; _at = clock.Now; _r = new Random(seed); _off = 24 * _r.NextDouble() - 12; _phase = 5 * _r.NextDouble(); _mix = 0.8 * (_r.NextDouble() - 0.5);
            sim.SpectrumOverride = Ps;
        }
        private double D(string n) => double.Parse(_sim.Eval("(param-ref '" + n + ")"), CultureInfo.InvariantCulture);
        public double Ghz(double v) {                                // F'=5 기준
            double set = D(P.DlTcTempSet);                           // 온도는 시험 시계 기준 시정수 8초로 따라간다
            _temp = set + (_temp - set) * Math.Exp(-(_clock.Now - _at).TotalSeconds / 8); _at = _clock.Now;
            double t = _temp - 20, i = D(P.DlCcCurrentSet) - 94.5;
            double cavity = 0.328 * (v - 70) - 0.8 * t - 0.05 * i + _phase + Shift, gain = 0.23 * (v - 70) - 20 * t - i + _off;
            return cavity + 5 * Math.Round((gain - cavity) / 5);
        }
        private double Ps(double v) {
            double f = Ghz(v) * 1000, s = 0.05; double[] amp = { 0.05, 0.07, 0.05, 0.12, 0.16, 0.30 };
            for (int i = 0; i < 6; i++) {
                double u = (f - CalibrationPresets.CsD2.Lines[i].OffsetMHz) / 9;
                s += amp[i] * (Math.Cos(_mix) * u + 0.5 * Math.Sin(_mix)) / (1 + u * u);
            }
            return s;
        }
        public Task<double> Read(CancellationToken ct) => Task.FromResult(AutoLockOptions.CsD2F4F5Ghz + Ghz(Volt()) + 0.03);
        private double Volt() => D(P.LockState) != 5 ? D(P.DlPcVoltageSet)
            : double.Parse(_sim.Eval("(param-ref '" + P.LockLockpointPosition + ")").Trim('(', ')').Split(' ')[0], CultureInfo.InvariantCulture);
    }

    private static async Task DeviceAsync(string dir) {
        int near = 0, hops = 0;
        for (int seed = 0; seed < 6; seed++) {
            using var rig = new DualLaserRig();
            rig.Set(1, P.LockType, "2"); rig.Set(1, P.LockFilterEdgeLevel, "0.05"); rig.Set(1, P.LockLockingDelay, "0"); rig.Set(1, P.LockFilterTop, "#f");
            new Thread(rig.First.Physics) { IsBackground = true }.Start();
            using var dev = new DlcDevice();
            dev.ConnectTcp("127.0.0.1", rig.CommandPort, rig.MonitorPort);
            var clock = new FastClock();
            var laser = new VirtualLaser(rig.First, seed, clock);
            AutoLockLimits limits = AutoLockLimits.TryCreate(Good, await DlcLockLaser.ReadDeviceLimitsAsync(dev), out _)!;
            var link = new DlcLockLaser(dev, limits, laser.Read, clock) { LockAtLineCenter = true };

            if (seed == 0) {
                Check((await link.CheckReadyAsync(default)).Count == 0, "device ready check passes");
                await dev.SetAsync(P.RelockEnabled, true); await dev.SetAsync(P.LockType, 1);
                Check((await link.CheckReadyAsync(default)).Count == 2, "device ReLock ON and wrong lock type block the start");
                await dev.SetAsync(P.RelockEnabled, false); await dev.SetAsync(P.LockType, 2);
                foreach (var (act, name) in new (Func<Task>, string)[] {
                    (() => link.SetTempAsync(22.5, default), "temperature"), (() => link.SetCurrentAsync(98.5, default), "current"),
                    (() => link.SetPztAsync(39, default), "PZT"), (() => link.SweepAsync(41, 3, default), "sweep end"), (() => link.SweepAsync(70, 7, default), "sweep width") }) {
                    int before = rig.Requests.Count(q => q.StartsWith("(param-set!")); bool threw = false;
                    try { await act(); } catch (InvalidOperationException) { threw = true; }
                    Check(threw && rig.Requests.Count(q => q.StartsWith("(param-set!")) == before, "out-of-limit " + name + " is never sent to the device");
                }
                // 현재 값이 한계 밖이면 옮기지 않고 거절
                await dev.SetAsync(P.DlCcCurrentSet, 99.5);
                var refused = new AutoLocker(link, limits, new AutoLockOptions { GhzPerVolt = 0.328 }, new AutoLockLog(dir, clock), new LockHistory(Path.Combine(dir, "x.json")), clock);
                await refused.RunAsync(default);
                Check(refused.Phase == AutoLockPhase.Failed && await dev.RunAsync(c => c.GetDouble(P.DlCcCurrentSet)) == 99.5, "start refused when present current is outside limits");
                await dev.SetAsync(P.DlCcCurrentSet, 94.5);
            }

            int mark = rig.Requests.Count;
            string home = Path.Combine(dir, "s" + seed);
            var auto = new AutoLocker(link, limits, new AutoLockOptions { GhzPerVolt = 0.328 }, new AutoLockLog(home, clock), new LockHistory(Path.Combine(home, "locks.json")), clock);
            var locked = new SemaphoreSlim(0); string last = "";
            auto.Changed += (p, m) => { last = p + ": " + m; if (p == AutoLockPhase.Locked) locked.Release(); };
            using var stop = new CancellationTokenSource();
            Task run = auto.RunAsync(stop.Token);
            async Task Locked(string what) {
                Task<bool> ok = locked.WaitAsync(TimeSpan.FromSeconds(120));
                await Task.WhenAny(ok, run);
                Check(ok.IsCompleted && await ok, $"seed {seed} {what} ({last})");
                double err = laser.Ghz(LockVolt(dev)) * 1000;
                Check(Math.Abs(err) < 5, $"seed {seed} {what}: lock point {err:F1} MHz from F'=5");
            }
            await Locked("first lock");
            await Task.Delay(500);
            // 충격: 락이 풀리고 PZT가 끝까지 밀린 상태
            laser.Shift += 0.2; rig.First.Eval("(exec '" + P.CmdLockOpen + ")"); rig.Set(1, P.DlPcVoltageSet, "99.0"); near++;
            await Locked("relock after a kick");
            await Task.Delay(500);
            laser.Shift += 2.2; rig.First.Eval("(exec '" + P.CmdLockOpen + ")"); hops++;
            await Locked("relock after a mode hop");
            stop.Cancel();
            try { await run; } catch (OperationCanceledException) { }
            Check(await dev.RunAsync(c => c.GetInt(P.LockState)) == (int)LockStateCode.Locked, "stopping keeps the lock");

            var sets = rig.Requests.Skip(mark).Select(q => Regex.Match(q, @"^\(param-set! '(\S+) (\S+)\)")).Where(m => m.Success).Select(m => (Name: m.Groups[1].Value, Raw: m.Groups[2].Value)).ToArray();
            string[] allowed = { P.DlTcTempSet, P.DlCcCurrentSet, P.DlPcVoltageSet, P.ScanEnabled, P.ScanAmplitude, P.ScanOffset, P.LockFilterEdgeLevel };
            Check(sets.All(s => allowed.Contains(s.Name)), "never writes PID, laser or amplifier switches");
            double V(string raw) => double.Parse(raw, CultureInfo.InvariantCulture);
            Check(sets.All(s => s.Name != P.DlTcTempSet || limits.TempC.Has(V(s.Raw))) && sets.All(s => s.Name != P.DlCcCurrentSet || limits.CurrentMa.Has(V(s.Raw)))
                && sets.All(s => s.Name != P.DlPcVoltageSet || limits.PztV.Has(V(s.Raw))) && sets.All(s => s.Name != P.ScanAmplitude || V(s.Raw) <= limits.SweepV.Max), "every value sent is inside the applied limits");
            Check(Directory.GetFiles(home, "fits.csv", SearchOption.AllDirectories).Length == 1, "fit log written");
        }
        Console.WriteLine($"virtual laser: {near} kicks, {hops} hops");
    }

    private static double LockVolt(DlcDevice dev) {
        var p = DecofValue.Tuple(dev.RunAsync(c => c.ParamRef(P.LockLockpointPosition)).GetAwaiter().GetResult());
        DecofValue.TryDouble(p[0], out double v);
        return v;
    }
}
