using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DLWC_Duo.Core.AutoLock {
    /// <summary>락 성공 기록 한 건.</summary>
    public sealed record LockRecord(DateTime Time, double TempC, double CurrentMa, double PztV,
                                    double? RoomC, double? Hpa, double SlopePerV, double PhaseDeg);

    /// <summary>
    /// 성공 기록으로 다음 PZT 시작값을 학습한다. 실온·기압이 있는 기록이 12건 이상이고,
    /// 과거 기록만으로 다음 값을 맞혀 본 결과가 '마지막 값'보다 20 % 이상 나을 때만 회귀를 쓴다.
    /// </summary>
    public sealed class LockHistory {
        private readonly string _path;
        private readonly List<LockRecord> _all;

        public LockHistory(string path) {
            _path = path;
            try { _all = File.Exists(path) ? JsonSerializer.Deserialize<List<LockRecord>>(File.ReadAllText(path)) ?? new() : new(); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { _all = new(); }
        }

        public IReadOnlyList<LockRecord> Records => _all;
        public LockRecord? Last => _all.LastOrDefault();
        /// <summary>기울기 부호·크기의 기준 (첫 성공).</summary>
        public LockRecord? Reference => _all.FirstOrDefault();

        public void Add(LockRecord r) {
            _all.Add(r);
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_all));
                File.Move(tmp, _path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        /// <summary>광학계를 다시 정렬했을 때: 기준과 학습 기록을 새로 시작 (이전 파일은 이름을 바꿔 남긴다).</summary>
        public void Reset() {
            _all.Clear();
            try { if (File.Exists(_path)) File.Move(_path, _path + "." + DateTime.Now.ToString("yyyyMMddHHmmss") + ".bak"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public (double PztV, bool Learned)? PredictPzt(double? room, double? hpa) {
            if (Last is not { } last) return null;
            LockRecord[] use = _all.Where(r => r.RoomC != null && r.Hpa != null && Math.Abs(r.TempC - last.TempC) < 0.02
                && Math.Abs(r.CurrentMa - last.CurrentMa) < 0.05).TakeLast(200).ToArray();
            if (room == null || hpa == null || use.Length < 12) return (last.PztV, false);
            double learned = 0, naive = 0;
            for (int i = 8; i < use.Length; i++) {
                learned += Math.Abs(Ridge(use[..i], use[i].RoomC!.Value, use[i].Hpa!.Value) - use[i].PztV);
                naive += Math.Abs(use[i - 1].PztV - use[i].PztV);
            }
            return learned < 0.8 * naive ? (Ridge(use, room.Value, hpa.Value), true) : (last.PztV, false);
        }

        private static double Ridge(LockRecord[] r, double room, double hpa) {
            double mx = r.Average(q => q.RoomC!.Value), my = r.Average(q => q.Hpa!.Value), mv = r.Average(q => q.PztV);
            double a = 1e-3, b = 0, c = 1e-3, p = 0, s = 0;
            foreach (LockRecord q in r) {
                double x = q.RoomC!.Value - mx, y = (q.Hpa!.Value - my) / 10, z = q.PztV - mv;
                a += x * x; b += x * y; c += y * y; p += x * z; s += y * z;
            }
            double det = a * c - b * b;
            return mv + (p * c - s * b) / det * (room - mx) + (s * a - p * b) / det * (hpa - my) / 10;
        }
    }
}
