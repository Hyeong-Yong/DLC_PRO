using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DLWC_Duo.Core.AutoLock {
    public enum AutoLockPhase { Idle, Searching, Settling, Fitting, Locked, Relocking, Failed }

    /// <summary>
    /// Cs D2 F=4→F'=5 자동 락: 처음 찾기 → 감시 → 풀리면 다시 락.
    /// 1) 온도와 PZT로 선을 찾고, 안 되면 전류를 조금 바꾼다 (CurrentFirst면 전류 먼저)
    /// 2) 파장계로 PZT 위치를 좁힌 뒤 PS 파형을 피팅해 락 포인트를 정한다
    /// 3) 풀리면 마지막 정상 PZT 전압 주변부터 찾는다
    /// 한계값(<see cref="AutoLockLimits"/>)이 없으면 만들 수 없고, 모든 쓰기 직전에 한계를 다시 확인한다.
    /// </summary>
    public sealed class AutoLocker {
        private sealed class StopException : Exception { public StopException(string m) : base(m) { } }

        private readonly ILockLaser _laser;
        private readonly AutoLockLimits _lim;
        private readonly AutoLockOptions _opt;
        private readonly AutoLockLog _log;
        private readonly LockHistory _history;
        private readonly ILockClock _clock;
        private readonly Func<(double? RoomC, double? Hpa)> _env;
        private double _goodPzt = double.NaN;

        public AutoLocker(ILockLaser laser, AutoLockLimits limits, AutoLockOptions options, AutoLockLog log, LockHistory history,
                          ILockClock clock, Func<(double?, double?)>? environment = null) {
            _laser = laser;
            _lim = limits ?? throw new ArgumentNullException(nameof(limits), "한계값을 적용해야 자동 락을 쓸 수 있습니다.");
            _opt = options; _log = log; _history = history; _clock = clock;
            _env = environment ?? (() => (null, null));
            if (!double.IsFinite(options.GhzPerVolt) || Math.Abs(options.GhzPerVolt) < 0.01) throw new ArgumentException("PZT 튜닝 계수가 올바르지 않습니다.");
            if (!double.IsFinite(options.GhzPerKelvin) || Math.Abs(options.GhzPerKelvin) < 0.1) throw new ArgumentException("온도 감도가 올바르지 않습니다.");
        }

        public AutoLockPhase Phase { get; private set; } = AutoLockPhase.Idle;
        /// <summary>(단계, 설명). 백그라운드 스레드에서 호출된다.</summary>
        public event Action<AutoLockPhase, string>? Changed;
        /// <summary>(파형, 피팅 결과, 거절 이유 또는 null). 백그라운드 스레드에서 호출된다.</summary>
        public event Action<SweepTrace, PsFitResult?, string?>? Fitted;

        private void Say(AutoLockPhase p, string msg, string ev = "") {
            Phase = p;
            Changed?.Invoke(p, msg);
            if (ev.Length > 0) _log.Event(ev, msg);
        }

        // ---------------- 한계 확인 후 쓰기 ----------------
        private Task SetTempAsync(double c, CancellationToken ct) => _lim.TempC.Has(c) ? _laser.SetTempAsync(c, ct) : throw Outside("온도", c);
        private Task SetCurrentAsync(double i, CancellationToken ct) => _lim.CurrentMa.Has(i) ? _laser.SetCurrentAsync(i, ct) : throw Outside("전류", i);
        private Task SetPztAsync(double v, CancellationToken ct) => _lim.PztV.Has(v) ? _laser.SetPztAsync(v, ct) : throw Outside("PZT", v);
        private Task<SweepTrace> SweepAsync(double c, double w, CancellationToken ct) =>
            _lim.SweepV.Has(w) && _lim.PztV.Has(c - w / 2) && _lim.PztV.Has(c + w / 2) ? _laser.SweepAsync(c, w, ct) : throw Outside("스윕", c);
        private static StopException Outside(string what, double v) => new(FormattableString.Invariant($"{what} {v:0.###}이(가) 적용한 한계를 벗어나 중단했습니다."));

        /// <summary>락하고, 취소될 때까지 지키며 풀리면 다시 락한다. 취소하면 락은 그대로 두고 멈춘다.</summary>
        public async Task RunAsync(CancellationToken ct) {
            var lost = new Queue<DateTime>();
            LockLaserState? begin = null;
            try {
                begin = await _laser.GetStateAsync(ct);
                if (!_lim.TempC.Has(begin.TempSetC)) throw new StopException($"현재 설정 온도 {begin.TempSetC:F3} °C가 적용한 한계({_lim.TempC}) 밖입니다.");
                if (!_lim.CurrentMa.Has(begin.CurrentMa)) throw new StopException($"현재 전류 {begin.CurrentMa:F2} mA가 적용한 한계({_lim.CurrentMa}) 밖입니다.");
                _log.Event("start", $"T {_lim.TempC} °C, I {_lim.CurrentMa} mA, PZT {_lim.PztV} V, 스윕 {_lim.SweepV} V");
                if (begin.Locked) {
                    double g = await _laser.ReadGhzAsync(ct);
                    if (Math.Abs(g - _opt.TargetGhz) > _opt.WavemeterGhz) throw new StopException($"이미 락되어 있지만 F'=5에서 {(g - _opt.TargetGhz) * 1e3:F0} MHz 떨어져 있습니다. UNLOCK 후 다시 시작하세요.");
                    _goodPzt = begin.PztV;
                }
                else if (!await FindAsync(true, ct)) throw new StopException("선을 찾지 못했습니다.");
                Say(AutoLockPhase.Locked, "락 유지 중");
                while (true) {
                    string why = await WatchAsync(ct);
                    lost.Enqueue(_clock.Now);
                    while (lost.Peek() < _clock.Now.AddHours(-1)) lost.Dequeue();
                    Say(AutoLockPhase.Relocking, why, "lock_lost");
                    await _laser.UnlockAsync(ct);
                    if (lost.Count > _opt.RelocksPerHour) throw new StopException($"1시간에 {lost.Count}번 풀렸습니다. 원인을 확인하세요.");
                    if (!await RelockAsync(ct)) throw new StopException("다시 락하지 못했습니다.");
                    Say(AutoLockPhase.Locked, "다시 락됨", "relock_ok");
                }
            }
            catch (OperationCanceledException) { Say(AutoLockPhase.Idle, "자동 락을 멈췄습니다.", "stopped"); throw; }
            catch (Exception ex) {
                Say(AutoLockPhase.Failed, ex.Message, ex is StopException ? "failed" : "error");
                await RestoreAsync(begin);
            }
        }

        /// <summary>실패하면 온도와 전류를 시작할 때 값으로 되돌린다 (증폭기가 켜져 있으면 그대로 둔다).</summary>
        private async Task RestoreAsync(LockLaserState? begin) {
            if (begin == null) return;
            try {
                LockLaserState now = await _laser.GetStateAsync(CancellationToken.None);
                if (now.Locked || now.AmpOn || !_lim.TempC.Has(begin.TempSetC) || !_lim.CurrentMa.Has(begin.CurrentMa)) return;
                if (Math.Abs(now.TempSetC - begin.TempSetC) > 1e-4) await _laser.SetTempAsync(begin.TempSetC, CancellationToken.None);
                if (Math.Abs(now.CurrentMa - begin.CurrentMa) > 1e-4) await _laser.SetCurrentAsync(begin.CurrentMa, CancellationToken.None);
                _log.Event("restored", $"{begin.TempSetC:F3} °C, {begin.CurrentMa:F2} mA");
            }
            catch (Exception ex) { _log.Event("restore_failed", ex.Message); }
        }

        // ---------------- 감시 ----------------
        private async Task<string> WatchAsync(CancellationToken ct) {
            var recent = new Queue<double>();
            int off = 0, outside = 0, noValue = 0;
            for (int n = 0; ; n++) {
                await _clock.Delay(1, ct);
                LockLaserState s = await _laser.GetStateAsync(ct);
                double? g = null;
                try { g = await _laser.ReadGhzAsync(ct); noValue = 0; }
                catch (TimeoutException) { if (++noValue == 3) _log.Event("wavemeter_no_value"); }
                if (n % 10 == 0 || !s.Locked) { var (room, hpa) = _env(); _log.State(s, g, room, hpa); }
                if (!s.Locked) return "장비가 락 풀림을 알렸습니다.";
                outside = _lim.PztV.Has(s.PztV) ? 0 : outside + 1;
                if (outside >= 3) return $"PZT {s.PztV:F2} V가 적용한 한계를 벗어났습니다.";
                if (g is not { } f) continue;                      // 파장계 값이 없을 때는 장비의 락 상태만 본다
                off = Math.Abs(f - _opt.TargetGhz) > _opt.WavemeterGhz ? off + 1 : 0;
                if (off >= 3) return $"파장계가 F'=5에서 {(f - _opt.TargetGhz) * 1e3:F0} MHz 벗어났습니다.";
                if (off > 0 || outside > 0) continue;
                recent.Enqueue(s.PztV);                            // 풀리는 순간의 값을 믿지 않도록 5초 지난 값만 쓴다
                if (recent.Count > 5) _goodPzt = recent.Dequeue();
                if (n % 60 == 0 && Math.Min(s.PztV - _lim.PztV.Min, _lim.PztV.Max - s.PztV) < 0.03 * _lim.PztV.Span)
                    _log.Event("pzt_near_limit", $"{s.PztV:F2} V");
            }
        }

        private async Task<bool> RelockAsync(CancellationToken ct) {
            if (_lim.PztV.Has(_goodPzt)) {
                await SetPztAsync(_goodPzt, ct);
                await _clock.Delay(1, ct);
                double off = _opt.TargetGhz - await _laser.ReadGhzAsync(ct);
                _log.Event(Math.Abs(off) < 1 ? "relock_near" : "relock_far", $"{off:F2} GHz");
                if (Math.Abs(off) < 1)
                    for (int i = 0; i < 3; i++)
                        if (await TryLockAsync(_goodPzt + off / _opt.GhzPerVolt, ct)) return true;
            }
            return await FindAsync(false, ct);
        }

        // ---------------- 찾기 ----------------
        private async Task<bool> FindAsync(bool useHistory, CancellationToken ct) {
            LockLaserState s = await _laser.GetStateAsync(ct);
            if (useHistory && !s.AmpOn && _history.Last is { } r && _lim.TempC.Has(r.TempC) && _lim.CurrentMa.Has(r.CurrentMa)) {
                Say(AutoLockPhase.Settling, $"마지막 성공 값으로 이동: {r.TempC:F3} °C, {r.CurrentMa:F2} mA", "use_last");
                await SetTempAsync(r.TempC, ct);
                await SetCurrentAsync(r.CurrentMa, ct);
                await SettleAsync(ct);
                var (room, hpa) = _env();
                if (_history.PredictPzt(room, hpa) is { } p && _lim.PztV.Has(p.PztV)) {
                    if (p.Learned) _log.Event("predicted_pzt", $"{p.PztV:F2} V");
                    if (await NearAsync(p.PztV, ct)) return true;
                }
            }
            else await SettleAsync(ct);

            double i0 = (await _laser.GetStateAsync(ct)).CurrentMa;
            var tried = new List<double>();
            for (int n = 0; n < _opt.TempTrials; n++) {
                var (ok, miss) = await WalkAsync(ct);
                if (ok) return true;
                s = await _laser.GetStateAsync(ct);
                if (s.AmpOn) throw new StopException("선이 PZT 범위 밖입니다. 증폭기가 켜져 있어 온도와 전류는 바꾸지 않았습니다. 증폭기를 끄고 다시 시작하세요.");
                bool last = n == _opt.TempTrials - 1;
                if ((_opt.CurrentFirst || last) && await TryCurrentsAsync(i0, ct)) return true;
                if (last) break;

                double t0 = s.TempSetC; tried.Add(t0);
                double step = Math.Clamp(miss / _opt.GhzPerKelvin, -_opt.TempStepMaxK, _opt.TempStepMaxK);
                if (Math.Abs(step) < 0.03) step = step < 0 ? -0.03 : 0.03;
                double t1 = _lim.TempC.Clamp(t0 + step);
                while (tried.Any(q => Math.Abs(q - t1) < 0.01) && _lim.TempC.Has(t1 + 0.03 * Math.Sign(step))) t1 += 0.03 * Math.Sign(step);
                if (tried.Any(q => Math.Abs(q - t1) < 0.01)) {
                    _log.Event("temp_limit", $"{t1:F3} °C");
                    return !_opt.CurrentFirst && await TryCurrentsAsync(i0, ct);
                }
                Say(AutoLockPhase.Settling, $"온도 {t0:F3} → {t1:F3} °C (선까지 {miss:F1} GHz)", "temp_step");
                await SetTempAsync(t1, ct);
                await SettleAsync(ct);
            }
            return false;
        }

        private async Task<bool> TryCurrentsAsync(double i0, CancellationToken ct) {
            foreach (double d in _opt.CurrentOffsetsMa) {
                if (!_lim.CurrentMa.Has(i0 + d)) continue;
                if ((await _laser.GetStateAsync(ct)).AmpOn) throw new StopException("찾는 중에 증폭기가 켜져 중단했습니다.");
                Say(AutoLockPhase.Searching, $"전류 {i0 + d:F2} mA", "current_step");
                await SetCurrentAsync(i0 + d, ct);
                await _clock.Delay(2, ct);
                if ((await WalkAsync(ct)).Ok) return true;
            }
            await SetCurrentAsync(i0, ct);
            return false;
        }

        /// <summary>파장이 거의 멈출 때까지 기다린다 (온도 변화 뒤).</summary>
        private async Task SettleAsync(CancellationToken ct) {
            double a = await _laser.ReadGhzAsync(ct);
            int calm = 0;
            for (double t = 0; t < _opt.SettleTimeoutS; t += 10) {
                await _clock.Delay(10, ct);
                double b = await _laser.ReadGhzAsync(ct);
                calm = Math.Abs(b - a) * 1e3 < _opt.SettleMhzPer10s ? calm + 1 : 0;
                if (calm >= 2) return;
                a = b;
            }
            _log.Event("settle_timeout");
        }

        private async Task<bool> NearAsync(double v, CancellationToken ct) {
            await SetPztAsync(v, ct);
            await _clock.Delay(1, ct);
            double off = _opt.TargetGhz - await _laser.ReadGhzAsync(ct);
            return Math.Abs(off) < 2 && await TryLockAsync(v + off / _opt.GhzPerVolt, ct);
        }

        /// <summary>
        /// PZT를 한 칸씩 옮기며 파장계를 읽고, 모드호핑이 없는 구간 안에 선이 있으면 락한다.
        /// Miss = 가장 가까웠던 점에서 선까지 남은 주파수 [GHz].
        /// </summary>
        private async Task<(bool Ok, double Miss)> WalkAsync(CancellationToken ct) {
            Say(AutoLockPhase.Searching, "PZT를 옮기며 파장 확인 중");
            int n = Math.Clamp((int)Math.Ceiling(_lim.PztV.Span * Math.Abs(_opt.GhzPerVolt) / _opt.WalkStepGhz) + 1, 5, 400);
            double[] v = new double[n], f = new double[n];
            for (int i = 0; i < n; i++) {
                v[i] = _lim.PztV.Min + _lim.PztV.Span * i / (n - 1);
                await SetPztAsync(v[i], ct);
                f[i] = await _laser.ReadGhzAsync(ct) - _opt.TargetGhz;
            }
            double miss = -f.MinBy(Math.Abs), step = _opt.GhzPerVolt * (v[1] - v[0]);
            var spots = new List<(double Margin, double Volt)>();
            for (int s = 0, i = 0; i < n; i++) {
                if (i < n - 1 && Math.Abs(f[i + 1] - f[i] - step) <= _opt.HopGhz) continue;
                for (int k = s; k < i; k++) {                       // 구간 [s, i] 안에서 선을 지나는 곳
                    if (Math.Sign(f[k]) == Math.Sign(f[k + 1]) || f[k] == f[k + 1]) continue;
                    double margin = Math.Min(Math.Max(Math.Abs(f[s]), 0), Math.Abs(f[i]));
                    spots.Add((margin, v[k] - f[k] * (v[k + 1] - v[k]) / (f[k + 1] - f[k])));
                }
                s = i + 1;
            }
            foreach (var p in spots.OrderByDescending(q => q.Margin).Take(3))
                if (await TryLockAsync(p.Volt, ct)) return (true, 0);
            return (false, miss);
        }

        // ---------------- 피팅과 락 ----------------
        private async Task<bool> TryLockAsync(double guess, CancellationToken ct) {
            double width = _lim.SweepV.Clamp(_opt.SweepGhz / Math.Abs(_opt.GhzPerVolt));
            // F'=5가 6개 선 중 가장 높은 주파수라서, 스윕 중심을 선 무리의 가운데(-226 MHz)로 옮긴다
            double want = guess - 0.226 / _opt.GhzPerVolt;
            double center = Math.Clamp(want, _lim.PztV.Min + width / 2, _lim.PztV.Max - width / 2);
            if (Math.Abs(want - center) > 0.2 * width) { _log.Event("near_pzt_edge", $"{guess:F2} V"); return false; }

            Say(AutoLockPhase.Fitting, $"{center:F2} V 주변 {width:F2} V 스윕");
            SweepTrace t = await SweepAsync(center, width, ct);
            PsFitResult? r = PsFit.Fit(t, _opt.GhzPerVolt, out string error);
            string? bad = r == null ? error : Judge(r, guess);
            string file = _log.Trace(t, r, bad ?? "ok");
            Fitted?.Invoke(t, r, bad);
            if (bad != null) { _log.Event("fit_rejected", file + ": " + bad); return false; }

            string? why = await _laser.LockAsync(r!, ct);
            if (why == null) {
                await _clock.Delay(1, ct);
                LockLaserState s = await _laser.GetStateAsync(ct);
                double g = await _laser.ReadGhzAsync(ct);
                if (!s.Locked) why = "락이 유지되지 않음";
                else if (Math.Abs(g - _opt.TargetGhz) > _opt.WavemeterGhz) why = $"파장계가 {(g - _opt.TargetGhz) * 1e3:F0} MHz 다름";
                else {
                    _goodPzt = r!.CenterV;
                    var (room, hpa) = _env();
                    _history.Add(new LockRecord(_clock.Now, s.TempSetC, s.CurrentMa, r.CenterV, room, hpa, r.SlopePerV, r.PhaseDeg));
                    _log.Event("lock_ok", FormattableString.Invariant($"{file}: {r.CenterV:F3} V, FWHM {r.FwhmMHz:F1} MHz, 위상 {r.PhaseDeg:F0}°, R² {r.R2:F3}"));
                    return true;
                }
            }
            _log.Event("lock_rejected", file + ": " + why);
            await _laser.UnlockAsync(ct);
            return false;
        }

        /// <summary>락해도 되는 파형이면 null, 아니면 이유.</summary>
        private string? Judge(PsFitResult r, double guess) {
            double off = Math.Abs(r.CenterV - guess) * Math.Abs(_opt.GhzPerVolt);
            if (off > _opt.WavemeterGhz + 0.1) return $"피팅한 선이 파장계 위치와 {off * 1e3:F0} MHz 다름";
            if (r.R2 < _opt.MinR2) return $"피팅이 맞지 않음 (R² {r.R2:F2})";
            if (r.FwhmMHz is < 3 or > 100) return $"선폭이 비정상 ({r.FwhmMHz:F0} MHz)";
            if (_history.Reference is { } first) {
                double k = r.SlopePerV / first.SlopePerV;
                if (k < 0) return "기울기 부호가 기준과 반대 (PID 부호와 맞지 않음)";
                if (!_opt.SlopeRatio.Has(k)) return $"기울기가 기준의 {k:F2}배 (고정된 PID 이득과 맞지 않음)";
            }
            return null;
        }
    }
}
