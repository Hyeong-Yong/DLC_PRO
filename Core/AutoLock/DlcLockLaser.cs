using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DLWC_Duo.Core.AutoLock {
    /// <summary>
    /// 자동 락 ↔ DLC pro 연결. HardwareAccessPolicy가 허용한 항목만 쓴다.
    /// PID 이득·부호·출력, 레이저/증폭기 ON·OFF는 바꾸지 않는다. 연결이 바뀌면 모든 명령이 취소된다.
    /// </summary>
    public sealed class DlcLockLaser : ILockLaser {
        private readonly DlcDevice _dev;
        private readonly AutoLockLimits _lim;
        private readonly Func<CancellationToken, Task<double>> _readGhz;
        private readonly ILockClock _clock;
        private readonly long _session;

        /// <summary>true면 락 레벨(Edge Level)을 선 중심의 신호값으로 바꾼다. false면 장비의 현재 값을 쓴다.</summary>
        public bool LockAtLineCenter { get; init; }
        /// <summary>PS 신호가 스코프 CH2에 있을 때 true.</summary>
        public bool SignalOnCh2 { get; init; }
        /// <summary>현재 Edge Level로 락할 때 선 중심에서 벗어나도 되는 최대값 [MHz].</summary>
        public double MaxLevelOffsetMHz { get; init; } = 30;

        public DlcLockLaser(DlcDevice dev, AutoLockLimits limits, Func<CancellationToken, Task<double>> readGhz, ILockClock clock) {
            _dev = dev;
            _lim = limits ?? throw new ArgumentNullException(nameof(limits));
            _readGhz = readGhz;
            _clock = clock;
            _session = dev.SessionVersion;
        }

        private Task<T> Run<T>(Func<DecofClient, T> f, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            return _dev.RunForSessionAsync(_session, c => { ct.ThrowIfCancellationRequested(); return f(c); });
        }
        private static InvalidOperationException Outside(string what, double v) =>
            new(string.Format(CultureInfo.InvariantCulture, "{0} {1:0.###}: 적용한 한계를 벗어나 장비에 쓰지 않았습니다.", what, v));

        public static Task<DeviceLimits> ReadDeviceLimitsAsync(DlcDevice dev) => dev.RunAsync(c => new DeviceLimits(
            new ValueRange(c.GetDouble(P.DlTcTempSetMin), c.GetDouble(P.DlTcTempSetMax)), c.GetDouble(P.DlCcCurrentClip),
            new ValueRange(c.GetDouble(P.DlPcVoltageMin), c.GetDouble(P.DlPcVoltageMax))));

        /// <summary>시작 전 장비 상태 점검. 문제 목록 (비어 있으면 시작 가능). 설정은 바꾸지 않는다.</summary>
        public Task<List<string>> CheckReadyAsync(CancellationToken ct) => Run(c => {
            var e = new List<string>();
            e.AddRange(_lim.CompareWith(new DeviceLimits(new ValueRange(c.GetDouble(P.DlTcTempSetMin), c.GetDouble(P.DlTcTempSetMax)),
                c.GetDouble(P.DlCcCurrentClip), new ValueRange(c.GetDouble(P.DlPcVoltageMin), c.GetDouble(P.DlPcVoltageMax)))));
            if (c.GetBool(P.InterlockOpen)) e.Add("인터록이 열려 있습니다.");
            if (!c.GetBool(P.DlCcEnabled)) e.Add("레이저 전류(CC)가 꺼져 있습니다.");
            if (!c.GetBool(P.DlTcEnabled)) e.Add("레이저 온도 제어(TC)가 꺼져 있습니다.");
            if (!c.GetBool(P.DlPcEnabled)) e.Add("피에조(PC)가 꺼져 있습니다.");
            if (c.GetInt(P.ScanOutputChannel) != 50) e.Add("스캔 출력 채널이 [50] Piezo가 아닙니다.");
            int x = c.GetInt(P.ScopeXSignal);
            if (c.GetInt(P.ScopeVariant) != 0 || (x != 50 && x != 101)) e.Add("스코프가 XY 모드(X = 피에조)가 아닙니다.");
            if (c.GetInt(P.LockType) != 2) e.Add("Lock Type이 Side of Fringe가 아닙니다. 편광 분광은 기울기에 락합니다.");
            if (c.GetBool(P.LockWithoutLockpoint)) e.Add("'Lock without lockpoint'가 켜져 있습니다.");
            if (c.GetBool(P.RelockEnabled)) e.Add("장비의 ReLock 기능이 켜져 있습니다. 두 기능이 동시에 움직이지 않도록 ReLock 페이지에서 끄세요.");
            if (c.GetInt(P.WsState) != 0) e.Add("Wide Scan이 동작 중입니다.");
            return e;
        }, ct);

        public Task<LockLaserState> GetStateAsync(CancellationToken ct) => Run(c => {
            if (c.GetBool(P.InterlockOpen)) throw new InvalidOperationException("인터록이 열려 중단했습니다.");
            if (!c.GetBool(P.DlCcEnabled)) throw new InvalidOperationException("레이저가 꺼져 중단했습니다.");
            return new LockLaserState(c.GetDouble(P.DlTcTempSet), c.GetDouble(P.DlCcCurrentSet), c.GetDouble(P.DlPcVoltageAct),
                c.GetInt(P.LockState) == (int)LockStateCode.Locked, AmpOn(c));
        }, ct);

        /// <summary>증폭기가 없는 레이저는 false. 확인할 수 없으면 켜진 것으로 본다 (온도·전류를 바꾸지 않는 쪽).</summary>
        private static bool AmpOn(DecofClient c) {
            try { return c.GetBool(P.AmpCcEnabled); }
            catch (DecofException ex) when (ex.Code == -3) { return false; }   // no such parameter
            catch (DecofException) { return true; }
        }

        public Task<double> ReadGhzAsync(CancellationToken ct) => _readGhz(ct);

        public Task SetTempAsync(double t, CancellationToken ct) {
            if (!_lim.TempC.Has(t)) throw Outside("온도", t);
            return Run(c => _dev.SetAndReadBack(c, P.DlTcTempSet, Math.Round(t, 4)), ct);
        }

        public async Task SetCurrentAsync(double target, CancellationToken ct) {
            if (!_lim.CurrentMa.Has(target)) throw Outside("전류", target);
            double now = await Run(c => c.GetDouble(P.DlCcCurrentSet), ct);
            if (!_lim.CurrentMa.Has(now)) throw Outside("현재 전류", now);
            while (Math.Abs(target - now) > 1e-4) {                 // 0.1 mA씩
                now += Math.Clamp(target - now, -0.1, 0.1);
                double v = Math.Round(now, 4);
                await Run(c => _dev.SetAndReadBack(c, P.DlCcCurrentSet, v), ct);
                await _clock.Delay(0.02, ct);
            }
        }

        public async Task SetPztAsync(double target, CancellationToken ct) {
            if (!_lim.PztV.Has(target)) throw Outside("PZT", target);
            double now = await Run(c => {
                if (c.GetBool(P.ScanEnabled)) _dev.SetAndReadBack(c, P.ScanEnabled, false);
                return c.GetDouble(P.DlPcVoltageSet);
            }, ct);
            do {                                                    // 큰 이동은 5 V씩
                now = Math.Abs(target - now) <= 5 ? target : now + 5 * Math.Sign(target - now);
                double v = Math.Round(now, 5);
                await Run(c => _dev.SetAndReadBack(c, P.DlPcVoltageSet, v), ct);
                await _clock.Delay(0.05, ct);
            } while (now != target);
        }

        public async Task<SweepTrace> SweepAsync(double center, double width, CancellationToken ct) {
            if (!_lim.SweepV.Has(width) || !_lim.PztV.Has(center - width / 2) || !_lim.PztV.Has(center + width / 2)) throw Outside("스윕", center);
            await SetPztAsync(center, ct);                          // 스캔을 끈 상태에서 중심을 옮긴다
            double hz = await Run(c => {
                // 넓은 폭이 남아 있을 때 중심을 먼저 바꾸면 한계를 넘을 수 있어 폭부터 줄인다
                _dev.SetAndReadBack(c, P.ScanAmplitude, Math.Floor(width * 1e4) / 1e4);
                _dev.SetAndReadBack(c, P.ScanOffset, Math.Round(center, 5));
                // 장비가 값을 다르게 받아들였을 수 있으므로 다시 읽어 확인한 뒤에만 스캔을 켠다
                double a = c.GetDouble(P.ScanAmplitude), o = c.GetDouble(P.ScanOffset);
                if (o - a / 2 < _lim.PztV.Min - 0.001 || o + a / 2 > _lim.PztV.Max + 0.001 || a > _lim.SweepV.Max + 0.001)
                    throw new InvalidOperationException("장비가 보고한 스캔 범위가 적용한 한계와 달라 스캔을 켜지 않았습니다.");
                _dev.SetAndReadBack(c, P.ScanEnabled, true);
                return c.GetDouble(P.ScanFrequency);
            }, ct);
            await _clock.Delay(Math.Clamp(3 / Math.Max(hz, 0.05), 0.7, 60), ct);
            var (x, y) = await Run(c => {
                BinaryBlob b = BinaryBlob.Parse(c.GetBinary(P.ScopeData));
                return (b.Floats('x'), b.Floats(SignalOnCh2 ? 'Y' : 'y'));
            }, ct);
            if (x == null || y == null) throw new InvalidOperationException("스코프에 " + (SignalOnCh2 ? "CH2" : "CH1") + " 데이터가 없습니다.");
            var pts = x.Zip(y).Where(p => float.IsFinite(p.First) && float.IsFinite(p.Second)).OrderBy(p => p.First).ToArray();
            if (pts.Length < 100 || pts[^1].First - pts[0].First < 0.8 * width) throw new InvalidOperationException("스코프 X축이 스윕 범위와 맞지 않습니다 (X = 피에조 전압 확인).");
            return new SweepTrace(pts.Select(p => (double)p.First).ToArray(), pts.Select(p => (double)p.Second).ToArray());
        }

        public async Task<string?> LockAsync(PsFitResult fit, CancellationToken ct) {
            double level = LockAtLineCenter ? Math.Round(fit.PsAtCenter, 5) : await Run(c => c.GetDouble(P.LockFilterEdgeLevel), ct);
            double off = fit.OffsetMHzAt(level);
            if (Math.Abs(off) > Math.Min(MaxLevelOffsetMHz, 0.75 * fit.FwhmMHz))
                return string.Format(CultureInfo.InvariantCulture, "Edge Level {0:F4} V가 선 중심에서 {1:F0} MHz 떨어져 있습니다. Edge Level을 {2:F4} V 근처로 바꾸거나 '선 중심에 락'을 켜세요.", level, off, fit.PsAtCenter);
            double x = fit.VoltAt(level);
            int delay = await Run(c => {
                if (LockAtLineCenter) _dev.SetAndReadBack(c, P.LockFilterEdgeLevel, level);
                c.Exec(P.CmdLockFindCandidates);
                return c.GetInt(P.LockLockingDelay);
            }, ct);
            await _clock.Delay(0.5, ct);
            string? error = await Run<string?>(c => {
                c.Exec(P.CmdLockSelectLockpoint, new object[] { x, level, 0 });
                List<string> p = DecofValue.Tuple(c.ParamRef(P.LockLockpointPosition));
                if (p.Count < 2 || !DecofValue.TryDouble(p[0], out double got)) return "락 포인트를 읽지 못했습니다.";
                double miss = Math.Abs((got - x) * fit.MHzPerV);
                if (miss > 0.5 * fit.FwhmMHz) return string.Format(CultureInfo.InvariantCulture, "장비가 고른 락 포인트가 {0:F0} MHz 떨어져 있습니다 (candidate filter 확인).", miss);
                c.Exec(P.CmdLockClose);
                return null;
            }, ct);
            if (error != null) return error;
            for (double t = 0; t < delay / 1000.0 + 5; t += 0.2) {
                await _clock.Delay(0.2, ct);
                if (await Run(c => c.GetInt(P.LockState), ct) == (int)LockStateCode.Locked) return null;
            }
            return "장비가 Locked 상태가 되지 않았습니다.";
        }

        public Task UnlockAsync(CancellationToken ct) => Run(c => {
            if (c.GetInt(P.LockState) >= (int)LockStateCode.Locking) c.Exec(P.CmdLockOpen);
            return 0;
        }, ct);
    }
}
