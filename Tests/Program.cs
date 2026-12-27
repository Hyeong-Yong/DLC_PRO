using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using DLWC_Duo.Core;

// Only ephemeral loopback listeners created here are used. No hardware endpoint input.
internal static class RegressionTests
{
    private static int _checks;
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception("FAIL " + message);
        _checks++;
        Console.WriteLine("PASS " + message);
    }
    private static async Task Reject(Func<Task> action, string message)
    {
        try { await action(); }
        catch { Check(true, message); return; }
        Check(false, message);
    }
    private static TcpListener Listen(Action<TcpClient> serve)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync();
                    _ = Task.Run(() => { using (client) { try { serve(client); } catch { } } });
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        });
        return listener;
    }
    private static void Inject(DlcSim.Sim sim, string name, string value)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var sync = typeof(DlcSim.Sim).GetField("_lk", flags).GetValue(sim);
        var values = (Dictionary<string, string>)typeof(DlcSim.Sim).GetField("_p", flags).GetValue(sim);
        lock (sync) { if (value == null) values.Remove(name); else values[name] = value; }
    }
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Contains("--ui")) { await UiTests.RunAsync(); return 0; }
            AccessPolicyTests.Run();
            if (args.Contains("--access")) return 0;
            CalibrationTests.Run();
            if (args.Contains("--calibration")) return 0;
            await AutoLockTests.RunAsync();
            if (args.Contains("--autolock")) return 0;
            var sim = new DlcSim.Sim();
            new Thread(sim.Physics) { IsBackground = true }.Start();
            using var command = Listen(sim.ServeCommand);
            using var monitor = Listen(sim.ServeMonitor);
            int cp = ((IPEndPoint)command.LocalEndpoint).Port;
            int mp = ((IPEndPoint)monitor.LocalEndpoint).Port;
            M.Run(cp, mp);
            // Fault injection needs stable values; the physics loop would overwrite TC ready.
            sim = new DlcSim.Sim();
            using var faultCommand = Listen(sim.ServeCommand);
            using var faultMonitor = Listen(sim.ServeMonitor);
            cp = ((IPEndPoint)faultCommand.LocalEndpoint).Port;
            mp = ((IPEndPoint)faultMonitor.LocalEndpoint).Port;

            Check(!DecofValue.TryDouble("NaN", out _), "NaN rejected");
            Check(!DecofValue.TryDouble("1e999", out _), "overflow double rejected");
            Check(!DecofValue.TryInt("1.5", out _), "fractional state rejected");
            Check(!DecofValue.TryInt("2147483648", out _), "integer overflow rejected");
            Check(DecofValue.TryInt("3.0", out int n) && n == 3, "integer-valued float accepted");
            CheckTemperatureSettings();
            var malformed = BinaryBlob.Parse(BinaryBlob.Build(new[] { new KeyValuePair<char, byte[]>('x', new byte[3]) }));
            await Reject(() => Task.Run(() => malformed.Floats('x')), "truncated float array rejected");
            using (var client = new DecofClient(new ScriptTransport()))
            using (var device = new DlcDevice())
                await Reject(() => Task.Run(() => device.SetAndReadBack(client, P.DlCcCurrentSet, 1)), "readback failure propagates");

            using var d = new DlcDevice();
            using var safety = new AmpSafety(d, new AmpSafetySettings { WatchdogEnabled = false, RampStepMa = 100, RampIntervalMs = 50 });
            d.ConnectTcp("127.0.0.1", cp, mp);
            await d.SetAsync(P.DlCcEnabled, true);
            await d.SetAsync(P.DlCcCurrentSet, 94.5);
            await safety.AmpOffAsync();
            await d.SetAsync(P.AmpCcCurrentSet, 500.0);
            await Task.Delay(600);
            await Reject(() => safety.SetAmpCurrentAsync(double.NaN), "NaN target rejected");
            await Reject(() => safety.SetAmpCurrentAsync(double.PositiveInfinity), "infinite target rejected");
            await Reject(() => safety.SetAmpCurrentAsync(-1), "negative target rejected");

            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var blocker = d.RunAsync(c => { entered.Set(); if (!release.Wait(5000)) throw new TimeoutException(); return 0; });
                Check(entered.Wait(3000), "worker gate entered");
                var enable = safety.EnableAmpAsync();
                var off = safety.AmpOffAsync();
                release.Set();
                await blocker;
                await off;
                await Reject(() => enable, "OFF cancels queued initial enable");
                Check(!await d.RunAsync(c => c.GetBool(P.AmpCcEnabled)), "no delayed ON after OFF");
            }

            await d.SetAsync(P.AmpCcCurrentSet, 500.0);
            Task offDuringRamp = null;
            await Reject(() => safety.EnableAmpAsync(new SyncProgress(v => { offDuringRamp ??= safety.AmpOffAsync(); })), "OFF cancels initial ramp delay");
            await offDuringRamp;
            Check(!await d.RunAsync(c => c.GetBool(P.AmpCcEnabled)), "amp stays OFF after canceled delay");
            Check(await d.RunAsync(c => c.GetDouble(P.AmpCcCurrentSet)) <= 100, "canceled ramp does not raise setpoint");

            Inject(sim, P.AmpTcReady, null);
            await Reject(() => safety.EnableAmpAsync(), "missing TC ready blocks enable");
            Check(!await d.RunAsync(c => c.GetBool(P.AmpCcEnabled)), "missing readiness leaves amplifier OFF");
            Inject(sim, P.AmpTcReady, "#t");
            await d.SetAsync(P.AmpCcCurrentSet, 300.0);
            await safety.EnableAmpAsync();
            Check(await d.RunAsync(c => c.GetBool(P.AmpCcEnabled)), "valid enable still works");
            Check(await d.RunAsync(c => c.GetDouble(P.AmpCcCurrentSet)) == 300, "valid ramp reaches target");

            await RunTemperatureWatchdogChecks(sim, d, safety);

            long version = d.SessionVersion;
            d.Disconnect();
            d.ConnectTcp("127.0.0.1", cp, mp);
            await Reject(() => d.RunForSessionAsync(version, c => c.ParamSet(P.AmpCcEnabled, true)), "old session work rejected after reconnect");
            Check(!await d.RunAsync(c => c.GetBool(P.AmpCcEnabled)), "old session cannot enable replacement session");
            await d.RefAsync(P.LaserType);
            Inject(sim, P.AmpCcEnabled, null);
            await Reject(() => safety.AllOffAsync(), "TA amplifier OFF failure blocks master OFF");
            Check(await d.RunAsync(c => c.GetBool(P.DlCcEnabled)), "master stays ON when amplifier OFF is unverified");
            Inject(sim, P.AmpCcEnabled, "#f");
            await safety.AllOffAsync();
            Check(!await d.RunAsync(c => c.GetBool(P.DlCcEnabled)), "ALL OFF verifies amp before disabling master");
            Inject(sim, P.LaserType, "\"DLpro\"");
            await d.RefAsync(P.LaserType);
            await d.SetAsync(P.DlCcEnabled, true);
            Inject(sim, P.AmpCcEnabled, null);
            await safety.AllOffAsync();
            Check(!await d.RunAsync(c => c.GetBool(P.DlCcEnabled)), "known non-TA supports master OFF without amplifier parameter");
            typeof(DlcSim.Sim).GetMethod("FillRecorderTime", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(sim, null);
            bool switched = false;
            await Reject(() => RecorderData.FetchAsync(d, (i, total) =>
            {
                if (switched) return;
                switched = true;
                d.Disconnect();
                d.ConnectTcp("127.0.0.1", cp, mp);
            }), "recorder download cannot mix connection sessions");
            Check(switched, "recorder reconnect test reached first chunk");
            Console.WriteLine($"ALL PASS: integration suite + {_checks} regression assertions");
            await UiTests.RunAsync();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    // 증폭기 온도 감시 (2026-11-09 dde5c35 수정 재반영):
    // 동작 중에는 tc:ready를 보지 않고, TEC OFF는 감시 지연, 온도 편차는 온도 이상 지연 뒤에 끈다.
    private static async Task RunTemperatureWatchdogChecks(DlcSim.Sim sim, DlcDevice d, AmpSafety safety)
    {
        Task<bool> AmpOn() => d.RunAsync(c => c.GetBool(P.AmpCcEnabled));
        TaskCompletionSource<string> NextTrip()
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(string r) { safety.Tripped -= Handler; tcs.TrySetResult(r); }
            safety.Tripped += Handler;
            return tcs;
        }
        string anyTrip = null;
        void Any(string r) => anyTrip = r;
        safety.Tripped += Any;
        safety.Settings.WatchdogDelayMs = 300;
        safety.Settings.AmpTempToleranceC = 2.0;
        safety.Settings.AmpTempFaultDelayMs = 1500;
        Check(await AmpOn(), "amplifier ON before temperature watchdog checks");

        // 1) TOPAS 등에서 켠 증폭기: 동작 중 tc:ready가 false여도 끄지 않는다
        Inject(sim, P.AmpTcReady, "#f");
        safety.Settings.WatchdogEnabled = true;
        await Task.Delay(1500);
        Check(anyTrip == null && await AmpOn(), "running amplifier is not shut off by TC ready = false alone");
        await safety.SetAmpCurrentAsync(400);
        Check(await d.RunAsync(c => c.GetDouble(P.AmpCcCurrentSet)) == 400 && await AmpOn(), "ramp on a running amplifier ignores TC ready");

        // 2) 온도 이상 지연보다 짧은 편차는 무시
        Inject(sim, P.AmpTcTempAct, "23.5");   // 설정 20.0 °C → 편차 3.5 °C
        await Task.Delay(500);
        Inject(sim, P.AmpTcTempAct, "20.0");
        await Task.Delay(1800);
        Check(anyTrip == null && await AmpOn(), "temperature excursion shorter than fault delay is ignored");

        // 3) 허용 편차 이내(1.5 °C)는 계속 동작
        Inject(sim, P.AmpTcTempAct, "21.5");
        await Task.Delay(2000);
        Check(anyTrip == null && await AmpOn(), "deviation within tolerance keeps amplifier ON");

        // 4) 램프는 편차 초과 시 즉시 중단하고 증폭기를 끈다
        Inject(sim, P.AmpTcTempAct, "23.5");
        await Reject(() => safety.SetAmpCurrentAsync(500), "ramp stops when amplifier temperature deviation exceeds tolerance");
        Check(!await AmpOn() && await d.RunAsync(c => c.GetDouble(P.AmpCcCurrentSet)) <= 400, "aborted temperature ramp leaves amplifier OFF without raising current");
        Inject(sim, P.AmpTcTempAct, "20.0");
        await d.SetAsync(P.AmpCcEnabled, true);
        await Task.Delay(300);
        anyTrip = null;

        // 5) 편차가 지연 시간 이상 지속되면 끈다
        var tempTrip = NextTrip();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Inject(sim, P.AmpTcTempAct, "23.5");
        string reason = await tempTrip.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Check(sw.ElapsedMilliseconds >= 1400, "temperature trip waits for the temperature fault delay (" + sw.ElapsedMilliseconds + " ms)");
        Check(reason.Contains("온도 편차") && reason.Contains("OFF 확인 완료"), "temperature trip reason reported: " + reason.Replace('\n', ' '));
        Check(!await AmpOn(), "persistent temperature deviation shuts off amplifier");
        Inject(sim, P.AmpTcTempAct, "20.0");

        // 6) TEC OFF는 감시 지연(300 ms) 뒤에 끈다
        await Task.Delay(400);   // 감시가 OFF 상태를 한 번 본 뒤 다시 켠다 (알림은 이상 상황마다 한 번)
        await d.SetAsync(P.AmpCcEnabled, true);
        await Task.Delay(300);
        var tecTrip = NextTrip();
        sw.Restart();
        Inject(sim, P.AmpTcEnabled, "#f");
        reason = await tecTrip.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(reason.Contains("TEC") && sw.ElapsedMilliseconds < 1400, "TEC OFF trips after the watchdog delay (" + sw.ElapsedMilliseconds + " ms)");
        Check(!await AmpOn(), "TEC OFF shuts off amplifier");
        Inject(sim, P.AmpTcEnabled, "#t");

        // 7) 새로 켤 때는 여전히 tc:ready를 확인한다
        await Reject(() => safety.EnableAmpAsync(), "TC ready = false still blocks a new enable");
        Check(!await AmpOn(), "blocked enable leaves amplifier OFF");

        safety.Settings.WatchdogEnabled = false;
        safety.Tripped -= Any;
        Inject(sim, P.AmpTcReady, "#t");
    }

    private static void CheckTemperatureSettings()
    {
        var s = new AmpSafetySettings();
        Check(s.AmpTempToleranceC == 2.0 && s.AmpTempFaultDelayMs == 5000, "temperature watchdog defaults 2.0 °C / 5000 ms");
        s.AmpTempToleranceC = double.NaN; s.AmpTempFaultDelayMs = 10; s.Sanitize();
        Check(s.AmpTempToleranceC == 2.0 && s.AmpTempFaultDelayMs == 100, "invalid temperature settings sanitized");
        s.AmpTempToleranceC = 1e100; s.AmpTempFaultDelayMs = int.MaxValue; s.Sanitize();
        Check(s.AmpTempToleranceC == 20 && s.AmpTempFaultDelayMs == 60000, "oversized temperature settings clamped");
        string old = DLWC_Duo.Models.AppSettings.FolderOverride;
        DLWC_Duo.Models.AppSettings.FolderOverride = Path.Combine(Path.GetTempPath(), "DLWC_Duo-temp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(DLWC_Duo.Models.AppSettings.FolderOverride);
            var a = DLWC_Duo.Models.AppSettings.Load(1);
            Check(a.Safety.AmpTempToleranceC == 2.0 && a.Safety.AmpTempFaultDelayMs == 5000, "settings without temperature keys use defaults");
            a.Safety.AmpTempToleranceC = 1.25; a.Safety.AmpTempFaultDelayMs = 8000; a.Save();
            var b = DLWC_Duo.Models.AppSettings.Load(1);
            Check(b.Safety.AmpTempToleranceC == 1.25 && b.Safety.AmpTempFaultDelayMs == 8000, "temperature watchdog settings saved and loaded");
            Check(DLWC_Duo.Models.AppSettings.Load(2).Safety.AmpTempFaultDelayMs == 5000, "laser2 temperature settings independent");
        }
        finally
        {
            try { Directory.Delete(DLWC_Duo.Models.AppSettings.FolderOverride, true); } catch { }
            DLWC_Duo.Models.AppSettings.FolderOverride = old;
        }
    }

    private sealed class ScriptTransport : ITransport
    {
        private byte[] _data = Encoding.UTF8.GetBytes("> ");
        public bool IsOpen => true;
        public int ReadTimeoutMs { get; set; }
        public int BytesAvailable => _data.Length;
        public string Description => "readback failure test";
        public void Write(string text) => _data = Encoding.UTF8.GetBytes(text.StartsWith("(param-set!") ? "0\n> " : "Error: -3 missing\n> ");
        public int Read(byte[] buffer, int offset, int count)
        {
            if (_data.Length == 0) throw new TimeoutException();
            int n = Math.Min(count, _data.Length);
            Array.Copy(_data, 0, buffer, offset, n);
            _data = _data[n..];
            return n;
        }
        public void Dispose() { }
    }
}
