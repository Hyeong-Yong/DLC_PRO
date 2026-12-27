using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DLWC_Duo.Core.AutoLock {
    public readonly record struct ValueRange(double Min, double Max) {
        public bool Has(double v) => double.IsFinite(v) && v >= Min - 1e-9 && v <= Max + 1e-9;
        public double Clamp(double v) => Math.Clamp(v, Min, Max);
        public double Span => Max - Min;
        public override string ToString() => string.Format(CultureInfo.InvariantCulture, "{0:0.###} ~ {1:0.###}", Min, Max);
    }

    /// <summary>화면에 입력 중인 한계값 (빈 칸 = null). 이 값만으로는 자동 락을 시작할 수 없다.</summary>
    public sealed record LimitInput(double? TempMin, double? TempMax, double? CurrentMin, double? CurrentMax,
                                    double? PztMin, double? PztMax, double? SweepMin, double? SweepMax);

    /// <summary>장비가 알려 준 한계 (읽기 전용 값).</summary>
    public sealed record DeviceLimits(ValueRange TempC, double CurrentClipMa, ValueRange PztV);

    /// <summary>
    /// 검사를 통과해 [적용]된 한계값. <see cref="TryCreate"/>와 <see cref="Load"/>로만 만들 수 있고,
    /// AutoLocker와 DlcLockLaser는 이 객체가 없으면 만들어지지 않는다 → 한계값 없이는 자동 락이 동작할 수 없다.
    /// </summary>
    public sealed class AutoLockLimits {
        public ValueRange TempC { get; }
        public ValueRange CurrentMa { get; }
        /// <summary>피에조 전압. 스윕의 양 끝도 이 안에 있어야 한다.</summary>
        public ValueRange PztV { get; }
        /// <summary>스윕 폭 (peak-to-peak).</summary>
        public ValueRange SweepV { get; }
        public DateTime AppliedAt { get; }

        private AutoLockLimits(ValueRange t, ValueRange i, ValueRange v, ValueRange s, DateTime at) {
            TempC = t; CurrentMa = i; PztV = v; SweepV = s; AppliedAt = at;
        }

        public LimitInput ToInput() => new(TempC.Min, TempC.Max, CurrentMa.Min, CurrentMa.Max, PztV.Min, PztV.Max, SweepV.Min, SweepV.Max);

        /// <param name="device">연결된 장비의 한계. null이면 장비 비교를 건너뛴다 (시작할 때 다시 확인한다).</param>
        public static AutoLockLimits? TryCreate(LimitInput input, DeviceLimits? device, out List<string> errors, DateTime? at = null) {
            errors = new List<string>();
            ValueRange? t = Pair(input.TempMin, input.TempMax, "온도", errors), i = Pair(input.CurrentMin, input.CurrentMax, "전류", errors),
                v = Pair(input.PztMin, input.PztMax, "PZT 전압", errors), s = Pair(input.SweepMin, input.SweepMax, "스윕 폭", errors);
            if (i is { Min: <= 0 }) errors.Add("전류 최소값은 0보다 커야 합니다.");
            if (s is { Min: <= 0 }) errors.Add("스윕 폭 최소값은 0보다 커야 합니다.");
            if (s != null && v != null && s.Value.Max > v.Value.Span) errors.Add("스윕 폭 최대값이 PZT 전압 범위보다 넓습니다.");
            if (errors.Count > 0) return null;
            var limits = new AutoLockLimits(t!.Value, i!.Value, v!.Value, s!.Value, at ?? DateTime.Now);
            if (device != null) errors.AddRange(limits.CompareWith(device));
            return errors.Count == 0 ? limits : null;
        }

        /// <summary>장비 한계를 벗어난 항목 (없으면 빈 목록).</summary>
        public List<string> CompareWith(DeviceLimits d) {
            var errors = new List<string>();
            if (!d.TempC.Has(TempC.Min) || !d.TempC.Has(TempC.Max)) errors.Add("온도 한계가 장비 허용 범위(" + d.TempC + " °C)를 벗어납니다.");
            if (!double.IsFinite(d.CurrentClipMa) || CurrentMa.Max > d.CurrentClipMa)
                errors.Add("전류 최대값이 장비 Maximum Current(" + d.CurrentClipMa.ToString("0.##", CultureInfo.InvariantCulture) + " mA)를 넘습니다.");
            if (!d.PztV.Has(PztV.Min) || !d.PztV.Has(PztV.Max)) errors.Add("PZT 전압 한계가 장비 허용 범위(" + d.PztV + " V)를 벗어납니다.");
            return errors;
        }

        private static ValueRange? Pair(double? min, double? max, string name, List<string> errors) {
            if (min is not { } a || max is not { } b || !double.IsFinite(a) || !double.IsFinite(b)) {
                errors.Add(name + " 최소·최대값을 모두 입력하세요.");
                return null;
            }
            if (a >= b) { errors.Add(name + " 최소값은 최대값보다 작아야 합니다."); return null; }
            return new ValueRange(a, b);
        }

        // ---------------- 저장 (레이저별 파일) ----------------
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public void Save(string path) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            LimitInput n = ToInput();
            var sb = new StringBuilder("# 자동 락 한계값 ([적용]한 값)\n");
            void W(string k, double? v) => sb.Append(k).Append('=').Append(v!.Value.ToString("R", Inv)).Append('\n');
            W("TempMin", n.TempMin); W("TempMax", n.TempMax); W("CurrentMin", n.CurrentMin); W("CurrentMax", n.CurrentMax);
            W("PztMin", n.PztMin); W("PztMax", n.PztMax); W("SweepMin", n.SweepMin); W("SweepMax", n.SweepMax);
            sb.Append("AppliedAt=").Append(AppliedAt.ToString("O", Inv)).Append('\n');
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
            File.Move(tmp, path, true);
        }

        /// <summary>저장된 값을 같은 검사로 다시 읽는다. 하나라도 없거나 잘못되면 null (= 적용 안 됨).</summary>
        public static AutoLockLimits? Load(string path) {
            try {
                if (!File.Exists(path)) return null;
                var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8)) {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && !line.StartsWith('#')) kv[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                }
                double? N(string k) => kv.TryGetValue(k, out string? s) && double.TryParse(s, NumberStyles.Float, Inv, out double v) ? v : null;
                if (!kv.TryGetValue("AppliedAt", out string? at) || !DateTime.TryParse(at, Inv, DateTimeStyles.RoundtripKind, out DateTime time)) return null;
                return TryCreate(new LimitInput(N("TempMin"), N("TempMax"), N("CurrentMin"), N("CurrentMax"),
                    N("PztMin"), N("PztMax"), N("SweepMin"), N("SweepMax")), null, out _, time);
            }
            catch { return null; }
        }

        public static void Delete(string path) { try { File.Delete(path); } catch { } }
    }
}
