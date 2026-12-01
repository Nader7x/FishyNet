using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace FishyNet.Core.Diagnostics;

/// <summary>
/// Lightweight metrics exposed via System.Diagnostics.Metrics (zero cost without a listener).
/// Inspect with: dotnet-counters monitor --name FishyNet --counters FishyNet.Telemetry
/// </summary>
public sealed class PerformanceTelemetry : IDisposable
{
    public const string MeterName = "FishyNet.Telemetry";

    /// <summary>Process-wide instance set by the main view model; null until initialized.</summary>
    public static PerformanceTelemetry? Current { get; set; }

    private readonly Meter _meter = new(MeterName, "1.0.0");
    private readonly Process _process = Process.GetCurrentProcess();

    private long _packetsProcessed;
    private long _lastTickDurationUs;
    private long _lastFlushDurationUs;

    public PerformanceTelemetry(
        Func<int> getTrackedApps,
        Func<int> getTrackedWebsites,
        Func<int> getDnsCacheEntries)
    {
        _meter.CreateObservableGauge("fishynet.memory.working_set_mb", () =>
        {
            _process.Refresh();
            return Math.Round(_process.WorkingSet64 / (1024.0 * 1024.0), 2);
        }, "MB");

        _meter.CreateObservableGauge("fishynet.memory.private_mb", () =>
        {
            _process.Refresh();
            return Math.Round(_process.PrivateMemorySize64 / (1024.0 * 1024.0), 2);
        }, "MB");

        _meter.CreateObservableGauge("fishynet.memory.gc_heap_mb", () =>
            Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 2), "MB");

        _meter.CreateObservableGauge("fishynet.memory.gc_committed_mb", () =>
            Math.Round(GC.GetGCMemoryInfo().TotalCommittedBytes / (1024.0 * 1024.0), 2), "MB");

        _meter.CreateObservableCounter("fishynet.packets.processed", () => Interlocked.Read(ref _packetsProcessed));
        _meter.CreateObservableGauge("fishynet.ui.tick_us", () => Interlocked.Read(ref _lastTickDurationUs), "us");
        _meter.CreateObservableGauge("fishynet.io.flush_us", () => Interlocked.Read(ref _lastFlushDurationUs), "us");
        _meter.CreateObservableGauge("fishynet.cache.apps", getTrackedApps);
        _meter.CreateObservableGauge("fishynet.cache.websites", getTrackedWebsites);
        _meter.CreateObservableGauge("fishynet.cache.dns", getDnsCacheEntries);
    }

    public void RecordPacket() => Interlocked.Increment(ref _packetsProcessed);
    public void RecordTickMicroseconds(long us) => Interlocked.Exchange(ref _lastTickDurationUs, us);
    public void RecordFlushMicroseconds(long us) => Interlocked.Exchange(ref _lastFlushDurationUs, us);

    public void Dispose()
    {
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }

        _meter.Dispose();
        _process.Dispose();
    }
}
