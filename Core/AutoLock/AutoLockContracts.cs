using System;
using System.Threading;
using System.Threading.Tasks;

namespace DLWC_Duo.Core.AutoLock {
    /// <summary>스윕 한 번 (전압 오름차순).</summary>
    public sealed record SweepTrace(double[] Volt, double[] Ps);

    public sealed record LockLaserState(double TempSetC, double CurrentMa, double PztV, bool Locked, bool AmpOn);

    /// <summary>자동 락이 장비에 요구하는 것. PID 이득·부호·출력 채널은 여기에 없다 (바꾸지 않는다).</summary>
    public interface ILockLaser {
        Task<LockLaserState> GetStateAsync(CancellationToken ct);
        /// <summary>호출한 뒤에 새로 측정된 파장계 값 [GHz, 진공].</summary>
        Task<double> ReadGhzAsync(CancellationToken ct);
        Task SetTempAsync(double c, CancellationToken ct);
        Task SetCurrentAsync(double mA, CancellationToken ct);
        /// <summary>스캔을 끄고 피에조를 고정 전압으로 옮긴다.</summary>
        Task SetPztAsync(double v, CancellationToken ct);
        Task<SweepTrace> SweepAsync(double centerV, double widthV, CancellationToken ct);
        /// <summary>락을 건다. 락 포인트를 잡지 못하면 이유, 걸렸으면 null.</summary>
        Task<string?> LockAsync(PsFitResult fit, CancellationToken ct);
        Task UnlockAsync(CancellationToken ct);
    }

    public interface ILockClock {
        DateTime Now { get; }
        Task Delay(double seconds, CancellationToken ct);
    }

    public sealed class SystemLockClock : ILockClock {
        public DateTime Now => DateTime.Now;
        public Task Delay(double s, CancellationToken ct) => Task.Delay(TimeSpan.FromSeconds(s), ct);
    }

    public sealed class AutoLockOptions {
        /// <summary>Cs D2 6S1/2 F=4 → 6P3/2 F'=5 [GHz] (Steck).</summary>
        public const double CsD2F4F5Ghz = 351721.961;

        public double TargetGhz { get; init; } = CsD2F4F5Ghz;
        /// <summary>피에조 튜닝 계수 [GHz/V, 부호 포함] (Scan &amp; Lock의 MHz 축 설정과 같은 값).</summary>
        public required double GhzPerVolt { get; init; }
        /// <summary>온도 1 K당 주파수 변화의 추정값 [GHz/K, 부호 포함].</summary>
        public double GhzPerKelvin { get; init; } = -20;
        public double SweepGhz { get; init; } = 0.9;
        public double WavemeterGhz { get; init; } = 0.2;
        /// <summary>온도·PZT보다 전류를 먼저 시도할지. 기본은 온도 → PZT → 전류.</summary>
        public bool CurrentFirst { get; init; }
        public double[] CurrentOffsetsMa { get; init; } = { 0.5, -0.5, 1, -1, 1.5, -1.5, 2, -2 };
        public double TempStepMaxK { get; init; } = 0.3;
        public int TempTrials { get; init; } = 10;
        /// <summary>PZT를 훑을 때 한 칸의 주파수 [GHz]. 모드 간격보다 충분히 작아야 한다.</summary>
        public double WalkStepGhz { get; init; } = 0.6;
        public double HopGhz { get; init; } = 0.4;
        public double SettleMhzPer10s { get; init; } = 20;
        public double SettleTimeoutS { get; init; } = 600;
        public double MinR2 { get; init; } = 0.8;
        public ValueRange SlopeRatio { get; init; } = new(0.5, 2);
        public int RelocksPerHour { get; init; } = 10;
    }
}
