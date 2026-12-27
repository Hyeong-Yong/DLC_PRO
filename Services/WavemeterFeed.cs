using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DLWC_Duo.Core.Wlm;
using DLWC_Duo.Models;

namespace DLWC_Duo.Services {
    /// <summary>
    /// 자동 락용 파장계 값. 요청한 뒤에 새로 들어온 값만 돌려준다
    /// (PZT를 옮기기 전의 값을 옮긴 뒤 값으로 착각하지 않도록). 어느 스레드에서 불러도 된다.
    /// </summary>
    public sealed class WavemeterFeed : IDisposable {
        private readonly WavemeterService _wlm;
        private readonly object _lock = new object();
        private DateTime _time;
        private double _nm = double.NaN;
        private int _count;

        public WavemeterFeed(WavemeterService wlm) {
            _wlm = wlm;
            _wlm.SamplesReceived += OnSamples;
        }

        public double TimeoutSeconds { get; init; } = 5;

        private void OnSamples(IReadOnlyList<WlmSample> list) {
            lock (_lock) {
                foreach (WlmSample s in list) {
                    _time = s.Time; _nm = s.VacuumNm; _count++;
                    if (_wait.HasValue && s.Time > _wait.Value) _fresh.Add(s.VacuumNm);
                }
            }
        }

        private DateTime? _wait;
        private readonly List<double> _fresh = new List<double>();

        /// <summary>요청 뒤 두 번째 유효값 [GHz, 진공]. 첫 값은 요청 전에 노출이 시작됐을 수 있어 버린다.</summary>
        public async Task<double> ReadGhzAsync(CancellationToken ct) {
            DateTime start = DateTime.Now;
            lock (_lock) { _wait = start; _fresh.Clear(); }
            double last = double.NaN;
            while ((DateTime.Now - start).TotalSeconds < TimeoutSeconds) {
                await Task.Delay(20, ct);
                lock (_lock) {
                    for (int i = 1; i < _fresh.Count; i++) {
                        last = _fresh[i];
                        if (WlmUnits.IsValid(last)) return ToGhz(last);
                    }
                }
            }
            throw new TimeoutException(double.IsNaN(last) ? "파장계 값이 들어오지 않습니다." : "파장계 오류: " + WlmUnits.ErrorText(last));
        }

        /// <summary>2초 이내의 마지막 값 [GHz] 또는 null.</summary>
        public double? Latest {
            get { lock (_lock) return _count > 0 && WlmUnits.IsValid(_nm) && (DateTime.Now - _time).TotalSeconds < 2 ? ToGhz(_nm) : null; }
        }

        private static double ToGhz(double nm) => WlmUnits.SpeedOfLight / nm * 1000;   // nm·THz / nm = THz

        public void Dispose() => _wlm.SamplesReceived -= OnSamples;
    }
}
