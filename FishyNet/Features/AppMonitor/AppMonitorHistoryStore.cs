using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FishyNet.Features.AppMonitor;

public sealed class AppDailyBucketRecord
{
    public string Date { get; set; } = string.Empty; // yyyy-MM-dd (UTC)
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long PeakDownloadBps { get; set; }
    public long PeakUploadBps { get; set; }
    public string FirstSeenUtc { get; set; } = string.Empty;
    public string LastSeenUtc { get; set; } = string.Empty;
    public List<string> ProtocolTags { get; set; } = [];
    public List<string> ContactedHosts { get; set; } = [];
}

public sealed class AppHistoryLedgerEntry
{
    public string AppKey { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public List<AppDailyBucketRecord> DailyBuckets { get; set; } = [];
}

public sealed class WebsiteDailyBucketRecord
{
    public string Date { get; set; } = string.Empty; // yyyy-MM-dd (UTC)
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long HitCount { get; set; }
    public string LastSeenUtc { get; set; } = string.Empty;
}

public sealed class WebsiteHistoryLedgerEntry
{
    public string EntryKey { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string ResolvedIp { get; set; } = string.Empty;
    public string ProtocolPort { get; set; } = string.Empty;
    public string SourceHost { get; set; } = string.Empty;
    public string SourceHostIp { get; set; } = string.Empty;
    public bool IsLocalHost { get; set; }
    public string AppName { get; set; } = string.Empty;
    public bool IsSinkholed { get; set; }
    public List<WebsiteDailyBucketRecord> DailyBuckets { get; set; } = [];
}

public sealed class AppMonitorHistoryDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<AppHistoryLedgerEntry> Applications { get; set; } = [];
    public List<WebsiteHistoryLedgerEntry> Websites { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppMonitorHistoryDocument))]
internal partial class AppMonitorHistoryJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Thread-safe, Native AOT-safe daily-partitioned persistent history store for per-application and
/// per-website/domain traffic telemetry. Keeps only the active day's partition in RAM ("hot-only"),
/// streams historical day partitions on demand for date-range queries, and GZip-compresses cold
/// partitions older than 7 days while preserving unlimited history on disk.
/// </summary>
public sealed class AppMonitorHistoryStore
{
    private const string DateFormat = "yyyy-MM-dd";
    private const string PartitionPrefix = "app-";
    private const int MaxRetentionDays = 365;
    private const int ColdCompressionAgeDays = 7;
    private const int MaxContactedHostsPerBucket = 24;

    private readonly string _legacyMonolithicPath;
    private readonly string _partitionDir;
    private readonly Lock _sync = new();

    // Only the active day's partition is held in RAM
    private string _hotDateKey = string.Empty;
    private AppMonitorHistoryDocument _hotDoc = new();
    private readonly Dictionary<string, AppHistoryLedgerEntry> _hotAppsByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WebsiteHistoryLedgerEntry> _hotWebsitesByKey = new(StringComparer.OrdinalIgnoreCase);
    private bool _isDirty;

    private readonly Dictionary<string, (long DownloadBytes, long UploadBytes)> _lastAppSessionTotals =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (long DownloadBytes, long UploadBytes, long HitCount)> _lastWebsiteSessionTotals =
        new(StringComparer.OrdinalIgnoreCase);

    public AppMonitorHistoryStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _legacyMonolithicPath = customFilePath;
            string parentDir = Path.GetDirectoryName(customFilePath) ?? Path.GetTempPath();
            string stem = Path.GetFileNameWithoutExtension(customFilePath);
            _partitionDir = Path.Combine(parentDir, stem + ".days");
        }
        else
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FishyNet");
            Directory.CreateDirectory(dir);
            _legacyMonolithicPath = Path.Combine(dir, "app-monitor-history.json");
            _partitionDir = Path.Combine(dir, "history");
        }

        Load();
    }

    public void Load()
    {
        lock (_sync)
        {
            Directory.CreateDirectory(_partitionDir);
            MigrateLegacyMonolithicIfPresentUnlocked();

            DateOnly todayUtc = DateOnly.FromDateTime(DateTime.UtcNow);
            string todayKey = todayUtc.ToString(DateFormat, CultureInfo.InvariantCulture);
            LoadHotPartitionUnlocked(todayKey);
            CompressColdPartitionsUnlocked(todayUtc);
        }
    }

    /// <summary>
    /// Atomically persists the active day's partition to disk only if modified since the last save.
    /// </summary>
    public bool FlushIfDirty()
    {
        lock (_sync)
        {
            if (!_isDirty) return false;
            SaveHotPartitionUnlocked();
            return true;
        }
    }

    /// <summary>
    /// Atomically persists the active day's partition to disk.
    /// </summary>
    public void Flush()
    {
        lock (_sync)
        {
            SaveHotPartitionUnlocked();
        }
    }

    /// <summary>
    /// Clears all persisted application and website history partitions and resets session delta watermarks.
    /// </summary>
    public void Clear()
    {
        lock (_sync)
        {
            _hotDoc = new AppMonitorHistoryDocument();
            _hotAppsByKey.Clear();
            _hotWebsitesByKey.Clear();
            _lastAppSessionTotals.Clear();
            _lastWebsiteSessionTotals.Clear();
            _isDirty = false;

            try
            {
                if (Directory.Exists(_partitionDir))
                {
                    foreach (string file in Directory.EnumerateFiles(_partitionDir, $"{PartitionPrefix}*"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }

                if (File.Exists(_legacyMonolithicPath))
                {
                    try { File.Delete(_legacyMonolithicPath); } catch { }
                }
            }
            catch
            {
                // Ignore IO errors on read-only filesystems
            }
        }
    }

    /// <summary>
    /// Records a point-in-time snapshot of application and website traffic.
    /// Computes positive deltas from previously seen session totals so repeated ticks never double-count,
    /// and resets cleanly if a tracker or application restarts with lower cumulative totals.
    /// </summary>
    public void RecordSample(DateTime utcNow, AppTrafficSnapshot? apps, WebsiteTrafficSnapshot? websites)
    {
        DateTime utc = utcNow.Kind == DateTimeKind.Local ? utcNow.ToUniversalTime() : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        DateOnly date = DateOnly.FromDateTime(utc);
        string dateKey = date.ToString(DateFormat, CultureInfo.InvariantCulture);

        lock (_sync)
        {
            if (!string.Equals(_hotDateKey, dateKey, StringComparison.Ordinal))
            {
                if (_isDirty && !string.IsNullOrEmpty(_hotDateKey))
                {
                    SaveHotPartitionUnlocked();
                }

                LoadHotPartitionUnlocked(dateKey);
                PruneOldPartitionsUnlocked(date);
                CompressColdPartitionsUnlocked(DateOnly.FromDateTime(DateTime.UtcNow));
            }

            if (apps is not null)
            {
                foreach (AppTrafficEntry entry in apps.Applications)
                {
                    RecordAppEntryUnlocked(entry, dateKey, utc);
                }
            }

            if (websites is not null)
            {
                foreach (WebsiteTrafficEntry entry in websites.Websites)
                {
                    RecordWebsiteEntryUnlocked(entry, dateKey, utc);
                }
            }
        }
    }

    /// <summary>
    /// Queries aggregated per-application traffic summed across all days in [fromDate, toDate] (inclusive).
    /// Streams past day partitions from disk on demand without retaining them in memory.
    /// </summary>
    public IReadOnlyList<AppTrafficEntry> QueryApplications(DateOnly fromDate, DateOnly toDate)
    {
        if (toDate < fromDate)
        {
            return [];
        }

        var aggregated = new Dictionary<string, AppAggregateBuilder>(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            foreach (DateOnly day in EnumerateDatesInRangeUnlocked(fromDate, toDate))
            {
                string dayKey = day.ToString(DateFormat, CultureInfo.InvariantCulture);
                AppMonitorHistoryDocument? doc = string.Equals(dayKey, _hotDateKey, StringComparison.Ordinal)
                    ? _hotDoc
                    : TryReadPartitionUnlocked(dayKey);

                if (doc is null || doc.Applications.Count == 0)
                {
                    continue;
                }

                foreach (AppHistoryLedgerEntry ledger in doc.Applications)
                {
                    if (string.IsNullOrWhiteSpace(ledger.AppKey)) continue;

                    foreach (AppDailyBucketRecord bucket in ledger.DailyBuckets)
                    {
                        if (!TryParseBucketDate(bucket.Date, out DateOnly d) || d < fromDate || d > toDate)
                        {
                            continue;
                        }

                        if (!aggregated.TryGetValue(ledger.AppKey, out AppAggregateBuilder? builder))
                        {
                            builder = new AppAggregateBuilder(ledger);
                            aggregated[ledger.AppKey] = builder;
                        }
                        else
                        {
                            builder.UpdateMetadata(ledger);
                        }

                        builder.MergeBucket(bucket);
                    }
                }
            }
        }

        var results = new List<AppTrafficEntry>(aggregated.Count);
        foreach (AppAggregateBuilder builder in aggregated.Values)
        {
            results.Add(builder.Build());
        }

        results.Sort(static (a, b) =>
        {
            int bytesCmp = b.TotalBytes.CompareTo(a.TotalBytes);
            return bytesCmp != 0 ? bytesCmp : b.LastSeenUtc.CompareTo(a.LastSeenUtc);
        });

        return results;
    }

    /// <summary>
    /// Queries aggregated per-website/domain traffic summed across all days in [fromDate, toDate] (inclusive).
    /// Streams past day partitions from disk on demand without retaining them in memory.
    /// </summary>
    public IReadOnlyList<WebsiteTrafficEntry> QueryWebsites(
        DateOnly fromDate,
        DateOnly toDate,
        bool? localOnlyFilter = null)
    {
        if (toDate < fromDate)
        {
            return [];
        }

        var aggregated = new Dictionary<string, WebsiteAggregateBuilder>(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            foreach (DateOnly day in EnumerateDatesInRangeUnlocked(fromDate, toDate))
            {
                string dayKey = day.ToString(DateFormat, CultureInfo.InvariantCulture);
                AppMonitorHistoryDocument? doc = string.Equals(dayKey, _hotDateKey, StringComparison.Ordinal)
                    ? _hotDoc
                    : TryReadPartitionUnlocked(dayKey);

                if (doc is null || doc.Websites.Count == 0)
                {
                    continue;
                }

                foreach (WebsiteHistoryLedgerEntry ledger in doc.Websites)
                {
                    if (string.IsNullOrWhiteSpace(ledger.EntryKey)) continue;
                    if (localOnlyFilter.HasValue && ledger.IsLocalHost != localOnlyFilter.Value)
                    {
                        continue;
                    }

                    foreach (WebsiteDailyBucketRecord bucket in ledger.DailyBuckets)
                    {
                        if (!TryParseBucketDate(bucket.Date, out DateOnly d) || d < fromDate || d > toDate)
                        {
                            continue;
                        }

                        if (!aggregated.TryGetValue(ledger.EntryKey, out WebsiteAggregateBuilder? builder))
                        {
                            builder = new WebsiteAggregateBuilder(ledger);
                            aggregated[ledger.EntryKey] = builder;
                        }
                        else
                        {
                            builder.UpdateMetadata(ledger);
                        }

                        builder.MergeBucket(bucket);
                    }
                }
            }
        }

        var results = new List<WebsiteTrafficEntry>(aggregated.Count);
        foreach (WebsiteAggregateBuilder builder in aggregated.Values)
        {
            results.Add(builder.Build());
        }

        results.Sort(static (a, b) =>
        {
            int bytesCmp = b.TotalBytes.CompareTo(a.TotalBytes);
            return bytesCmp != 0 ? bytesCmp : b.LastSeenUtc.CompareTo(a.LastSeenUtc);
        });

        return results;
    }

    /// <summary>
    /// Returns the inclusive (MinDate, MaxDate) bounds of all persisted daily partitions,
    /// or (DateOnly.MinValue, DateOnly.MinValue) when the store has no records.
    /// </summary>
    public (DateOnly MinDate, DateOnly MaxDate) GetAvailableDateBounds()
    {
        DateOnly minDate = DateOnly.MaxValue;
        DateOnly maxDate = DateOnly.MinValue;
        bool hasAny = false;

        lock (_sync)
        {
            if (Directory.Exists(_partitionDir))
            {
                foreach (string file in Directory.EnumerateFiles(_partitionDir, $"{PartitionPrefix}*"))
                {
                    if (TryParsePartitionFileDate(file, out DateOnly d))
                    {
                        hasAny = true;
                        if (d < minDate) minDate = d;
                        if (d > maxDate) maxDate = d;
                    }
                }
            }

            if ((_hotDoc.Applications.Count > 0 || _hotDoc.Websites.Count > 0) &&
                TryParseBucketDate(_hotDateKey, out DateOnly hotDate))
            {
                hasAny = true;
                if (hotDate < minDate) minDate = hotDate;
                if (hotDate > maxDate) maxDate = hotDate;
            }
        }

        return hasAny ? (minDate, maxDate) : (DateOnly.MinValue, DateOnly.MinValue);
    }

    private IEnumerable<DateOnly> EnumerateDatesInRangeUnlocked(DateOnly fromDate, DateOnly toDate)
    {
        var dates = new SortedSet<DateOnly>();

        if (Directory.Exists(_partitionDir))
        {
            foreach (string file in Directory.EnumerateFiles(_partitionDir, $"{PartitionPrefix}*"))
            {
                if (TryParsePartitionFileDate(file, out DateOnly d) && d >= fromDate && d <= toDate)
                {
                    dates.Add(d);
                }
            }
        }

        if ((_hotDoc.Applications.Count > 0 || _hotDoc.Websites.Count > 0) &&
            TryParseBucketDate(_hotDateKey, out DateOnly hotDate) &&
            hotDate >= fromDate && hotDate <= toDate)
        {
            dates.Add(hotDate);
        }

        return dates;
    }

    private void LoadHotPartitionUnlocked(string dateKey)
    {
        _hotDateKey = dateKey;
        _hotDoc = TryReadPartitionUnlocked(dateKey) ?? new AppMonitorHistoryDocument();
        _hotAppsByKey.Clear();
        foreach (AppHistoryLedgerEntry app in _hotDoc.Applications)
        {
            if (!string.IsNullOrWhiteSpace(app.AppKey))
            {
                _hotAppsByKey[app.AppKey] = app;
            }
        }

        _hotWebsitesByKey.Clear();
        foreach (WebsiteHistoryLedgerEntry site in _hotDoc.Websites)
        {
            if (!string.IsNullOrWhiteSpace(site.EntryKey))
            {
                _hotWebsitesByKey[site.EntryKey] = site;
            }
        }

        _isDirty = false;
    }

    private void SaveHotPartitionUnlocked()
    {
        if (string.IsNullOrEmpty(_hotDateKey))
        {
            return;
        }

        if (_hotDoc.Applications.Count == 0 && _hotDoc.Websites.Count == 0)
        {
            _isDirty = false;
            return;
        }

        WritePartitionFileUnlocked(_hotDateKey, _hotDoc, compress: false);
        _isDirty = false;
    }

    private void MigrateLegacyMonolithicIfPresentUnlocked()
    {
        if (!File.Exists(_legacyMonolithicPath))
        {
            return;
        }

        try
        {
            AppMonitorHistoryDocument? legacy;
            using (FileStream fs = new(_legacyMonolithicPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16384))
            {
                legacy = JsonSerializer.Deserialize(fs, AppMonitorHistoryJsonContext.Default.AppMonitorHistoryDocument);
            }

            if (legacy is not null)
            {
                var byDate = new Dictionary<string, AppMonitorHistoryDocument>(StringComparer.Ordinal);

                foreach (AppHistoryLedgerEntry app in legacy.Applications)
                {
                    foreach (AppDailyBucketRecord bucket in app.DailyBuckets)
                    {
                        if (!TryParseBucketDate(bucket.Date, out _)) continue;
                        if (!byDate.TryGetValue(bucket.Date, out AppMonitorHistoryDocument? dayDoc))
                        {
                            dayDoc = new AppMonitorHistoryDocument();
                            byDate[bucket.Date] = dayDoc;
                        }

                        dayDoc.Applications.Add(new AppHistoryLedgerEntry
                        {
                            AppKey = app.AppKey,
                            ProcessName = app.ProcessName,
                            DisplayName = app.DisplayName,
                            ExePath = app.ExePath,
                            Publisher = app.Publisher,
                            DailyBuckets = [bucket]
                        });
                    }
                }

                foreach (WebsiteHistoryLedgerEntry site in legacy.Websites)
                {
                    foreach (WebsiteDailyBucketRecord bucket in site.DailyBuckets)
                    {
                        if (!TryParseBucketDate(bucket.Date, out _)) continue;
                        if (!byDate.TryGetValue(bucket.Date, out AppMonitorHistoryDocument? dayDoc))
                        {
                            dayDoc = new AppMonitorHistoryDocument();
                            byDate[bucket.Date] = dayDoc;
                        }

                        dayDoc.Websites.Add(new WebsiteHistoryLedgerEntry
                        {
                            EntryKey = site.EntryKey,
                            Domain = site.Domain,
                            ResolvedIp = site.ResolvedIp,
                            ProtocolPort = site.ProtocolPort,
                            SourceHost = site.SourceHost,
                            SourceHostIp = site.SourceHostIp,
                            IsLocalHost = site.IsLocalHost,
                            AppName = site.AppName,
                            IsSinkholed = site.IsSinkholed,
                            DailyBuckets = [bucket]
                        });
                    }
                }

                DateOnly compressCutoff = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-ColdCompressionAgeDays);
                foreach (KeyValuePair<string, AppMonitorHistoryDocument> kv in byDate)
                {
                    bool compress = TryParseBucketDate(kv.Key, out DateOnly d) && d < compressCutoff;
                    WritePartitionFileUnlocked(kv.Key, kv.Value, compress);
                }
            }

            string backupPath = _legacyMonolithicPath + ".migrated.bak";
            File.Move(_legacyMonolithicPath, backupPath, overwrite: true);
        }
        catch
        {
            // Leave legacy file intact if migration fails
        }
    }

    private void PruneOldPartitionsUnlocked(DateOnly latestDate)
    {
        if (!Directory.Exists(_partitionDir))
        {
            return;
        }

        DateOnly oldestKept = latestDate.AddDays(-(MaxRetentionDays - 1));
        try
        {
            foreach (string file in Directory.EnumerateFiles(_partitionDir, $"{PartitionPrefix}*"))
            {
                if (TryParsePartitionFileDate(file, out DateOnly d) && d < oldestKept)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private void CompressColdPartitionsUnlocked(DateOnly todayUtc)
    {
        if (!Directory.Exists(_partitionDir))
        {
            return;
        }

        DateOnly cutoff = todayUtc.AddDays(-ColdCompressionAgeDays);
        try
        {
            foreach (string jsonPath in Directory.EnumerateFiles(_partitionDir, $"{PartitionPrefix}*.json"))
            {
                if (!TryParsePartitionFileDate(jsonPath, out DateOnly d) || d >= cutoff)
                {
                    continue;
                }

                string gzPath = jsonPath + ".gz";
                string tmpGzPath = gzPath + ".tmp";
                try
                {
                    using (FileStream input = new(jsonPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16384))
                    using (FileStream output = new(tmpGzPath, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
                    using (GZipStream gzip = new(output, CompressionLevel.Fastest))
                    {
                        input.CopyTo(gzip);
                    }

                    File.Move(tmpGzPath, gzPath, overwrite: true);
                    File.Delete(jsonPath);
                }
                catch
                {
                    try { if (File.Exists(tmpGzPath)) File.Delete(tmpGzPath); } catch { }
                }
            }
        }
        catch
        {
            // Ignore compression errors
        }
    }

    private AppMonitorHistoryDocument? TryReadPartitionUnlocked(string dateKey)
    {
        string jsonPath = Path.Combine(_partitionDir, $"{PartitionPrefix}{dateKey}.json");
        string gzPath = jsonPath + ".gz";

        try
        {
            if (File.Exists(jsonPath))
            {
                using FileStream fs = new(jsonPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16384);
                return JsonSerializer.Deserialize(fs, AppMonitorHistoryJsonContext.Default.AppMonitorHistoryDocument);
            }

            if (File.Exists(gzPath))
            {
                using FileStream fs = new(gzPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16384);
                using GZipStream gzip = new(fs, CompressionMode.Decompress);
                return JsonSerializer.Deserialize(gzip, AppMonitorHistoryJsonContext.Default.AppMonitorHistoryDocument);
            }
        }
        catch
        {
            // Ignore corrupt partition
        }

        return null;
    }

    private void WritePartitionFileUnlocked(string dateKey, AppMonitorHistoryDocument doc, bool compress)
    {
        try
        {
            Directory.CreateDirectory(_partitionDir);
            string basePath = Path.Combine(_partitionDir, $"{PartitionPrefix}{dateKey}.json");
            string targetPath = compress ? basePath + ".gz" : basePath;
            string tmpPath = targetPath + ".tmp";

            using (FileStream fs = new(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
            {
                if (compress)
                {
                    using GZipStream gzip = new(fs, CompressionLevel.Fastest, leaveOpen: false);
                    JsonSerializer.Serialize(gzip, doc, AppMonitorHistoryJsonContext.Default.AppMonitorHistoryDocument);
                }
                else
                {
                    JsonSerializer.Serialize(fs, doc, AppMonitorHistoryJsonContext.Default.AppMonitorHistoryDocument);
                }
            }

            File.Move(tmpPath, targetPath, overwrite: true);

            // If we wrote an uncompressed partition, remove any stale .gz twin for the same day
            if (!compress)
            {
                string staleGz = basePath + ".gz";
                if (File.Exists(staleGz))
                {
                    try { File.Delete(staleGz); } catch { }
                }
            }
        }
        catch
        {
            // Ignore IO errors on read-only filesystems
        }
    }

    private void RecordAppEntryUnlocked(AppTrafficEntry entry, string dateKey, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(entry.AppKey))
        {
            return;
        }

        long currentRx = Math.Max(0L, entry.TotalDownloadBytes);
        long currentTx = Math.Max(0L, entry.TotalUploadBytes);

        long deltaRx;
        long deltaTx;
        if (_lastAppSessionTotals.TryGetValue(entry.AppKey, out var prev))
        {
            deltaRx = currentRx >= prev.DownloadBytes ? currentRx - prev.DownloadBytes : currentRx;
            deltaTx = currentTx >= prev.UploadBytes ? currentTx - prev.UploadBytes : currentTx;
        }
        else
        {
            deltaRx = currentRx;
            deltaTx = currentTx;
        }

        _lastAppSessionTotals[entry.AppKey] = (currentRx, currentTx);

        if (!_hotAppsByKey.TryGetValue(entry.AppKey, out AppHistoryLedgerEntry? ledger))
        {
            if (deltaRx == 0 && deltaTx == 0 && entry.DownloadBps == 0 && entry.UploadBps == 0)
            {
                return;
            }

            ledger = new AppHistoryLedgerEntry
            {
                AppKey = entry.AppKey,
                ProcessName = entry.ProcessName,
                DisplayName = entry.DisplayName,
                ExePath = entry.ExePath,
                Publisher = entry.Publisher
            };
            _hotDoc.Applications.Add(ledger);
            _hotAppsByKey[entry.AppKey] = ledger;
            _isDirty = true;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(entry.ProcessName) && !string.Equals(ledger.ProcessName, entry.ProcessName, StringComparison.Ordinal)) { ledger.ProcessName = entry.ProcessName; _isDirty = true; }
            if (!string.IsNullOrWhiteSpace(entry.DisplayName) && !string.Equals(ledger.DisplayName, entry.DisplayName, StringComparison.Ordinal)) { ledger.DisplayName = entry.DisplayName; _isDirty = true; }
            if (!string.IsNullOrWhiteSpace(entry.ExePath) && !string.Equals(ledger.ExePath, entry.ExePath, StringComparison.Ordinal)) { ledger.ExePath = entry.ExePath; _isDirty = true; }
            if (!string.IsNullOrWhiteSpace(entry.Publisher) && !string.Equals(ledger.Publisher, entry.Publisher, StringComparison.Ordinal)) { ledger.Publisher = entry.Publisher; _isDirty = true; }
        }

        AppDailyBucketRecord? bucket = ledger.DailyBuckets.Count > 0 && string.Equals(ledger.DailyBuckets[0].Date, dateKey, StringComparison.Ordinal)
            ? ledger.DailyBuckets[0]
            : null;
        if (bucket is null)
        {
            if (deltaRx == 0 && deltaTx == 0 && entry.DownloadBps == 0 && entry.UploadBps == 0)
            {
                return;
            }

            bucket = new AppDailyBucketRecord
            {
                Date = dateKey,
                FirstSeenUtc = (entry.FirstSeenUtc != default ? entry.FirstSeenUtc : utcNow).ToString("O", CultureInfo.InvariantCulture),
                LastSeenUtc = (entry.LastSeenUtc != default ? entry.LastSeenUtc : utcNow).ToString("O", CultureInfo.InvariantCulture)
            };
            ledger.DailyBuckets.Add(bucket);
            _isDirty = true;
        }

        if (deltaRx > 0) { bucket.DownloadBytes += deltaRx; _isDirty = true; }
        if (deltaTx > 0) { bucket.UploadBytes += deltaTx; _isDirty = true; }
        if (entry.DownloadBps > bucket.PeakDownloadBps) { bucket.PeakDownloadBps = entry.DownloadBps; _isDirty = true; }
        if (entry.UploadBps > bucket.PeakUploadBps) { bucket.PeakUploadBps = entry.UploadBps; _isDirty = true; }

        DateTime effectiveLast = entry.LastSeenUtc != default ? entry.LastSeenUtc : utcNow;
        if (!TryParseUtc(bucket.LastSeenUtc, out DateTime existingLast) || effectiveLast > existingLast)
        {
            bucket.LastSeenUtc = effectiveLast.ToString("O", CultureInfo.InvariantCulture);
            _isDirty = true;
        }

        if (MergeUniqueStrings(bucket.ProtocolTags, entry.ProtocolTags, int.MaxValue)) _isDirty = true;
        if (MergeUniqueStrings(bucket.ContactedHosts, entry.ContactedHosts, MaxContactedHostsPerBucket)) _isDirty = true;
    }

    private void RecordWebsiteEntryUnlocked(WebsiteTrafficEntry entry, string dateKey, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(entry.EntryKey))
        {
            return;
        }

        long currentRx = Math.Max(0L, entry.DownloadBytes);
        long currentTx = Math.Max(0L, entry.UploadBytes);
        long currentHits = Math.Max(0L, entry.HitCount);

        long deltaRx;
        long deltaTx;
        long deltaHits;
        if (_lastWebsiteSessionTotals.TryGetValue(entry.EntryKey, out var prev))
        {
            deltaRx = currentRx >= prev.DownloadBytes ? currentRx - prev.DownloadBytes : currentRx;
            deltaTx = currentTx >= prev.UploadBytes ? currentTx - prev.UploadBytes : currentTx;
            deltaHits = currentHits >= prev.HitCount ? currentHits - prev.HitCount : currentHits;
        }
        else
        {
            deltaRx = currentRx;
            deltaTx = currentTx;
            deltaHits = currentHits;
        }

        _lastWebsiteSessionTotals[entry.EntryKey] = (currentRx, currentTx, currentHits);

        if (!_hotWebsitesByKey.TryGetValue(entry.EntryKey, out WebsiteHistoryLedgerEntry? ledger))
        {
            if (deltaRx == 0 && deltaTx == 0 && deltaHits == 0)
            {
                return;
            }

            ledger = new WebsiteHistoryLedgerEntry
            {
                EntryKey = entry.EntryKey,
                Domain = entry.Domain,
                ResolvedIp = entry.ResolvedIp,
                ProtocolPort = entry.ProtocolPort,
                SourceHost = entry.SourceHost,
                SourceHostIp = entry.SourceHostIp,
                IsLocalHost = entry.IsLocalHost,
                AppName = entry.AppName,
                IsSinkholed = entry.IsSinkholed
            };
            _hotDoc.Websites.Add(ledger);
            _hotWebsitesByKey[entry.EntryKey] = ledger;
            _isDirty = true;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(entry.ResolvedIp) && !string.Equals(ledger.ResolvedIp, entry.ResolvedIp, StringComparison.Ordinal)) { ledger.ResolvedIp = entry.ResolvedIp; _isDirty = true; }
            if (!string.IsNullOrWhiteSpace(entry.SourceHost) && !string.Equals(ledger.SourceHost, entry.SourceHost, StringComparison.Ordinal)) { ledger.SourceHost = entry.SourceHost; _isDirty = true; }
            if (!string.IsNullOrWhiteSpace(entry.AppName) && !string.Equals(ledger.AppName, entry.AppName, StringComparison.Ordinal)) { ledger.AppName = entry.AppName; _isDirty = true; }
            if (ledger.IsSinkholed != entry.IsSinkholed) { ledger.IsSinkholed = entry.IsSinkholed; _isDirty = true; }
        }

        WebsiteDailyBucketRecord? bucket = ledger.DailyBuckets.Count > 0 && string.Equals(ledger.DailyBuckets[0].Date, dateKey, StringComparison.Ordinal)
            ? ledger.DailyBuckets[0]
            : null;
        if (bucket is null)
        {
            if (deltaRx == 0 && deltaTx == 0 && deltaHits == 0)
            {
                return;
            }

            bucket = new WebsiteDailyBucketRecord
            {
                Date = dateKey,
                LastSeenUtc = (entry.LastSeenUtc != default ? entry.LastSeenUtc : utcNow).ToString("O", CultureInfo.InvariantCulture)
            };
            ledger.DailyBuckets.Add(bucket);
            _isDirty = true;
        }

        if (deltaRx > 0) { bucket.DownloadBytes += deltaRx; _isDirty = true; }
        if (deltaTx > 0) { bucket.UploadBytes += deltaTx; _isDirty = true; }
        if (deltaHits > 0) { bucket.HitCount += deltaHits; _isDirty = true; }

        DateTime effectiveLast = entry.LastSeenUtc != default ? entry.LastSeenUtc : utcNow;
        if (!TryParseUtc(bucket.LastSeenUtc, out DateTime existingLast) || effectiveLast > existingLast)
        {
            bucket.LastSeenUtc = effectiveLast.ToString("O", CultureInfo.InvariantCulture);
            _isDirty = true;
        }
    }

    private static bool MergeUniqueStrings(List<string> target, IReadOnlyList<string> incoming, int maxCount)
    {
        if (incoming.Count == 0 || target.Count >= maxCount)
        {
            return false;
        }

        bool added = false;
        foreach (string item in incoming)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            if (!target.Contains(item, StringComparer.OrdinalIgnoreCase))
            {
                target.Add(item);
                added = true;
                if (target.Count >= maxCount) break;
            }
        }

        return added;
    }

    private static bool TryParsePartitionFileDate(string filePath, out DateOnly date)
    {
        string fileName = Path.GetFileName(filePath);
        if (!fileName.StartsWith(PartitionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            date = default;
            return false;
        }

        ReadOnlySpan<char> span = fileName.AsSpan(PartitionPrefix.Length);
        if (span.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase))
        {
            span = span[..^8];
        }
        else if (span.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            span = span[..^5];
        }
        else
        {
            date = default;
            return false;
        }

        return DateOnly.TryParseExact(span, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool TryParseBucketDate(string dateStr, out DateOnly date) =>
        DateOnly.TryParseExact(dateStr, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryParseUtc(string iso, out DateTime utc) =>
        DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out utc);

    private sealed class AppAggregateBuilder
    {
        public string AppKey { get; }
        public string ProcessName { get; private set; }
        public string DisplayName { get; private set; }
        public string ExePath { get; private set; }
        public string Publisher { get; private set; }

        private long _totalRx;
        private long _totalTx;
        private DateTime _firstSeen = DateTime.MaxValue;
        private DateTime _lastSeen = DateTime.MinValue;
        private HashSet<string>? _tags;
        private HashSet<string>? _hosts;

        public AppAggregateBuilder(AppHistoryLedgerEntry ledger)
        {
            AppKey = ledger.AppKey;
            ProcessName = ledger.ProcessName;
            DisplayName = ledger.DisplayName;
            ExePath = ledger.ExePath;
            Publisher = ledger.Publisher;
        }

        public void UpdateMetadata(AppHistoryLedgerEntry ledger)
        {
            if (!string.IsNullOrWhiteSpace(ledger.ProcessName)) ProcessName = ledger.ProcessName;
            if (!string.IsNullOrWhiteSpace(ledger.DisplayName)) DisplayName = ledger.DisplayName;
            if (!string.IsNullOrWhiteSpace(ledger.ExePath)) ExePath = ledger.ExePath;
            if (!string.IsNullOrWhiteSpace(ledger.Publisher)) Publisher = ledger.Publisher;
        }

        public void MergeBucket(AppDailyBucketRecord bucket)
        {
            _totalRx += bucket.DownloadBytes;
            _totalTx += bucket.UploadBytes;

            if (TryParseUtc(bucket.FirstSeenUtc, out DateTime bFirst) && bFirst < _firstSeen)
            {
                _firstSeen = bFirst;
            }

            if (TryParseUtc(bucket.LastSeenUtc, out DateTime bLast) && bLast > _lastSeen)
            {
                _lastSeen = bLast;
            }

            if (bucket.ProtocolTags.Count > 0)
            {
                _tags ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string tag in bucket.ProtocolTags)
                {
                    if (!string.IsNullOrWhiteSpace(tag)) _tags.Add(tag);
                }
            }

            if (bucket.ContactedHosts.Count > 0)
            {
                _hosts ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string host in bucket.ContactedHosts)
                {
                    if (!string.IsNullOrWhiteSpace(host) && _hosts.Count < MaxContactedHostsPerBucket)
                    {
                        _hosts.Add(host);
                    }
                }
            }
        }

        public AppTrafficEntry Build()
        {
            DateTime first = _firstSeen == DateTime.MaxValue ? DateTime.UtcNow : _firstSeen;
            DateTime last = _lastSeen == DateTime.MinValue ? first : _lastSeen;

            return new AppTrafficEntry(
                AppKey: AppKey,
                ProcessId: 0,
                ProcessName: ProcessName,
                DisplayName: DisplayName,
                ExePath: ExePath,
                Publisher: Publisher,
                Icon: null,
                DownloadBps: 0,
                UploadBps: 0,
                TotalDownloadBytes: _totalRx,
                TotalUploadBytes: _totalTx,
                ProtocolTags: _tags is not null ? _tags.ToList() : [],
                ContactedHosts: _hosts is not null ? _hosts.ToList() : [],
                ActiveConnections: 0,
                IsNewFirstAccess: false,
                IsFirewallBlocked: false,
                FirstSeenUtc: first,
                LastSeenUtc: last);
        }
    }

    private sealed class WebsiteAggregateBuilder
    {
        public string EntryKey { get; }
        public string Domain { get; }
        public string ProtocolPort { get; }
        public string SourceHostIp { get; }
        public bool IsLocalHost { get; }

        private string _resolvedIp;
        private string _sourceHost;
        private string _appName;
        private bool _isSinkholed;
        private long _totalRx;
        private long _totalTx;
        private long _totalHits;
        private DateTime _lastSeen = DateTime.MinValue;

        public WebsiteAggregateBuilder(WebsiteHistoryLedgerEntry ledger)
        {
            EntryKey = ledger.EntryKey;
            Domain = ledger.Domain;
            ProtocolPort = ledger.ProtocolPort;
            SourceHostIp = ledger.SourceHostIp;
            IsLocalHost = ledger.IsLocalHost;
            _resolvedIp = ledger.ResolvedIp;
            _sourceHost = ledger.SourceHost;
            _appName = ledger.AppName;
            _isSinkholed = ledger.IsSinkholed;
        }

        public void UpdateMetadata(WebsiteHistoryLedgerEntry ledger)
        {
            if (!string.IsNullOrWhiteSpace(ledger.ResolvedIp)) _resolvedIp = ledger.ResolvedIp;
            if (!string.IsNullOrWhiteSpace(ledger.SourceHost)) _sourceHost = ledger.SourceHost;
            if (!string.IsNullOrWhiteSpace(ledger.AppName)) _appName = ledger.AppName;
            _isSinkholed = ledger.IsSinkholed;
        }

        public void MergeBucket(WebsiteDailyBucketRecord bucket)
        {
            _totalRx += bucket.DownloadBytes;
            _totalTx += bucket.UploadBytes;
            _totalHits += bucket.HitCount;

            if (TryParseUtc(bucket.LastSeenUtc, out DateTime bLast) && bLast > _lastSeen)
            {
                _lastSeen = bLast;
            }
        }

        public WebsiteTrafficEntry Build() => new(
            EntryKey: EntryKey,
            Domain: Domain,
            ResolvedIp: _resolvedIp,
            ProtocolPort: ProtocolPort,
            SourceHost: _sourceHost,
            SourceHostIp: SourceHostIp,
            IsLocalHost: IsLocalHost,
            AppName: _appName,
            DownloadBytes: _totalRx,
            UploadBytes: _totalTx,
            HitCount: _totalHits,
            LastSeenUtc: _lastSeen == DateTime.MinValue ? DateTime.UtcNow : _lastSeen,
            IsSinkholed: _isSinkholed);
    }
}
