using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DLWC_Duo.Core.AutoLock {
    /// <summary>기록이 끝난 결과. ZipPath 파일 하나에 모든 데이터가 들어 있다.</summary>
    public sealed record LockSessionResult(string Outcome, string ZipPath, double Seconds, int Traces, int LockAttempts, string? Error);

    /// <summary>
    /// 락 과정 기록: 시작하면 락이 걸려 <see cref="HoldSeconds"/> 동안 유지될 때까지 변수와 파형을 저장하고 zip 하나로 묶는다.
    /// 읽기 전용이다 (장비에 아무것도 쓰지 않는다). 실패한 시도도 그대로 남긴다.
    /// </summary>
    public sealed class LockSessionRecorder {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>zip의 readme.txt. 열 이름을 바꾸면 여기도 고친다.</summary>
        private const string Readme = """
            DLWC Duo lock session (format 1)
            session.json      outcome (locked/stopped/disconnected/timeout/error), target, applied limits, memo
            params_start.csv  all laser/scan/scope/lock/PID settings at start (raw DeCoF values); params_end.csv at the end
            changes.csv       settings that changed while recording (time = when noticed, up to a few seconds late)
            state.csv         every ~0.5 s. *_set = setpoint, *_act = measured. wavemeter_ghz = vacuum, empty if no value within 2 s
            events.csv        lock state changes (0 Idle 1 Scanning 2 Selecting 3 Selected 4 Locking 5 Locked 6 OnHold 9 Relocking), lock point
            trace_index.csv   one row per trace: conditions when it was read. kind = scan / locked / background (spectrum just before lock)
            traces.csv        trace_id, x (piezo V in XY mode), ch1, ch2
            t_s               seconds since start, common to all files
            """;

        private readonly DlcDevice _dev;
        private readonly long _session;
        private readonly Stopwatch _time = new Stopwatch();
        private readonly Dictionary<string, string> _params = new Dictionary<string, string>();
        private StreamWriter _state = null!, _events = null!, _changes = null!, _index = null!, _traces = null!;
        private int _traceCount, _attempts, _next;

        public LockSessionRecorder(DlcDevice dev) { _dev = dev; _session = dev.SessionVersion; }

        /// <summary>락이 이 시간 동안 유지되면 성공으로 보고 끝낸다.</summary>
        public double HoldSeconds { get; init; } = 30;
        public double MaxHours { get; init; } = 3;
        public Func<double?> LatestGhz { get; init; } = () => null;
        public Func<(double? RoomC, double? Hpa)> Environment { get; init; } = () => (null, null);
        public Func<bool> AutoLockRunning { get; init; } = () => false;
        /// <summary>프로그램이 읽을 수 없는 조건 (레이저 세기, 셀 온도 등). 끝날 때의 내용을 저장한다.</summary>
        public Func<string> Memo { get; init; } = () => "";
        /// <summary>session.json에 함께 넣을 앱 설정 (한계값, 튜닝 계수 등).</summary>
        public IReadOnlyDictionary<string, object?> Info { get; init; } = new Dictionary<string, object?>();
        /// <summary>진행 상황 (백그라운드 스레드).</summary>
        public event Action<string>? Progress;

        /// <summary>기록할 설정 이름. 일련번호·주소와 큰 바이너리, 계속 변하는 측정값은 뺀다.</summary>
        public static IReadOnlyList<string> SettingNames { get; } = BuildNames();

        private static List<string> BuildNames() {
            string[] groups = { "laser1:dl:", "laser1:amp:", "laser1:scan:", "laser1:scope:", "laser1:power-stabilization:", "laser1:pd-ext:" };
            string[] skip = { P.ScopeData, P.LockCandidates, P.LockBackgroundTrace, P.LockState, P.LockStateTxt, P.PsValueAct, P.PdExtPhotodiode,
                P.PdExtPower, P.AmpSeedPower, P.AmpOutputPower, P.LockinAutoLirProgress };
            var fields = typeof(P).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && !f.Name.StartsWith("Cmd"))
                .Select(f => (string)f.GetRawConstantValue()!);
            var names = fields.Where(n => groups.Any(n.StartsWith) && !n.EndsWith("-act") && !n.EndsWith("serial-number") && !skip.Contains(n)).ToList();
            string[] pid = { P.PidEnabled, P.PidGainAll, P.PidGainP, P.PidGainI, P.PidGainD, P.PidICutoff, P.PidICutoffEnabled, P.PidSign, P.PidSlope,
                P.PidOutputChannel, P.PidOutLimitEnabled, P.PidOutLimitMax, P.PidHold };
            for (int k = 1; k <= 2; k++) names.AddRange(pid.Select(s => P.Pid(k, s)));
            return names.Distinct().ToList();
        }

        private sealed record Sample(double TSet, double TAct, double ISet, double IAct, double VSet, double VAct, bool Scan, double Hz, double Amp,
                                     double Offset, double Edge, double Setpoint, int Lock, bool? AmpOn, double? Seed, double? Power, bool Interlock);

        private Task<T> Run<T>(Func<DecofClient, T> f) => _dev.RunForSessionAsync(_session, f);

        /// <summary>장비에 없는 항목은 null. 통신 오류는 그대로 던진다.</summary>
        private static string? Raw(DecofClient c, string name) {
            try { return c.ParamRef(name); }
            catch (DecofException ex) when (ex.Code != 0) { return null; }
        }
        private static double? Num(DecofClient c, string name) => DecofValue.TryDouble(Raw(c, name) ?? "", out double v) ? v : null;

        private static string S(double? v) => v is { } x && double.IsFinite(x) ? x.ToString("G10", Inv) : "";
        private static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        private static string B(bool? b) => b == null ? "" : b.Value ? "1" : "0";
        private string Now => S(Math.Round(_time.Elapsed.TotalSeconds, 3)) + "," + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff", Inv);
        private void Event(string name, string detail = "") => _events.WriteLine($"{Now},{name},{Q(detail)}");

        /// <summary>folder 아래에 lock_날짜_시각.zip을 만든다. 취소하면 그때까지의 데이터를 묶어 "stopped"로 돌려준다.</summary>
        public async Task<LockSessionResult> RunAsync(string folder, CancellationToken ct) {
            DateTime start = DateTime.Now;
            string name = "lock_" + start.ToString("yyyyMMdd_HHmmss", Inv), dir = Path.Combine(folder, name);
            for (int k = 2; Directory.Exists(dir) || File.Exists(dir + ".zip"); k++) dir = Path.Combine(folder, name + "_" + k);
            Directory.CreateDirectory(dir);
            StreamWriter Open(string file, string header) {
                var w = new StreamWriter(Path.Combine(dir, file), false, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                w.WriteLine(header);
                return w;
            }
            string outcome = "stopped"; string? error = null; double? endGhz = null;
            _time.Start();
            try {
                File.WriteAllText(Path.Combine(dir, "readme.txt"), Readme);
                _state = Open("state.csv", "t_s,time,temp_set_c,temp_act_c,current_set_ma,current_act_ma,pzt_set_v,pzt_act_v,scan_on,scan_hz,scan_pp_v,scan_offset_v,"
                    + "edge_level_v,setpoint_v,lock_state,wavemeter_ghz,room_c,pressure_hpa,amp_on,seed_mw,output_mw,interlock_open,auto_lock_on");
                _events = Open("events.csv", "t_s,time,event,detail");
                _changes = Open("changes.csv", "t_s,time,param,old,new");
                _index = Open("trace_index.csv", "trace_id,t_s,time,kind,points,temp_act_c,current_set_ma,pzt_set_v,scan_pp_v,scan_offset_v,lock_state,wavemeter_ghz");
                _traces = Open("traces.csv", "trace_id,x,ch1,ch2");
                await SnapshotAsync(Path.Combine(dir, "params_start.csv"));
                Event("record_start");
                outcome = await LoopAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { outcome = "stopped"; }
            catch (Exception ex) {
                outcome = !_dev.IsConnected || _dev.SessionVersion != _session ? "disconnected" : "error";
                error = ex.Message;
            }
            endGhz = LatestGhz();
            if (outcome != "disconnected") {
                try { await SnapshotAsync(Path.Combine(dir, "params_end.csv")); }
                catch (Exception ex) { error ??= ex.Message; }
            }
            double seconds = _time.Elapsed.TotalSeconds;
            try { if (_events != null) Event("record_end", outcome + (error == null ? "" : ": " + error)); } catch (IOException ex) { error ??= ex.Message; }
            foreach (StreamWriter? w in new StreamWriter?[] { _state, _events, _changes, _index, _traces }) { try { w?.Dispose(); } catch (IOException ex) { error ??= ex.Message; } }

            var meta = new Dictionary<string, object?> {
                ["format"] = 1, ["start"] = start.ToString("O", Inv), ["seconds"] = Math.Round(seconds, 1), ["outcome"] = outcome, ["error"] = error,
                ["laser"] = _dev.LaserId, ["hold_seconds"] = HoldSeconds, ["lock_attempts"] = _attempts, ["traces"] = _traceCount,
                ["target_ghz"] = AutoLockOptions.CsD2F4F5Ghz, ["end_wavemeter_ghz"] = endGhz,
                ["end_offset_mhz"] = endGhz is { } g ? Math.Round((g - AutoLockOptions.CsD2F4F5Ghz) * 1e3, 1) : null, ["memo"] = Memo(),
            };
            foreach (var (k, v) in Info) meta[k] = v;
            File.WriteAllText(Path.Combine(dir, "session.json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions {
                WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            string zip = dir + ".zip";
            ZipFile.CreateFromDirectory(dir, zip, CompressionLevel.Optimal, false);
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }   // zip이 완성된 뒤에만 지운다
            return new LockSessionResult(outcome, zip, seconds, _traceCount, _attempts, error);
        }

        private async Task<string> LoopAsync(CancellationToken ct) {
            int last = -1;
            bool seenUnlocked = false;
            double lockedAt = double.NaN, traceAt = -100, savedAt = -100, progressAt = -100;
            Sample? saved = null;
            while (true) {
                double t0 = _time.Elapsed.TotalSeconds;
                ct.ThrowIfCancellationRequested();
                Sample s = await Run(Read);
                double? ghz = LatestGhz();
                var (room, hpa) = Environment();
                _state.WriteLine(string.Join(",", Now, S(s.TSet), S(s.TAct), S(s.ISet), S(s.IAct), S(s.VSet), S(s.VAct), B(s.Scan), S(s.Hz), S(s.Amp), S(s.Offset),
                    S(s.Edge), S(s.Setpoint), s.Lock, S(ghz), S(room), S(hpa), B(s.AmpOn), S(s.Seed), S(s.Power), B(s.Interlock), B(AutoLockRunning())));

                const int locking = (int)LockStateCode.Locking, locked = (int)LockStateCode.Locked;
                if (s.Lock != last) {
                    Event("lock_state", last + " -> " + s.Lock);
                    if (s.Lock is locking or locked && last is not (locking or locked) && last >= 0) {
                        _attempts++;
                        var (pos, type) = await Run(c => (Raw(c, P.LockLockpointPosition), Raw(c, P.LockLockpointType)));
                        Event("lock_point", pos + " " + type);
                        await TraceAsync(P.LockBackgroundTrace, "background", s, ghz);   // 락 직전 스펙트럼
                    }
                    if (last == locked) Event("lock_lost", "held " + S(Math.Round(_time.Elapsed.TotalSeconds - lockedAt, 1)) + " s");
                    lockedAt = s.Lock == locked ? _time.Elapsed.TotalSeconds : double.NaN;
                    last = s.Lock;
                }
                if (s.Lock != locked) seenUnlocked = true;

                // 파형: 2초마다 읽되, 조건이 그대로면 10초에 한 번만 저장한다
                double now = _time.Elapsed.TotalSeconds;
                bool moved = saved == null || s.Lock != saved.Lock || s.VSet != saved.VSet || s.ISet != saved.ISet || s.TSet != saved.TSet
                    || Math.Abs(s.TAct - saved.TAct) > 0.002 || s.Amp != saved.Amp || s.Offset != saved.Offset || s.Hz != saved.Hz;
                if ((s.Scan || s.Lock == locked) && now - traceAt >= 2 && (moved || now - savedAt >= 10)) {
                    traceAt = now;
                    if (await TraceAsync(P.ScopeData, s.Lock == locked ? "locked" : "scan", s, ghz)) { saved = s; savedAt = now; }
                }
                await CheckChangesAsync();

                now = _time.Elapsed.TotalSeconds;
                if (now - progressAt >= 1) {
                    progressAt = now;
                    string text = TimeSpan.FromSeconds(now).ToString(@"h\:mm\:ss") + " · 파형 " + _traceCount + "개 · 락 시도 " + _attempts + "회";
                    Progress?.Invoke(!seenUnlocked ? "이미 락되어 있습니다. 락을 푼 뒤 처음부터 락해 주세요. " + text
                        : s.Lock == locked ? "락 확인 중 (" + (int)(now - lockedAt) + "/" + HoldSeconds.ToString("0", Inv) + "초) · " + text : "기록 중 " + text);
                }
                if (seenUnlocked && s.Lock == locked && now - lockedAt >= HoldSeconds) return "locked";
                if (now > MaxHours * 3600) return "timeout";
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.05, 0.5 - (now - t0))), ct);
            }
        }

        private static Sample Read(DecofClient c) => new Sample(c.GetDouble(P.DlTcTempSet), c.GetDouble(P.DlTcTempAct), c.GetDouble(P.DlCcCurrentSet),
            c.GetDouble(P.DlCcCurrentAct), c.GetDouble(P.DlPcVoltageSet), c.GetDouble(P.DlPcVoltageAct), c.GetBool(P.ScanEnabled), c.GetDouble(P.ScanFrequency),
            c.GetDouble(P.ScanAmplitude), c.GetDouble(P.ScanOffset), c.GetDouble(P.LockFilterEdgeLevel), c.GetDouble(P.LockSetpoint), c.GetInt(P.LockState),
            Raw(c, P.AmpCcEnabled) is { } a && DecofValue.TryBool(a, out bool on) ? on : null, Num(c, P.AmpSeedPower), Num(c, P.AmpOutputPower), c.GetBool(P.InterlockOpen));

        private async Task<bool> TraceAsync(string source, string kind, Sample s, double? ghz) {
            float[]? x, y, z;
            try {
                BinaryBlob b = await Run(c => BinaryBlob.Parse(c.GetBinary(source)));
                x = b.Floats('x'); y = b.Floats('y'); z = b.Floats('Y');
            }
            catch (DecofException ex) when (_dev.IsConnected) { Event("trace_error", kind + ": " + ex.Message); return false; }
            if (x == null || (y == null && z == null) || x.Length == 0) return false;
            int id = ++_traceCount, n = Math.Min(x.Length, Math.Min(y?.Length ?? int.MaxValue, z?.Length ?? int.MaxValue));
            var sb = new StringBuilder(n * 24);
            for (int i = 0; i < n; i++)
                sb.Append(id).Append(',').Append(x[i].ToString("G7", Inv)).Append(',').Append(y?[i].ToString("G6", Inv)).Append(',').Append(z?[i].ToString("G6", Inv)).Append('\n');
            _traces.Write(sb.ToString());
            _index.WriteLine(string.Join(",", id, Now, kind, n, S(s.TAct), S(s.ISet), S(s.VSet), S(s.Amp), S(s.Offset), s.Lock, S(ghz)));
            return true;
        }

        private async Task SnapshotAsync(string path) {
            var rows = new List<string> { "param,value" };
            foreach (string[] part in SettingNames.Chunk(15)) {                 // 나눠 읽어 다른 화면의 통신을 막지 않는다
                string?[] v = await Run(c => part.Select(n => Raw(c, n)).ToArray());
                for (int i = 0; i < part.Length; i++) {
                    if (v[i] == null) continue;
                    _params[part[i]] = v[i]!;
                    rows.Add(part[i] + "," + Q(v[i]));
                }
            }
            File.WriteAllLines(path, rows);
        }

        /// <summary>설정을 12개씩 돌아가며 다시 읽어 바뀐 것을 남긴다.</summary>
        private async Task CheckChangesAsync() {
            string[] names = _params.Keys.ToArray();
            if (names.Length == 0) return;
            string[] part = Enumerable.Range(0, Math.Min(12, names.Length)).Select(i => names[(_next + i) % names.Length]).ToArray();
            _next = (_next + part.Length) % names.Length;
            string?[] v = await Run(c => part.Select(n => Raw(c, n)).ToArray());
            for (int i = 0; i < part.Length; i++) {
                if (v[i] is not { } now || now == _params[part[i]]) continue;
                _changes.WriteLine($"{Now},{part[i]},{Q(_params[part[i]])},{Q(now)}");
                _params[part[i]] = now;
            }
        }
    }
}
