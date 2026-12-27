using System;
using System.Collections.Generic;
using System.Linq;
using DLWC_Duo.Core.Calibration;

namespace DLWC_Duo.Core.AutoLock {
    /// <param name="CenterV">F'=5 선 중심의 피에조 전압</param>
    /// <param name="PsAtCenter">선 중심에서의 신호 [V]. 흡수형이나 오프셋이 섞이면 0이 아니다</param>
    /// <param name="SlopePerV">선 중심에서의 기울기 [V/V]</param>
    /// <param name="PhaseDeg">0 = 순수 분산형, ±90 = 순수 흡수형</param>
    public sealed record PsFitResult(double CenterV, double FwhmMHz, double PsAtCenter, double SlopePerV,
                                     double PhaseDeg, double R2, double MHzPerV, IReadOnlyList<double> LineCentersV) {
        /// <summary>신호가 level이 되는 전압 (선 중심 근처의 직선 근사).</summary>
        public double VoltAt(double level) => CenterV + (level - PsAtCenter) / SlopePerV;
        /// <summary>level에 락했을 때 선 중심에서 벗어나는 주파수 [MHz].</summary>
        public double OffsetMHzAt(double level) => (VoltAt(level) - CenterV) * MHzPerV;
    }

    /// <summary>
    /// Cs D2 F=4 편광 분광 피팅. 선 모양·배경 모델은 튜닝 계수 교정과 같은 엔진(TuningCalibrator)을 쓴다:
    /// 선 6개(교차 공명 포함)의 간격을 고정하고 분산형·흡수형 크기와 배경은 선형 최소제곱으로 구한다.
    /// → 레이저 세기, 편광, 온도에 따라 파형 모양이 달라져도 선 간격으로 F'=5를 찾는다.
    /// </summary>
    public static class PsFit {
        /// <summary>피팅 결과. 선을 찾지 못하면 null과 이유.</summary>
        public static PsFitResult? Fit(SweepTrace t, double ghzPerVolt, out string error) {
            error = "";
            double k = ghzPerVolt * 1000;
            // 파형의 흡수형/분산형 판정(Failures)은 교정용 기준이라 쓰지 않고, 락에 필요한 조건을 따로 본다.
            CalibrationResult r = TuningCalibrator.Analyze(t.Volt, t.Ps, CalibrationPresets.CsD2,
                new CalibrationOptions { ExpectedMHzPerV = k, Direction = Math.Sign(k), MinFactor = 0.93, MaxFactor = 1.07 });
            if (r.Lines.Count == 0) { error = r.Failures.FirstOrDefault() ?? "선을 찾지 못했습니다."; return null; }
            if (!(r.Consistency <= 0.05) || !(r.PatternRmsMHz <= 15)) { error = "선 간격이 세슘 F=4 패턴과 맞지 않습니다."; return null; }

            FittedLine main = r.Lines[^1];                      // 프리셋의 마지막 선 = F'=5
            double c = main.CenterV, g = main.HwhmV;
            double mean = t.Ps.Average(), var = t.Ps.Average(y => (y - mean) * (y - mean));
            double r2 = var > 0 ? 1 - r.FitRms * r.FitRms / var : 0;

            // 선 중심의 신호와 기울기는 측정점에서 직접 구한다 (중심 ± 반치반폭의 절반)
            double h = 0.5 * g; double sx = 0, sy = 0, sxx = 0, sxy = 0; int n = 0;
            for (int i = 0; i < t.Volt.Length; i++) {
                double x = t.Volt[i] - c;
                if (Math.Abs(x) > h) continue;
                sx += x; sy += t.Ps[i]; sxx += x * x; sxy += x * t.Ps[i]; n++;
            }
            double det = n * sxx - sx * sx;
            if (n < 5 || !(det > 0)) { error = "F'=5 부근의 측정점이 부족합니다. 스윕 폭을 줄이세요."; return null; }
            double slope = (n * sxy - sx * sy) / det, level = (sy - slope * sx) / n;
            if (!(Math.Abs(slope) > 0)) { error = "F'=5 기울기를 구할 수 없습니다."; return null; }
            return new PsFitResult(c, 2 * g * Math.Abs(r.MHzPerV), level, slope,
                Math.Atan2(main.Absorptive, main.Dispersive) * 180 / Math.PI, r2, r.MHzPerV, r.Lines.Select(l => l.CenterV).ToArray());
        }
    }
}
