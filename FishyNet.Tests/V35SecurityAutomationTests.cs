using System.IO;
using System.IO.Compression;
using FishyNet.Core;
using FishyNet.Core.Diagnostics;
using FishyNet.Core.Packets;
using FishyNet.Features;
using Xunit;

namespace FishyNet.Tests;

public sealed class V35SecurityAutomationTests
{
    [Fact]
    public void DnsBlocklistService_BlocksEnabledPacks_RespectsTempAllow_AndReportsReason()
    {
        var svc = new DnsBlocklistService();
        svc.SetPackEnabled("ads_trackers", true);
        svc.SetPackEnabled("social_media", true);

        Assert.True(svc.TryCheckBlocked("ad.doubleclick.net", out string reason));
        Assert.Contains("Ads & Trackers", reason);

        Assert.True(svc.TryCheckBlocked("v16.tiktokcdn.com", out string socialReason));
        Assert.Contains("Social Media", socialReason);

        Assert.False(svc.TryCheckBlocked("github.com", out _));

        // Temporary 15-minute allowlist bypasses the block
        DateTime now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        svc.AllowTemporarily("v16.tiktokcdn.com", TimeSpan.FromMinutes(15), now);
        Assert.False(svc.TryCheckBlocked("v16.tiktokcdn.com", out _, now.AddMinutes(10)));
        Assert.True(svc.TryCheckBlocked("v16.tiktokcdn.com", out _, now.AddMinutes(16)));
    }

    [Fact]
    public async Task DeviceRegistry_RaisesIpConflictAlert_WhenDistinctMacClaimsSameIp()
    {
        var registry = new DeviceRegistry();
        Ipv4Address.TryParse("192.168.1.99", out Ipv4Address sharedIp);
        var mac1 = MacAddress.FromBytes([0x11, 0x22, 0x33, 0x44, 0x55, 0x66]);
        var mac2 = MacAddress.FromBytes([0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]);

        registry.RegisterOrUpdateDevice(sharedIp, mac1);
        registry.RegisterOrUpdateDevice(sharedIp, mac2);

        bool sawConflictAlert = false;
        while (registry.Events.TryRead(out NetworkEvent? ev))
        {
            if (ev is not null &&
                ev.Kind == NetworkEventKind.ArpSecurityAlert &&
                ev.SecurityAlert is not null &&
                ev.SecurityAlert.Description.Contains("IP Conflict", StringComparison.OrdinalIgnoreCase))
            {
                sawConflictAlert = true;
            }
        }

        Assert.True(sawConflictAlert);
        await Task.CompletedTask;
    }

    [Fact]
    public void IspDataCapTracker_ComputesCycleBurnRateAndProjectedExhaustion()
    {
        var today = new DateOnly(2026, 12, 10);
        // 10 days into billing cycle starting day 1; used 150 GB of 200 GB cap => 15 GB/day burn => hits cap in ~3 days (Dec 13)
        long usedBytes = 150L * 1024L * 1024L * 1024L;
        IspDataCapForecast forecast = IspDataCapTracker.ComputeForecast(usedBytes, monthlyCapGB: 200, cycleStartDay: 1, today);

        Assert.True(forecast.IsEnabled);
        Assert.Equal(new DateOnly(2026, 12, 1), forecast.CycleStart);
        Assert.Equal(new DateOnly(2026, 12, 31), forecast.CycleEnd);
        Assert.Equal(75.0, forecast.UsedPercent);
        Assert.Equal(75, forecast.AlertThresholdLevel);
        Assert.NotNull(forecast.ProjectedExhaustionDate);
        Assert.True(forecast.ProjectedExhaustionDate <= forecast.CycleEnd);
        Assert.Contains("ISP Cap:", forecast.SummaryText);
    }

    [Fact]
    public void SettingsBackupService_RoundtripsPreferencesAndCreatesDiagnosticsZip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"fishynet_backup_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string backupPath = Path.Combine(tempDir, "backup.json");
            var prefs = new AppPreferences
            {
                ThemePaletteId = "arctic_frost",
                IntruderGuardEnabled = true,
                IspMonthlyCapGB = 500,
                IspBillingCycleStartDay = 5,
                EnabledBlocklistPacks = ["ads_trackers", "malware_phishing"]
            };

            SettingsBackupService.ExportSettingsBackup(prefs, backupPath);
            AppPreferences? restored = SettingsBackupService.ImportSettingsBackup(backupPath);

            Assert.NotNull(restored);
            Assert.Equal("arctic_frost", restored.ThemePaletteId);
            Assert.True(restored.IntruderGuardEnabled);
            Assert.Equal(500, restored.IspMonthlyCapGB);
            Assert.Equal(2, restored.EnabledBlocklistPacks.Count);

            string zipPath = Path.Combine(tempDir, "diag.zip");
            var snap = new PerformanceSnapshot(400, 175, 15, 20, 1234, 1200, 10000, 10, 5, 4);
            SettingsBackupService.CreateDiagnosticsZip(zipPath, snap, "Npcap 1.80", "Wi-Fi", ["Line 1", "Line 2"]);

            Assert.True(File.Exists(zipPath));
            using var zip = ZipFile.OpenRead(zipPath);
            Assert.Contains(zip.Entries, e => e.Name == "diagnostics.txt");
            Assert.Contains(zip.Entries, e => e.Name == "recent-logs.txt");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CompanionWebServer_EnforcesPinAuthorization()
    {
        using var server = new CompanionWebServer(
            () => new CompanionStatusPayload("3.5.0", true, false, "10 MB/s", "2 MB/s", 5, 1, 0),
            () => { },
            () => { });

        // Before Start(), PIN is empty and must reject everything
        Assert.False(server.IsPinAuthorized("123456"));
        Assert.False(server.IsPinAuthorized(""));
    }
}
