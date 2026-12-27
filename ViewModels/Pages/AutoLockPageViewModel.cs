using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DLWC_Duo.Core;
using DLWC_Duo.Core.AutoLock;
using DLWC_Duo.Data;
using DLWC_Duo.Models;
using DLWC_Duo.Models.Plot;
using DLWC_Duo.Services;
using DLWC_Duo.ViewModels.Dialogs;

namespace DLWC_Duo.ViewModels.Pages {
    /// <summary>자동 락 이벤트 한 줄.</summary>
    public sealed record AutoLockEvent(DateTime Time, string Name, string Detail) {
        public string TimeText => Time.ToString("MM-dd HH:mm:ss");
    }

    /// <summary>
    /// Auto Lock 페이지 — Cs D2 F=4→F'=5 편광 분광 자동 락.
    /// 한계값 8개를 입력하고 [적용]해야만 시작할 수 있다. 적용한 뒤 값을 고치면 다시 적용할 때까지 시작할 수 없다.
    /// PID 설정과 레이저/증폭기 ON·OFF는 바꾸지 않는다.
    /// </summary>
    public partial class AutoLockPageViewModel : PageViewModel {
        private readonly DialogService _dialogs;
        private readonly LogService _log;
        private readonly WavemeterService _wlm;
        private readonly WavemeterFeed _feed;
        private readonly PlotSeries _trace;
        private AutoLockLimits? _applied;
        private CancellationTokenSource? _stop, _recordStop;
        private Task _run = Task.CompletedTask;

        public AutoLockPageViewModel(DeviceService dev, DialogService dialogs, LogService log, WavemeterService wlm)
            : base(ApplicationPageNames.AutoLock, dev) {
            _dialogs = dialogs;
            _log = log;
            _wlm = wlm;
            _feed = new WavemeterFeed(wlm);
            Plot = new PlotModel { Title = "마지막 스윕 (PS)", XLabel = "피에조 전압 [V]", YLabel = "PS [V]", Overlay = "아직 스윕한 파형이 없습니다." };
            _trace = Plot.AddSeries("PS", PlotColors.Trace1);

            _applied = AutoLockLimits.Load(LimitsPath);
            if (_applied != null) Show(_applied.ToInput());
            LimitsMessage = _applied != null ? "저장된 한계값을 불러왔습니다 (" + _applied.AppliedAt.ToString("yyyy-MM-dd HH:mm") + " 적용)." : "한계값 8개를 모두 입력하고 [적용]을 누르세요.";
            UpdateGate();
        }

        public override string Title => "Auto Lock";
        public override string Subtitle => "Cs D2 F=4→F'=5 편광 분광(PS) 자동 락 · 풀리면 다시 락 · PID는 장비 설정 그대로 사용";

        private string BaseFolder => Path.Combine(AppSettings.Folder, "autolock", "laser" + Dev.Device.LaserId);
        private string LimitsPath => Path.Combine(AppSettings.Folder, Dev.Device.LaserId == 1 ? "autolock-limits.ini" : "autolock-limits-laser" + Dev.Device.LaserId + ".ini");

        // ------------------------------------------------------------------
        // 한계값
        // ------------------------------------------------------------------

        [ObservableProperty] private decimal? _tempMin;
        [ObservableProperty] private decimal? _tempMax;
        [ObservableProperty] private decimal? _currentMin;
        [ObservableProperty] private decimal? _currentMax;
        [ObservableProperty] private decimal? _pztMin;
        [ObservableProperty] private decimal? _pztMax;
        [ObservableProperty] private decimal? _sweepMin;
        [ObservableProperty] private decimal? _sweepMax;
        [ObservableProperty] private string _limitsMessage = "";
        [ObservableProperty] private string _deviceLimitsText = "";

        private LimitInput Input => new LimitInput((double?)TempMin, (double?)TempMax, (double?)CurrentMin, (double?)CurrentMax,
            (double?)PztMin, (double?)PztMax, (double?)SweepMin, (double?)SweepMax);

        /// <summary>화면의 값이 적용된 값과 같을 때만 true. 이 값이 false면 자동 락을 시작할 수 없다.</summary>
        public bool LimitsApplied => _applied != null && Input == _applied.ToInput();

        protected override void OnPropertyChanged(PropertyChangedEventArgs e) {
            base.OnPropertyChanged(e);
            if (e.PropertyName is nameof(TempMin) or nameof(TempMax) or nameof(CurrentMin) or nameof(CurrentMax)
                or nameof(PztMin) or nameof(PztMax) or nameof(SweepMin) or nameof(SweepMax)) UpdateGate();
        }

        private void Show(LimitInput n) {
            TempMin = (decimal?)n.TempMin; TempMax = (decimal?)n.TempMax;
            CurrentMin = (decimal?)n.CurrentMin; CurrentMax = (decimal?)n.CurrentMax;
            PztMin = (decimal?)n.PztMin; PztMax = (decimal?)n.PztMax;
            SweepMin = (decimal?)n.SweepMin; SweepMax = (decimal?)n.SweepMax;
        }

        private void UpdateGate() {
            OnPropertyChanged(nameof(LimitsApplied));
            OnPropertyChanged(nameof(LimitsStateText));
            StartCommand?.NotifyCanExecuteChanged();
        }

        public string LimitsStateText => LimitsApplied ? "적용됨" : "적용 안 됨 — 자동 락을 시작할 수 없습니다";

        [RelayCommand(CanExecute = nameof(IsIdle))]
        private async Task ApplyLimitsAsync() {
            DeviceLimits? device = null;
            if (Dev.IsConnected) {
                try { device = await DlcLockLaser.ReadDeviceLimitsAsync(Dev.Device); }
                catch (Exception ex) { LimitsMessage = "장비 한계를 읽지 못해 적용하지 않았습니다: " + DeviceService.Unwrap(ex).Message; return; }
                DeviceLimitsText = "장비 허용: 온도 " + device.TempC + " °C · 전류 최대 " + device.CurrentClipMa.ToString("0.##", CultureInfo.InvariantCulture) + " mA · PZT " + device.PztV + " V";
            }
            AutoLockLimits? limits = AutoLockLimits.TryCreate(Input, device, out List<string> errors);
            if (limits == null) {
                LimitsMessage = string.Join("\n", errors);
                UpdateGate();
                return;
            }
            _applied = limits;
            try { limits.Save(LimitsPath); LimitsMessage = device != null ? "적용했습니다." : "적용했습니다. 장비 한계와는 시작할 때 비교합니다."; }
            catch (Exception ex) { LimitsMessage = "적용했지만 저장하지 못했습니다: " + ex.Message; }
            _log.Info("[Auto Lock] 한계값 적용: T " + limits.TempC + " °C, I " + limits.CurrentMa + " mA, PZT " + limits.PztV + " V, 스윕 " + limits.SweepV + " V");
            UpdateGate();
        }

        [RelayCommand(CanExecute = nameof(IsIdle))]
        private void ClearLimits() {
            _applied = null;
            AutoLockLimits.Delete(LimitsPath);
            Show(new LimitInput(null, null, null, null, null, null, null, null));
            LimitsMessage = "한계값을 지웠습니다.";
            UpdateGate();
        }

        // ------------------------------------------------------------------
        // 옵션
        // ------------------------------------------------------------------

        /// <summary>PS 신호가 들어오는 스코프 채널 (0 = CH1, 1 = CH2).</summary>
        [ObservableProperty] private int _signalIndex;
        /// <summary>켜면 Edge Level을 선 중심의 신호값으로 바꾼 뒤 락한다.</summary>
        [ObservableProperty] private bool _lockAtLineCenter;
        [ObservableProperty] private bool _currentFirst;
        [ObservableProperty] private decimal? _ghzPerKelvin = -20;

        // ------------------------------------------------------------------
        // 시작 / 정지
        // ------------------------------------------------------------------

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsIdle))]
        [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(ApplyLimitsCommand), nameof(ClearLimitsCommand), nameof(ResetHistoryCommand))]
        private bool _isRunning;
        public bool IsIdle => !IsRunning;
        [ObservableProperty] private string _phaseText = "대기";
        [ObservableProperty] private string _message = "";
        [ObservableProperty] private LedState _led;

        public bool CanStart() => IsIdle && LimitsApplied;

        [RelayCommand(CanExecute = nameof(CanStart))]
        private async Task StartAsync() {
            if (!CanStart() || _applied is not { } limits) return;
            IsRunning = true;                                  // 확인하는 동안 값을 바꾸거나 두 번 누르지 못하게
            bool started = false;
            try {
                string? why = null;
                if (!Dev.IsConnected) why = "DLC pro가 연결되어 있지 않습니다.";
                else if (Dev.Device.LaserId == 2) why = "Laser 2(1470 nm)에서는 쓸 수 없습니다. 852 nm 레이저에서 시작하세요.";
                else if (!_wlm.IsMeasuring) why = "파장계가 측정 중이 아닙니다. Wavemeter 페이지에서 Start를 누르세요.";
                else if (GhzPerKelvin is not { } k || Math.Abs(k) < 0.1m) why = "온도 감도를 입력하세요.";
                if (why == null) {
                    double ghz = await _feed.ReadGhzAsync(CancellationToken.None);
                    double nm = Core.Wlm.WlmUnits.SpeedOfLight / ghz * 1000;
                    if (nm < 840 || nm > 865) why = string.Format(CultureInfo.InvariantCulture, "파장계가 {0:F3} nm를 읽고 있습니다. 852 nm 레이저가 들어오는지 확인하세요.", nm);
                }
                var clock = new SystemLockClock();
                var link = new DlcLockLaser(Dev.Device, limits, _feed.ReadGhzAsync, clock) { LockAtLineCenter = LockAtLineCenter, SignalOnCh2 = SignalIndex == 1 };
                bool amp = false;
                if (why == null) {
                    List<string> problems = await link.CheckReadyAsync(CancellationToken.None);
                    if (problems.Count > 0) why = string.Join("\n", problems);
                    else amp = (await link.GetStateAsync(CancellationToken.None)).AmpOn;
                }
                if (why != null) {
                    Message = why.Split('\n')[0];
                    await _dialogs.AlertAsync("자동 락을 시작할 수 없습니다", why, DialogKind.Warning);
                    return;
                }
                string text = "아래 한계 안에서 온도, 전류, PZT를 자동으로 바꿉니다.\n\n"
                    + "온도  " + limits.TempC + " °C\n전류  " + limits.CurrentMa + " mA\nPZT  " + limits.PztV + " V\n스윕 폭  " + limits.SweepV + " V\n\n"
                    + (LockAtLineCenter ? "Edge Level도 선 중심값으로 바꿉니다. " : "") + "PID는 바꾸지 않습니다."
                    + (amp ? "\n\n증폭기가 켜져 있어 온도와 전류는 바꾸지 않고 PZT만 사용합니다." : "");
                if (!await _dialogs.ConfirmAsync("자동 락 시작", text, DialogKind.Warning, "시작")) return;
                if (!Dev.IsConnected || !LimitsApplied || !ReferenceEquals(limits, _applied)) { Message = "연결이나 한계값이 바뀌어 시작하지 않았습니다."; return; }

                var journal = new AutoLockLog(Path.Combine(BaseFolder, "auto"), clock);
                journal.EventAdded += (t, n, d) => Dispatcher.UIThread.Post(() => AddEvent(t, n, d));
                var auto = new AutoLocker(link, limits, new AutoLockOptions {
                    GhzPerVolt = Dev.Settings.Freq.CoefGHzPerV, GhzPerKelvin = (double)GhzPerKelvin!.Value, CurrentFirst = CurrentFirst,
                }, journal, new LockHistory(HistoryPath), clock, Environment);
                auto.Changed += (p, m) => Dispatcher.UIThread.Post(() => ShowPhase(p, m));
                auto.Fitted += (t, f, bad) => Dispatcher.UIThread.Post(() => ShowFit(t, f, bad));
                _stop = new CancellationTokenSource();
                CancellationToken ct = _stop.Token;
                _run = Task.Run(() => auto.RunAsync(ct));
                started = true;
                _ = FinishAsync(_run);
            }
            catch (Exception ex) {
                Message = DeviceService.Unwrap(ex).Message;
                Dev.ReportError(ex);
            }
            finally { if (!started) IsRunning = false; }
        }

        private async Task FinishAsync(Task run) {
            try { await run; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Dev.ReportError(ex); }
            _stop?.Dispose();
            _stop = null;
            IsRunning = false;
        }

        [RelayCommand(CanExecute = nameof(IsRunning))]
        private void Stop() => Cancel();

        /// <summary>자동 동작만 멈춘다. 걸려 있는 락은 그대로 둔다.</summary>
        public void Cancel() {
            try { _stop?.Cancel(); } catch (ObjectDisposedException) { }
        }

        /// <summary>연결 해제·종료 전에 자동 락과 기록을 멈추고 끝날 때까지 잠시 기다린다.</summary>
        public async Task ShutdownAsync() {
            Cancel();
            _recordStop?.Cancel();
            Task record = ToggleRecordCommand.ExecutionTask ?? Task.CompletedTask;
            await Task.WhenAny(Task.WhenAll(_run, record), Task.Delay(5000));   // 기록 파일을 묶을 시간을 준다
        }

        private void ShowPhase(AutoLockPhase p, string m) {
            PhaseText = p switch {
                AutoLockPhase.Searching => "선 찾는 중", AutoLockPhase.Settling => "안정화 대기", AutoLockPhase.Fitting => "파형 피팅",
                AutoLockPhase.Locked => "락 유지", AutoLockPhase.Relocking => "다시 락하는 중", AutoLockPhase.Failed => "실패로 멈춤", _ => "대기",
            };
            Message = m;
            Led = p switch { AutoLockPhase.Locked => LedState.On, AutoLockPhase.Failed => LedState.Error, AutoLockPhase.Idle => LedState.Off, _ => LedState.Warn };
            if (p == AutoLockPhase.Failed) _log.Error("[Auto Lock] " + m);
            else if (p is AutoLockPhase.Locked or AutoLockPhase.Relocking) _log.Info("[Auto Lock] " + m);
        }

        // ------------------------------------------------------------------
        // 파형 / 이벤트
        // ------------------------------------------------------------------

        public PlotModel Plot { get; }
        public ObservableCollection<AutoLockEvent> Events { get; } = new ObservableCollection<AutoLockEvent>();

        private void ShowFit(SweepTrace t, PsFitResult? f, string? bad) {
            _trace.XD = t.Volt; _trace.YD = t.Ps;
            Plot.Lines.Clear();
            if (f != null) {
                foreach (double v in f.LineCentersV)
                    Plot.Lines.Add(new PlotLine { Value = v, Vertical = true, Color = PlotColors.Background, Dash = PlotDash.Dot });
                Plot.Lines.Add(new PlotLine { Value = f.CenterV, Vertical = true, Color = bad == null ? PlotColors.LockPoint : PlotColors.Candidate, Label = "F'=5" });
            }
            Plot.Overlay = (f == null ? "" : string.Format(CultureInfo.InvariantCulture,
                "중심 {0:F3} V · 선폭 {1:F1} MHz · 중심 신호 {2:F3} V\n위상 {3:F0}° · R² {4:F3}", f.CenterV, f.FwhmMHz, f.PsAtCenter, f.PhaseDeg, f.R2)) + (bad == null ? "" : (f == null ? "" : "\n") + "거절: " + bad);
            Plot.ResetScale();
        }

        private void AddEvent(DateTime t, string name, string detail) {
            Events.Insert(0, new AutoLockEvent(t, name, detail));
            if (Events.Count > 1000) Events.RemoveAt(Events.Count - 1);
        }

        // ------------------------------------------------------------------
        // 기록
        // ------------------------------------------------------------------

        private string HistoryPath => Path.Combine(BaseFolder, "locks.json");
        /// <summary>파장계 내부 온도·기압 센서 (없으면 null).</summary>
        private (double?, double?) Environment() {
            WlmStatus s = _wlm.Status;
            return (s.Temperature is > -20 and < 60 ? s.Temperature : null, s.Pressure is > 500 and < 1200 ? s.Pressure : null);
        }

        /// <summary>락이 이 시간만큼 유지되면 기록을 끝낸다 (테스트에서만 바꾼다).</summary>
        internal double RecordHoldSeconds = 30;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(RecordText))]
        private bool _isRecording;
        [ObservableProperty] private string _recordMemo = "";
        [ObservableProperty] private string _recordStatus = "";
        public string RecordText => IsRecording ? "기록 끝내기" : "락 과정 기록 시작";
        public string RecordFolder => Path.Combine(BaseFolder, "sessions");
        /// <summary>마지막으로 만든 기록 파일 (없으면 빈 문자열).</summary>
        public string LastRecordPath { get; private set; } = "";

        /// <summary>락이 될 때까지 변수와 파형을 기록해 zip 하나로 묶는다. 장비 값은 바꾸지 않으므로 한계값이 없어도 된다.</summary>
        [RelayCommand(AllowConcurrentExecutions = true)]
        private async Task ToggleRecordAsync() {
            if (IsRecording) { _recordStop?.Cancel(); return; }
            if (!Dev.IsConnected) { RecordStatus = "DLC pro가 연결되어 있지 않습니다."; return; }
            IsRecording = true;
            RecordStatus = "설정값을 읽는 중";
            using var stop = _recordStop = new CancellationTokenSource();
            string memo = RecordMemo;
            PropertyChangedEventHandler follow = (_, e) => { if (e.PropertyName == nameof(RecordMemo)) memo = RecordMemo; };
            PropertyChanged += follow;
            try {
                var recorder = new LockSessionRecorder(Dev.Device) {
                    HoldSeconds = RecordHoldSeconds, LatestGhz = () => _feed.Latest, Environment = Environment, AutoLockRunning = () => IsRunning, Memo = () => memo,
                    Info = new Dictionary<string, object?> {
                        ["ghz_per_volt"] = Dev.Settings.Freq.CoefGHzPerV, ["ghz_per_kelvin_guess"] = (double?)GhzPerKelvin,
                        ["ps_channel"] = SignalIndex == 1 ? "ch2" : "ch1", ["limits"] = LimitsApplied ? _applied!.ToInput() : null,
                        ["wavemeter_measuring"] = _wlm.IsMeasuring,
                    },
                };
                recorder.Progress += m => Dispatcher.UIThread.Post(() => { if (IsRecording) RecordStatus = m; });
                LockSessionResult r = await Task.Run(() => recorder.RunAsync(RecordFolder, stop.Token));
                IsRecording = false;                           // 늦게 도착한 진행 문구가 결과를 덮지 않게 먼저 바꾼다
                LastRecordPath = r.ZipPath;
                string what = r.Outcome switch { "locked" => "락 성공까지 기록했습니다", "stopped" => "직접 끝냈습니다 (락 전)", "disconnected" => "연결이 끊겨 끝났습니다",
                    "timeout" => "3시간이 지나 끝났습니다", _ => "오류로 끝났습니다: " + r.Error };
                RecordStatus = what + " · " + (int)r.Seconds + "초 · 파형 " + r.Traces + "개 · 락 시도 " + r.LockAttempts + "회\n" + Path.GetFileName(r.ZipPath);
                _log.Info("[Auto Lock] 락 과정 기록 저장: " + r.ZipPath);
            }
            catch (Exception ex) { RecordStatus = "기록을 저장하지 못했습니다: " + ex.Message; Dev.ReportError(ex); }
            finally { PropertyChanged -= follow; _recordStop = null; IsRecording = false; }
        }

        [RelayCommand]
        private void OpenRecordFolder() {
            try {
                Directory.CreateDirectory(RecordFolder);
                Process.Start(new ProcessStartInfo { FileName = RecordFolder, UseShellExecute = true });
            }
            catch (Exception ex) { Dev.ReportError(ex); }
        }

        [RelayCommand(CanExecute = nameof(IsIdle))]
        private async Task ResetHistoryAsync() {
            if (!await _dialogs.ConfirmAsync("기준 다시 잡기", "저장된 성공 기록과 기울기 기준을 비웁니다. 광학계를 다시 정렬했거나 신호 부호·크기를 바꿨을 때 사용하세요.\n이전 기록 파일은 .bak으로 남습니다.")) return;
            new LockHistory(HistoryPath).Reset();
            Message = "다음 락 성공을 새 기준으로 사용합니다.";
        }

        protected override void OnTick() {
            if (IsRunning && !Dev.IsConnected) Cancel();
        }
    }
}
