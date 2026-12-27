using System.Globalization;
using DLWC_Duo.Core;
using DLWC_Duo.Core.AutoLock;
using DLWC_Duo.Core.Wlm;
using DLWC_Duo.Models;
using DLWC_Duo.Services;
using DLWC_Duo.ViewModels;
using DLWC_Duo.ViewModels.Dialogs;
using DLWC_Duo.ViewModels.Pages;

// Auto Lock 페이지: 한계값을 적용하기 전에는 시작할 수 없고, 적용한 뒤에는 가상 장비 + 파장계 시뮬레이터로 실제로 락한다.
internal static class AutoLockUiTests
{
    private static int _count;
    private static void Check(bool value, string message) {
        if (!value) throw new Exception("FAIL AUTOLOCK-UI " + message);
        _count++; Console.WriteLine("PASS AUTOLOCK-UI " + message);
    }
    private static async Task<bool> WaitFor(Func<bool> condition, int timeout = 8000) {
        var until = DateTime.UtcNow.AddMilliseconds(timeout);
        while (!condition()) { if (DateTime.UtcNow > until) return false; await Task.Delay(30); }
        return true;
    }
    private static async Task<string> Answer(MainViewModel main, bool confirm = true) {
        if (!await WaitFor(() => main.IsDialogOpen)) return "";
        var d = (ConfirmDialogViewModel)main.Dialog;
        string text = d.Message;
        if (confirm) await d.ConfirmCommand.ExecuteAsync(null); else d.CancelCommand.Execute(null);
        return text;
    }

    private static Dictionary<string, string> ReadZip(string path) {
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(e => e.FullName, e => { using var r = new StreamReader(e.Open()); return r.ReadToEnd(); });
    }
    private static string[][] Rows(string csv) => csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.Split(',')).ToArray();

    public static async Task RunOnUi(MainViewModel main, DeviceService dev, WavemeterService wlm, Func<string, Task> capture) {
        using var rig = new DualLaserRig();
        rig.Set(1, P.LockType, "2"); rig.Set(1, P.LockFilterEdgeLevel, "0.05"); rig.Set(1, P.LockLockingDelay, "0"); rig.Set(1, P.LockFilterTop, "#f"); rig.Set(1, P.AmpCcEnabled, "#f");
        new Thread(rig.First.Physics) { IsBackground = true }.Start();
        dev.Settings.CmdPort = rig.CommandPort; dev.Settings.MonPort = rig.MonitorPort; dev.Settings.Freq.CoefGHzPerV = 0.328;
        main.IsUsb = false; main.Host = "127.0.0.1";
        await main.ToggleConnectCommand.ExecuteAsync(null);
        Check(main.IsConnected, "connected to virtual controller");
        ((HardwarePageViewModel)main.CurrentPage).Lasers[0].OpenCommand.Execute(null);
        main.GoToAutoLockCommand.Execute(null);
        var page = (AutoLockPageViewModel)main.CurrentPage;
        Check(main.AutoLockPageIsActive, "auto lock page opens");

        // ---- 한계값을 적용하지 않으면 시작할 수 없다 ----
        Check(page.TempMin == null && page.SweepMax == null && !page.LimitsApplied && !page.StartCommand.CanExecute(null), "blank limits: start disabled");
        await capture("autolock-blank.png");
        int writes = rig.Requests.Count(q => q.StartsWith("(param-set!") || q.StartsWith("(exec"));
        await page.StartCommand.ExecuteAsync(null);
        Check(!page.IsRunning && !main.IsDialogOpen, "calling start directly does nothing without applied limits");
        page.TempMin = 18; page.TempMax = 22; page.CurrentMin = 91; page.CurrentMax = 98; page.PztMin = 40; page.PztMax = 100; page.SweepMin = 1;
        await page.ApplyLimitsCommand.ExecuteAsync(null);
        Check(!page.LimitsApplied && !page.StartCommand.CanExecute(null), "seven of eight values: not applied");
        page.SweepMax = 6;
        Check(!page.LimitsApplied && !page.StartCommand.CanExecute(null), "eight values typed but not applied: start disabled");
        page.CurrentMax = 5000;
        await page.ApplyLimitsCommand.ExecuteAsync(null);
        Check(!page.LimitsApplied && page.LimitsMessage.Contains("Maximum Current"), "limit above the device limit refused");
        page.CurrentMax = 98;
        await page.ApplyLimitsCommand.ExecuteAsync(null);
        Check(page.LimitsApplied && page.StartCommand.CanExecute(null), "applied limits enable start");
        page.PztMax = 110;
        Check(!page.LimitsApplied && !page.StartCommand.CanExecute(null), "editing an applied limit disables start again");
        page.PztMax = 100;
        Check(page.LimitsApplied, "restored value matches the applied one");

        // ---- 시작 조건 ----
        await wlm.DisconnectAsync();
        Task start = page.StartCommand.ExecuteAsync(null);
        Check((await Answer(main)).Contains("파장계"), "start refused without wavemeter"); await start;
        Check(!page.IsRunning && rig.Requests.Count(q => q.StartsWith("(param-set!") || q.StartsWith("(exec")) == writes, "nothing written to the laser before start");

        // ---- 파장계 시뮬레이터를 가상 레이저에 연결 ----
        var clock = new SystemLockClock();
        var laser = new AutoLockTests.VirtualLaser(rig.First, 5, clock);
        WlmSimulatedBackend sim = null;
        wlm.BackendFactory = () => sim = new WlmSimulatedBackend();
        await wlm.ConnectAsync(); await wlm.StartMeasurementAsync();
        using var stop = new CancellationTokenSource();
        Task couple = Task.Run(async () => {
            while (!stop.IsCancellationRequested) { sim.BaseWavelength = WlmUnits.SpeedOfLight / await laser.Read(default) * 1000; await Task.Delay(5); }
        });
        Check(await WaitFor(() => wlm.IsMeasuring && wlm.LastVacuumNm > 800), "wavemeter simulator follows the virtual laser");
        page.LockAtLineCenter = true;
        start = page.StartCommand.ExecuteAsync(null);
        Check((await Answer(main, false)).Contains("PID는 바꾸지 않습니다"), "confirmation lists limits"); await start;
        Check(!page.IsRunning, "cancelling the confirmation does not start");

        // 락 과정 기록을 켜 둔 채 락한다 → 락이 유지되면 기록이 스스로 끝난다
        page.RecordHoldSeconds = 3; page.RecordMemo = "세기 1 mW, \"셀\" 25 °C";
        Task session = page.ToggleRecordCommand.ExecuteAsync(null);
        Check(await WaitFor(() => page.RecordStatus.StartsWith("기록 중")) && page.IsRecording, "session recording runs");
        await dev.Device.SetAsync(P.Pid(1, P.PidGainP), 0.7);
        start = page.StartCommand.ExecuteAsync(null);
        await Answer(main); await start;
        Check(page.IsRunning && !page.ApplyLimitsCommand.CanExecute(null), "running: limits cannot be changed");
        Check(await WaitFor(() => page.PhaseText == "락 유지" || !page.IsRunning, 180000) && page.IsRunning, "locks through the page: " + page.Message);
        var pos = DecofValue.Tuple(await dev.Device.RunAsync(c => c.ParamRef(P.LockLockpointPosition)));
        double err = laser.Ghz(double.Parse(pos[0], CultureInfo.InvariantCulture)) * 1000;
        Check(Math.Abs(err) < 5, $"lock point {err:F1} MHz from F'=5");
        Check(page.Plot.HasData && page.Events.Any(e => e.Name == "lock_ok"), "trace and events shown");
        await capture("autolock-locked.png");
        page.StopCommand.Execute(null);
        Check(await WaitFor(() => !page.IsRunning) && await dev.Device.RunAsync(c => c.GetInt(P.LockState)) == (int)LockStateCode.Locked, "stop keeps the lock");

        // ---- 락 과정 기록: 파일 하나만으로 분석할 수 있어야 한다 ----
        Check(await WaitFor(() => !page.IsRecording, 20000), "recording ends by itself after the lock holds"); await session;
        var file = ReadZip(page.LastRecordPath);
        using (var meta = System.Text.Json.JsonDocument.Parse(file["session.json"])) {
            var m = meta.RootElement;
            Check(m.GetProperty("outcome").GetString() == "locked" && m.GetProperty("lock_attempts").GetInt32() >= 1 && Math.Abs(m.GetProperty("end_offset_mhz").GetDouble()) < 200, "session result saved");
            Check(m.GetProperty("memo").GetString() == page.RecordMemo && m.GetProperty("limits").GetProperty("PztMax").GetDouble() == 100, "memo and applied limits saved");
        }
        Check(file["params_start.csv"].Contains(P.Pid(1, P.PidGainI)) && file["params_end.csv"].Contains(P.LockType) && !file["params_start.csv"].Contains("serial"), "settings saved without serial numbers");
        Check(Rows(file["changes.csv"]).Any(r => r[2] == P.Pid(1, P.PidGainP) && r[4].Contains("0.7")), "a setting changed by hand is noticed");
        var state = Rows(file["state.csv"]);
        Check(state.Length > 30 && state.Count(r => r[15] != "") > state.Length * 0.9 && state.Any(r => r[14] == "5"), $"state log: {state.Length} rows with wavemeter");
        var index = Rows(file["trace_index.csv"]);
        string back = index.Last(r => r[3] == "background" || r[3] == "scan")[0];
        var points = Rows(file["traces.csv"]).Where(r => r[0] == back).Select(r => (X: double.Parse(r[1], CultureInfo.InvariantCulture), Y: double.Parse(r[2], CultureInfo.InvariantCulture))).OrderBy(q => q.X).ToArray();
        PsFitResult fit = PsFit.Fit(new SweepTrace(points.Select(q => q.X).ToArray(), points.Select(q => q.Y).ToArray()), 0.328, out string fitError);
        Check(fit != null && Math.Abs(laser.Ghz(fit.CenterV)) * 1000 < 5, "recorded trace can be fitted again from the file " + fitError);

        page.RecordHoldSeconds = 1;
        writes = rig.Requests.Count(q => q.StartsWith("(param-set!") || q.StartsWith("(exec"));
        session = page.ToggleRecordCommand.ExecuteAsync(null);
        await Task.Delay(4000);
        Check(page.IsRecording && page.RecordStatus.Contains("이미 락되어"), "already locked: waits for a new lock instead of ending");
        _ = page.ToggleRecordCommand.ExecuteAsync(null); await session;
        Check(rig.Requests.Count(q => q.StartsWith("(param-set!") || q.StartsWith("(exec")) == writes, "recording writes nothing to the device");
        Check(ReadZip(page.LastRecordPath)["session.json"].Contains("\"stopped\"") && page.RecordStatus.Contains("직접 끝냈습니다"), "stopping by hand still saves the file");

        // ---- 동작 중 연결 해제 ----
        start = page.StartCommand.ExecuteAsync(null); await Answer(main); await start;
        Check(page.IsRunning, "restarts on an existing lock");
        session = page.ToggleRecordCommand.ExecuteAsync(null); await Task.Delay(1500);
        Task off = main.ToggleConnectCommand.ExecuteAsync(null); await Answer(main); await off;
        Check(await WaitFor(() => !page.IsRunning) && !main.IsConnected, "disconnect stops automatic locking");
        await session;
        Check(!page.IsRecording && ReadZip(page.LastRecordPath).ContainsKey("state.csv"), "disconnect keeps the recorded data");
        page.ClearLimitsCommand.Execute(null);
        Check(!page.LimitsApplied && AutoLockLimits.Load(Path.Combine(AppSettings.Folder, "autolock-limits.ini")) == null, "clearing removes the applied limits");
        stop.Cancel(); await couple; await wlm.DisconnectAsync(); wlm.BackendFactory = null;
        Console.WriteLine($"AUTOLOCK-UI PASS: {_count} assertions");
    }
}
