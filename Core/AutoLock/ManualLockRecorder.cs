using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DLWC_Duo.Core.AutoLock {
    /// <summary>
    /// 사람이 직접 락하는 동안 상태와 파형을 시간별로 저장한다 (읽기 전용, 장비에 아무것도 쓰지 않는다).
    /// 상태는 1초마다, 파형은 스캔 중일 때 3초마다. 락 상태가 바뀌면 이벤트로 남긴다.
    /// </summary>
    public static class ManualLockRecorder {
        public static async Task RunAsync(DlcDevice dev, bool signalOnCh2, Func<double?> latestGhz, Func<(double?, double?)> environment,
                                          AutoLockLog log, CancellationToken ct) {
            long session = dev.SessionVersion;
            int lastState = -1;
            log.Event("record_start");
            try {
                for (int n = 0; ; n++) {
                    var (s, state, scan) = await dev.RunForSessionAsync(session, c => {
                        bool amp;
                        try { amp = c.GetBool(P.AmpCcEnabled); } catch (DecofException) { amp = false; }
                        int st = c.GetInt(P.LockState);
                        return (new LockLaserState(c.GetDouble(P.DlTcTempSet), c.GetDouble(P.DlCcCurrentSet), c.GetDouble(P.DlPcVoltageAct),
                            st == (int)LockStateCode.Locked, amp), st, c.GetBool(P.ScanEnabled));
                    });
                    var (room, hpa) = environment();
                    log.State(s, latestGhz(), room, hpa);
                    if (state != lastState) { log.Event("lock_state", $"{lastState} -> {state}"); lastState = state; }
                    if (scan && n % 3 == 0) {
                        BinaryBlob b = await dev.RunForSessionAsync(session, c => BinaryBlob.Parse(c.GetBinary(P.ScopeData)));
                        float[]? x = b.Floats('x'), y = b.Floats(signalOnCh2 ? 'Y' : 'y');
                        if (x != null && y != null) {
                            int m = Math.Min(x.Length, y.Length);
                            log.Trace(new SweepTrace(x.Take(m).Select(v => (double)v).ToArray(), y.Take(m).Select(v => (double)v).ToArray()), null, "manual");
                        }
                    }
                    await Task.Delay(1000, ct);
                }
            }
            finally { log.Event("record_stop"); }
        }
    }
}
