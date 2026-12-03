using System.Diagnostics;
using Avalonia.Threading;

namespace FirebirdStudio.Desktop.Services;

internal sealed class PerformanceMeasurement : IDisposable
{
    private const double BytesPerMiB = 1024 * 1024;
    private static readonly TimeSpan SamplingInterval = TimeSpan.FromMilliseconds(100);
    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("FIREBIRD_STUDIO_PERFORMANCE") == "1";

    private readonly DispatcherTimer _sampler = new(DispatcherPriority.Background) { Interval = SamplingInterval };
    private readonly long _startedAt;
    private readonly long _workingSetBefore = Environment.WorkingSet;
    private long _lastSampleAt;
    private long _dataReadStartedAt;
    private long _peakWorkingSet;
    private double _maximumDispatcherDelay;

    public TimeSpan DataElapsed { get; private set; }

    private PerformanceMeasurement()
    {
        _startedAt = _lastSampleAt = Stopwatch.GetTimestamp();
        _peakWorkingSet = _workingSetBefore;
        _sampler.Tick += (_, _) => Sample();
        _sampler.Start();
    }

    public static PerformanceMeasurement? Start() => Enabled ? new PerformanceMeasurement() : null;

    public void StartDataRead() => _dataReadStartedAt = Stopwatch.GetTimestamp();

    public void FinishDataRead() => DataElapsed += Stopwatch.GetElapsedTime(_dataReadStartedAt);

    public string Complete(string workload)
    {
        _sampler.Stop();
        var workingSetAfter = Sample();
        var elapsed = Stopwatch.GetElapsedTime(_startedAt, _lastSampleAt);
        return StudioText.T("PerformanceSample", workload,
            elapsed.TotalMilliseconds, DataElapsed.TotalMilliseconds, (elapsed - DataElapsed).TotalMilliseconds,
            _workingSetBefore / BytesPerMiB, workingSetAfter / BytesPerMiB, _peakWorkingSet / BytesPerMiB,
            _maximumDispatcherDelay);
    }

    private long Sample()
    {
        var now = Stopwatch.GetTimestamp();
        var interval = Stopwatch.GetElapsedTime(_lastSampleAt, now);
        _lastSampleAt = now;
        _maximumDispatcherDelay = Math.Max(_maximumDispatcherDelay,
            (interval - SamplingInterval).TotalMilliseconds);
        var workingSet = Environment.WorkingSet;
        _peakWorkingSet = Math.Max(_peakWorkingSet, workingSet);
        return workingSet;
    }

    public void Dispose() => _sampler.Stop();
}
