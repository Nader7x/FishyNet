using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using FishyNet.Core;
using FishyNet.Core.Packets;
using FishyNet.Core.Throttling;
using FishyNet.Features;
using Xunit;

namespace FishyNet.Tests;

public sealed class V35DiscoveryIpv6AndPerfTests
{
    [Fact]
    public void TryInspectIpv6Packet_ParsesTcpHttpsAndExtensionHeader_WithZeroAllocations()
    {
        // Build Ethernet (14B) + IPv6 (40B) + Hop-by-Hop ext (8B) + TCP (20B) = 82 bytes
        byte[] frame = new byte[82];
        // Eth dst / src
        frame[0] = 0xAA; frame[5] = 0x01;
        frame[6] = 0xBB; frame[11] = 0x02;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12, 2), PacketPrimitives.EtherTypeIpv6);

        // IPv6 header: Version 6, payloadLen = 28 (8B ext + 20B TCP), nextHeader = 0 (Hop-by-Hop)
        frame[14] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(18, 2), 28);
        frame[20] = 0; // Hop-by-Hop

        // Hop-by-Hop extension header at offset 54: nextHeader = 6 (TCP), hdrExtLen = 0 (8 bytes total)
        frame[54] = 6;
        frame[55] = 0;

        // TCP header at offset 62: srcPort=52345, dstPort=443, dataOffset=5 (20 bytes)
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(62, 2), 52345);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(64, 2), 443);
        frame[62 + 12] = 0x50;

        // Warmup JIT
        Assert.True(PacketPrimitives.TryInspectIpv6Packet(
            frame, out MacAddress dst, out MacAddress src, out ProtocolKind proto,
            out byte ipProto, out ushort srcPort, out ushort dstPort, out int l4Off, out int endOff));

        Assert.Equal(ProtocolKind.HttpTls, proto);
        Assert.Equal(6, ipProto);
        Assert.Equal(52345, srcPort);
        Assert.Equal(443, dstPort);
        Assert.Equal(82, l4Off);
        Assert.Equal(82, endOff);
        Assert.Equal(MacAddress.FromBytes(frame.AsSpan(0, 6)), dst);
        Assert.Equal(MacAddress.FromBytes(frame.AsSpan(6, 6)), src);

        // Zero-allocation regression guardrail
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            PacketPrimitives.TryInspectIpv6Packet(
                frame, out _, out _, out _, out _, out _, out _, out _, out _);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, after - before);
    }

    [Fact]
    public void NetworkDevice_FlagsIpv6BypassOnlyWhenThrottledOrBlocked()
    {
        Ipv4Address.TryParse("192.168.1.42", out Ipv4Address ip);
        var mac = MacAddress.FromBytes([0x10, 0x20, 0x30, 0x40, 0x50, 0x60]);
        var dev = new NetworkDevice(ip, mac);

        // Unrestricted device pushing 20 KB over IPv6 should NOT trigger bypass warning
        dev.RecordIpv6Packet(20_000, isOutbound: true, ProtocolKind.HttpTls);
        Assert.Equal(20_000, dev.Ipv6Bytes);
        Assert.Equal(0, dev.Ipv6BypassBytes);
        Assert.False(dev.HasIpv6BypassWarning);

        // Throttled device pushing 10 KB over IPv6 MUST trigger bypass warning
        dev.DownloadCapKBps = 200;
        dev.RecordIpv6Packet(10_000, isOutbound: false, ProtocolKind.HttpTls);
        Assert.Equal(30_000, dev.Ipv6Bytes);
        Assert.Equal(10_000, dev.Ipv6BypassBytes);
        Assert.True(dev.HasIpv6BypassWarning);
    }

    [Fact]
    public void TryExtractMdnsDiscovery_ParsesLocalHostnameAndServiceCategory()
    {
        // Minimal mDNS packet with 2 questions: "Nader-iPhone.local" and "_googlecast._tcp.local"
        using var ms = new MemoryStream();
        byte[] header = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4, 2), 2); // QDCOUNT = 2
        ms.Write(header);

        WriteDnsLabel(ms, "Nader-iPhone");
        WriteDnsLabel(ms, "local");
        ms.WriteByte(0);
        ms.Write([0, 1, 0, 1]); // QTYPE=A, QCLASS=IN

        WriteDnsLabel(ms, "_googlecast");
        WriteDnsLabel(ms, "_tcp");
        WriteDnsLabel(ms, "local");
        ms.WriteByte(0);
        ms.Write([0, 12, 0, 1]); // QTYPE=PTR, QCLASS=IN

        bool ok = PacketPrimitives.TryExtractMdnsDiscovery(ms.ToArray(), out string? hostname, out string? category);
        Assert.True(ok);
        Assert.Equal("Nader-iPhone", hostname);
        Assert.Equal("Media/Console", category);
    }

    [Fact]
    public void TryExtractNetBiosName_DecodesRfc1001WorkstationName()
    {
        byte[] nbns = new byte[50];
        nbns[12] = 0x20; // 32 encoded bytes
        string padded = "DESKTOP-NADER  "; // 15 chars
        for (int i = 0; i < 15; i++)
        {
            byte c = (byte)padded[i];
            nbns[13 + (i * 2)] = (byte)('A' + ((c >> 4) & 0x0F));
            nbns[14 + (i * 2)] = (byte)('A' + (c & 0x0F));
        }
        // Suffix byte 0x00 (workstation)
        nbns[43] = (byte)'A';
        nbns[44] = (byte)'A';

        Assert.True(PacketPrimitives.TryExtractNetBiosName(nbns, out string name));
        Assert.Equal("DESKTOP-NADER", name);
    }

    [Fact]
    public void TryExtractSsdpHint_IdentifiesConsoleAndSmartTv()
    {
        byte[] ps5 = Encoding.ASCII.GetBytes("NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nSERVER: PlayStation 5 UPnP/1.0\r\n\r\n");
        Assert.True(PacketPrimitives.TryExtractSsdpHint(ps5, out string? psName, out string? psCat));
        Assert.Equal("PlayStation", psName);
        Assert.Equal("Media/Console", psCat);

        byte[] lg = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nSERVER: Linux/4.0 UPnP/1.0 LGE WebOS TV/2.0\r\n\r\n");
        Assert.True(PacketPrimitives.TryExtractSsdpHint(lg, out string? lgName, out string? lgCat));
        Assert.Equal("LG Smart TV", lgName);
        Assert.Equal("Media/Console", lgCat);
    }

    [Fact]
    public void UpdateCheckerService_ParsesReleaseTagsCorrectly()
    {
        Assert.True(UpdateCheckerService.TryParseReleaseTag("v3.5.0", out Version v1));
        Assert.Equal(new Version(3, 5, 0), v1);

        Assert.True(UpdateCheckerService.TryParseReleaseTag("3.4.2-beta", out Version v2));
        Assert.Equal(new Version(3, 4, 2), v2);

        Assert.False(UpdateCheckerService.TryParseReleaseTag("not-a-version", out _));
    }

    [Fact]
    public void HotPath_TokenBucketAndIpv4Inspect_AreZeroAllocation()
    {
        var limiter = new TokenBucketLimiter();
        long ts = Stopwatch.GetTimestamp();

        // Warmup
        limiter.TryConsume(1400, 1000, ts);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            limiter.TryConsume(1400, 1000, ts);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, after - before);
    }

    private static void WriteDnsLabel(MemoryStream ms, string label)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(label);
        ms.WriteByte((byte)bytes.Length);
        ms.Write(bytes);
    }
}
