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

        // ---- 수동 기록 ----
        writes = rig.Requests.Count(q => q.StartsWith("(param-set!") || q.StartsWith("(exec"));
        Task record = page.ToggleRecordCommand.ExecuteAsync(null);
        await Task.Delay(1500);
        Check(page.IsRecording, "manual recording runs"); _ = page.ToggleRecordCommand.ExecuteAsync(null); await record;
        Check(rig.Requests.Count(q => q.StartsWith("(param-set!") || q.StartsWith("(exec")) == writes
            && Directory.GetFiles(Path.Combine(AppSettings.Folder, "autolock"), "timeline.csv", SearchOption.AllDirectories).Any(f => f.Contains("manual")), "manual recording is read-only and saved");

        // ---- 동작 중 연결 해제 ----
        start = page.StartCommand.ExecuteAsync(null); await Answer(main); await start;
        Check(page.IsRunning, "restarts on an existing lock");
        Task off = main.ToggleConnectCommand.ExecuteAsync(null); await Answer(main); await off;
        Check(await WaitFor(() => !page.IsRunning) && !main.IsConnected, "disconnect stops automatic locking");
        page.ClearLimitsCommand.Execute(null);
        Check(!page.LimitsApplied && AutoLockLimits.Load(Path.Combine(AppSettings.Folder, "autolock-limits.ini")) == null, "clearing removes the applied limits");
        stop.Cancel(); await couple; await wlm.DisconnectAsync(); wlm.BackendFactory = null;
        Console.WriteLine($"AUTOLOCK-UI PASS: {_count} assertions");
    }
}
