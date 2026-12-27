using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace DLWC_Duo.Core.AutoLock {
    /// <summary>
    /// 자동/수동 락 기록 (학습·분석용). 날짜별 폴더에 timeline.csv, events.csv, fits.csv, trace_*.csv를 남긴다.
    /// 기록 실패(디스크 등)는 락 동작을 막지 않는다.
    /// </summary>
    public sealed class AutoLockLog {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private readonly string _root;
        private readonly ILockClock _clock;
        private readonly object _lock = new();
        private int _trace;

        public AutoLockLog(string root, ILockClock clock) { _root = root; _clock = clock; }

        /// <summary>(시각, 이름, 내용) — 화면 표시용. 호출한 스레드에서 실행된다.</summary>
        public event Action<DateTime, string, string>? EventAdded;

        private string Folder() {
            string d = Path.Combine(_root, _clock.Now.ToString("yyyy-MM-dd", Inv));
            Directory.CreateDirectory(d);
            return d;
        }

        private static string S(double? v) => v is { } x && double.IsFinite(x) ? x.ToString("R", Inv) : "";
        private string Time() => _clock.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff", Inv);

        private void Append(string file, string header, string line) {
            lock (_lock) {
                try {
                    string p = Path.Combine(Folder(), file);
                    if (!File.Exists(p)) File.WriteAllText(p, header + "\n", new UTF8Encoding(true));
                    File.AppendAllText(p, line + "\n");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public void State(LockLaserState s, double? ghz, double? roomC, double? hpa) =>
            Append("timeline.csv", "time,temp_set_c,current_ma,pzt_v,locked,amp_on,wavemeter_ghz,room_c,pressure_hpa",
                $"{Time()},{S(s.TempSetC)},{S(s.CurrentMa)},{S(s.PztV)},{(s.Locked ? 1 : 0)},{(s.AmpOn ? 1 : 0)},{S(ghz)},{S(roomC)},{S(hpa)}");

        public void Event(string name, string detail = "") {
            Append("events.csv", "time,event,detail", $"{Time()},{name},\"{detail.Replace("\"", "\"\"")}\"");
            EventAdded?.Invoke(_clock.Now, name, detail);
        }

        /// <summary>파형 저장. 파일 이름을 돌려준다.</summary>
        public string Trace(SweepTrace t, PsFitResult? f, string verdict) {
            string name;
            lock (_lock) {
                try {
                    string dir = Folder();
                    do name = "trace_" + (++_trace).ToString("D5", Inv) + ".csv"; while (File.Exists(Path.Combine(dir, name)));
                    var b = new StringBuilder("pzt_v,ps_v\n");
                    for (int i = 0; i < t.Volt.Length; i++) b.Append(S(t.Volt[i])).Append(',').Append(S(t.Ps[i])).Append('\n');
                    File.WriteAllText(Path.Combine(dir, name), b.ToString());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
            }
            Append("fits.csv", "time,file,verdict,center_v,fwhm_mhz,ps_at_center,slope_v_per_v,phase_deg,r2,mhz_per_v",
                $"{Time()},{name},\"{verdict}\",{S(f?.CenterV)},{S(f?.FwhmMHz)},{S(f?.PsAtCenter)},{S(f?.SlopePerV)},{S(f?.PhaseDeg)},{S(f?.R2)},{S(f?.MHzPerV)}");
            return name;
        }
    }
}
