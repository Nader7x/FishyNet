using System.Diagnostics;
using FishyNet.Core;
using FishyNet.Core.Packets;
using FishyNet.Features;
using Xunit;

namespace FishyNet.Tests;

public sealed class V35ShapingAndBufferbloatTests
{
    [Fact]
    public void SoftQuotaFallback_ThrottlesInsteadOfHardBlocking_WhenConfigured()
    {
        Ipv4Address.TryParse("192.168.1.50", out Ipv4Address ip);
        var mac = MacAddress.FromBytes([0x01, 0x02, 0x03, 0x04, 0x05, 0x06]);
        var dev = new NetworkDevice(ip, mac)
        {
            DailyQuotaBytes = 1_000_000,
            IsQuotaExceeded = true
        };

        long ts = Stopwatch.GetTimestamp();

        // Hard-block mode (default: fallback caps == 0)
        Assert.False(dev.IsSoftQuotaActive);
        Assert.False(dev.TryAllowDownloadPacket(1400, ts, ProtocolKind.HttpTls));

        // Soft-quota fallback mode (128 KB/s down, 32 KB/s up)
        dev.QuotaFallbackDownloadKBps = 128;
        dev.QuotaFallbackUploadKBps = 32;
        Assert.True(dev.IsSoftQuotaActive);
        Assert.True(dev.TryAllowDownloadPacket(1400, ts, ProtocolKind.HttpTls));
    }

    [Fact]
    public void UploadLimiter_PrioritizesSmallTcpAckDnsAndIcmpPackets()
    {
        Ipv4Address.TryParse("192.168.1.51", out Ipv4Address ip);
        var mac = MacAddress.FromBytes([0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F]);
        var dev = new NetworkDevice(ip, mac)
        {
            UploadCapKBps = 1 // Very tight 1 KB/s upload cap
        };

        long ts = Stopwatch.GetTimestamp();

        // Exhaust the bucket's initial burst with large upload frames
        for (int i = 0; i < 60; i++)
        {
            dev.TryAllowUploadPacket(1400, ts, ProtocolKind.HttpTls);
        }
        Assert.False(dev.TryAllowUploadPacket(1400, ts, ProtocolKind.HttpTls));

        // Small TCP ACK (66B), DNS query (74B), and ICMP ping (74B) MUST still pass immediately
        Assert.True(dev.TryAllowUploadPacket(66, ts, ProtocolKind.Tcp));
        Assert.True(dev.TryAllowUploadPacket(74, ts, ProtocolKind.Dns));
        Assert.True(dev.TryAllowUploadPacket(74, ts, ProtocolKind.Icmp));
    }

    [Fact]
    public void ComputeBufferbloatReport_GradesCleanAndCongestedConnectionsAccurately()
    {
        BufferbloatReport clean = NetworkToolsService.ComputeBufferbloatReport(
            gatewayRttsMs: [2, 2, 3, 2, 2],
            wanRttsMs: [18, 19, 18, 20, 19]);

        Assert.Equal("A+", clean.Grade);
        Assert.Equal(0.0, clean.WanLossPct);
        Assert.InRange(clean.RecommendedGamingThresholdMs, 35, 60);

        BufferbloatReport bloated = NetworkToolsService.ComputeBufferbloatReport(
            gatewayRttsMs: [4, 25, 6, 40, 8],
            wanRttsMs: [22, 180, -1, 210, 45]);

        Assert.Equal("D", bloated.Grade);
        Assert.True(bloated.WanLossPct > 0);
        Assert.True(bloated.WanJitterMs > 50);
    }

    [Fact]
    public void DomainMatcher_SuffixTrieMatchesSubdomainsWithZeroAllocations()
    {
        var matcher = new DomainMatcher();
        matcher.SetRules(["*.doubleclick.net", "ads.example.com", "tracker.io."]);

        Assert.True(matcher.IsMatch("doubleclick.net"));
        Assert.True(matcher.IsMatch("ad.g.doubleclick.net"));
        Assert.True(matcher.IsMatch("sub.ads.example.com."));
        Assert.True(matcher.IsMatch("TRACKER.IO"));

        // Must NOT match partial label suffixes
        Assert.False(matcher.IsMatch("notdoubleclick.net"));
        Assert.False(matcher.IsMatch("myads.example.com"));
        Assert.False(matcher.IsMatch("example.com"));

        // Zero-allocation hot-path check
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            matcher.IsMatch("ad.g.doubleclick.net");
            matcher.IsMatch("www.github.com");
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, after - before);

        matcher.Remove("ads.example.com");
        Assert.False(matcher.IsMatch("sub.ads.example.com"));
    }
}
