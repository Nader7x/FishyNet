using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FishyNet.Core.Diagnostics;

namespace FishyNet.Features;

/// <summary>
/// Exports/imports versioned FishyNet settings backups (nicknames, device profiles, schedules,
/// blocklists, ISP cap, theme) and generates anonymized Diagnostics Zip bundles for issue triage.
/// </summary>
public static class SettingsBackupService
{
    public static void ExportSettingsBackup(AppPreferences preferences, string destinationPath)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = destinationPath + ".tmp";
        using (FileStream fs = new(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192))
        {
            JsonSerializer.Serialize(fs, preferences, ProfileStoreJsonContext.Default.AppPreferences);
        }
        File.Move(tmpPath, destinationPath, overwrite: true);
    }

    public static AppPreferences? ImportSettingsBackup(string sourcePath)
    {
        if (!File.Exists(sourcePath)) return null;

        using FileStream fs = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192);
        AppPreferences? loaded = JsonSerializer.Deserialize(fs, ProfileStoreJsonContext.Default.AppPreferences);
        if (loaded is null) return null;

        loaded.Devices ??= [];
        loaded.GlobalBlockedDomains ??= [];
        loaded.BlockedAppPaths ??= [];
        loaded.SmartRules ??= [];
        loaded.EnabledBlocklistPacks ??= [];
        return loaded;
    }

    public static void CreateDiagnosticsZip(
        string destinationZipPath,
        PerformanceSnapshot? telemetry,
        string npcapVersion,
        string adapterName,
        IEnumerable<string>? recentLogs = null)
    {
        string? dir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(destinationZipPath))
        {
            File.Delete(destinationZipPath);
        }

        using FileStream zipStream = new(destinationZipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);

        var summary = new StringBuilder();
        summary.AppendLine($"FishyNet Diagnostics Bundle — {DateTime.UtcNow:O}");
        summary.AppendLine($"App Version: {UpdateCheckerService.GetCurrentVersion()}");
        summary.AppendLine($"OS: {Environment.OSVersion}");
        summary.AppendLine($".NET Runtime: {Environment.Version}");
        summary.AppendLine($"Npcap: {npcapVersion}");
        summary.AppendLine($"Adapter: {adapterName}");

        if (telemetry.HasValue)
        {
            PerformanceSnapshot s = telemetry.Value;
            summary.AppendLine();
            summary.AppendLine("--- Telemetry Snapshot ---");
            summary.AppendLine($"Private MB: {s.PrivateMb:F1}");
            summary.AppendLine($"Working Set MB: {s.WorkingSetMb:F1}");
            summary.AppendLine($"GC Heap MB: {s.GcHeapMb:F1} (Committed: {s.GcCommittedMb:F1})");
            summary.AppendLine($"UI Tick us: {s.LastTickUs}");
            summary.AppendLine($"History Flush us: {s.LastFlushUs}");
            summary.AppendLine($"Packets Processed: {s.PacketsProcessed}");
            summary.AppendLine($"Tracked Apps: {s.TrackedApps}, Websites: {s.TrackedWebsites}");
        }

        ZipArchiveEntry summaryEntry = archive.CreateEntry("diagnostics.txt", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(summaryEntry.Open(), Encoding.UTF8))
        {
            writer.Write(summary.ToString());
        }

        if (recentLogs is not null)
        {
            ZipArchiveEntry logEntry = archive.CreateEntry("recent-logs.txt", CompressionLevel.Optimal);
            using var writer = new StreamWriter(logEntry.Open(), Encoding.UTF8);
            foreach (string line in recentLogs)
            {
                writer.WriteLine(line);
            }
        }
    }
}
