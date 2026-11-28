using System.Diagnostics;

namespace RemoteDesktop.Spike.Diagnostics;

public readonly record struct PerfSnapshot(
    double Fps, double AgeAvgMs, double AgeMaxMs, double CpuPercent, double WorkingSetMb, double ManagedMb, long Presented, long Dropped);

/// <summary>
/// Local metrics only: frame rate and the age of a frame when it is presented in the preview
/// (arrival in the app to paint). It is NOT remote-session latency; GPU usage is not measured.
/// </summary>
public sealed class PerformanceSampler
{
    private readonly object _lock = new();
    private readonly Process _process = Process.GetCurrentProcess();
    private long _windowStart = Stopwatch.GetTimestamp();
    private TimeSpan _cpuStart;
    private int _windowFrames;
    private double _windowAgeSum;
    private double _windowAgeMax;
    private long _presented;
    private double _ageSumTotal;
    private double _ageMaxTotal;
    private double _peakWorkingSet;

    public PerformanceSampler()
    {
        _process.Refresh();
        _cpuStart = _process.TotalProcessorTime;
    }

    public long Presented => Interlocked.Read(ref _presented);

    public void RecordPresented(long arrivedTimestamp)
    {
        double ageMs = Stopwatch.GetElapsedTime(arrivedTimestamp).TotalMilliseconds;
        lock (_lock)
        {
            _windowFrames++;
            _windowAgeSum += ageMs;
            _windowAgeMax = Math.Max(_windowAgeMax, ageMs);
            _presented++;
            _ageSumTotal += ageMs;
            _ageMaxTotal = Math.Max(_ageMaxTotal, ageMs);
        }
    }

    /// <summary>Returns metrics for the interval since the previous call and starts a new interval.</summary>
    public PerfSnapshot Sample(long dropped)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            double seconds = Math.Max(0.001, Stopwatch.GetElapsedTime(_windowStart, now).TotalSeconds);
            _process.Refresh();
            var cpu = _process.TotalProcessorTime;
            double cpuPercent = (cpu - _cpuStart).TotalSeconds / seconds / Environment.ProcessorCount * 100;
            double ws = _process.WorkingSet64 / 1048576.0;
            _peakWorkingSet = Math.Max(_peakWorkingSet, ws);

            var snapshot = new PerfSnapshot(
                _windowFrames / seconds,
                _windowFrames == 0 ? 0 : _windowAgeSum / _windowFrames,
                _windowAgeMax, cpuPercent, ws,
                GC.GetTotalMemory(false) / 1048576.0, _presented, dropped);

            _windowStart = now;
            _cpuStart = cpu;
            _windowFrames = 0;
            _windowAgeSum = 0;
            _windowAgeMax = 0;
            return snapshot;
        }
    }

    public (double AgeAvgMs, double AgeMaxMs, double PeakWorkingSetMb) Totals()
    {
        lock (_lock)
            return (_presented == 0 ? 0 : _ageSumTotal / _presented, _ageMaxTotal, _peakWorkingSet);
    }
}
