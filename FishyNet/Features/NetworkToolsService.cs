using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using FishyNet.Core;
using FishyNet.Core.Packets;

namespace FishyNet.Features;

public sealed record BufferbloatReport(
    double GatewayAvgMs,
    double GatewayJitterMs,
    double GatewayLossPct,
    double WanAvgMs,
    double WanMaxMs,
    double WanJitterMs,
    double WanLossPct,
    string Grade,
    int RecommendedGamingThresholdMs,
    string SummaryText);

/// <summary>
/// Provides active network utility tools: continuous ICMP Ping latency monitoring,
/// dual-target Gateway vs WAN Bufferbloat diagnostics, and Wake-on-LAN (WoL) 102-byte Magic Packet broadcasting.
/// </summary>
public sealed class NetworkToolsService
{
    private static readonly Ipv4Address DefaultWanProbeTarget = Ipv4Address.FromBytes([1, 1, 1, 1]);

    public static async Task<BufferbloatReport> RunBufferbloatProbeAsync(
        Ipv4Address gatewayIp,
        int sampleCount = 10,
        CancellationToken ct = default)
    {
        int count = Math.Clamp(sampleCount, 3, 20);
        int[] gwSamples = new int[count];
        int[] wanSamples = new int[count];

        for (int i = 0; i < count; i++)
        {
            if (ct.IsCancellationRequested) break;

            Task<int> gwTask = gatewayIp.IsZero ? Task.FromResult(-1) : MeasurePingLatencyAsync(gatewayIp, 1000);
            Task<int> wanTask = MeasurePingLatencyAsync(DefaultWanProbeTarget, 1000);

            await Task.WhenAll(gwTask, wanTask).ConfigureAwait(false);
            gwSamples[i] = gwTask.Result;
            wanSamples[i] = wanTask.Result;

            if (i < count - 1)
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
            }
        }

        return ComputeBufferbloatReport(gwSamples, wanSamples);
    }

    public static BufferbloatReport ComputeBufferbloatReport(
        ReadOnlySpan<int> gatewayRttsMs,
        ReadOnlySpan<int> wanRttsMs)
    {
        (double gwAvg, _, double gwJitter, double gwLoss) = ComputeStats(gatewayRttsMs);
        (double wanAvg, double wanMax, double wanJitter, double wanLoss) = ComputeStats(wanRttsMs);

        string grade = (wanJitter, wanLoss) switch
        {
            (<= 5.0, <= 0.0) when wanAvg <= 35.0 => "A+",
            (<= 12.0, <= 1.0) when wanAvg <= 60.0 => "A",
            (<= 25.0, <= 2.0) => "B",
            (<= 50.0, <= 5.0) => "C",
            _ => "D"
        };

        int recommendedThreshold = gwAvg > 0
            ? (int)Math.Clamp(Math.Round((gwAvg * 2.5) + 25.0), 35, 150)
            : 60;

        string summary =
            $"Grade {grade} · GW {gwAvg:F1} ms (±{gwJitter:F1} ms, {gwLoss:F0}% loss) · " +
            $"WAN {wanAvg:F1} ms (max {wanMax:F0} ms, ±{wanJitter:F1} ms, {wanLoss:F0}% loss) · " +
            $"Suggested Gaming Guard: {recommendedThreshold} ms";

        return new BufferbloatReport(
            Math.Round(gwAvg, 1),
            Math.Round(gwJitter, 1),
            Math.Round(gwLoss, 1),
            Math.Round(wanAvg, 1),
            Math.Round(wanMax, 1),
            Math.Round(wanJitter, 1),
            Math.Round(wanLoss, 1),
            grade,
            recommendedThreshold,
            summary);
    }

    private static (double Avg, double Max, double Jitter, double LossPct) ComputeStats(ReadOnlySpan<int> samples)
    {
        if (samples.IsEmpty) return (0, 0, 0, 100);

        int ok = 0;
        long sum = 0;
        int max = 0;
        int prev = -1;
        long jitterSum = 0;
        int jitterPairs = 0;

        for (int i = 0; i < samples.Length; i++)
        {
            int v = samples[i];
            if (v >= 0)
            {
                ok++;
                sum += v;
                if (v > max) max = v;
                if (prev >= 0)
                {
                    jitterSum += Math.Abs(v - prev);
                    jitterPairs++;
                }
                prev = v;
            }
        }

        double lossPct = ((samples.Length - ok) * 100.0) / samples.Length;
        double avg = ok > 0 ? (double)sum / ok : 0;
        double jitter = jitterPairs > 0 ? (double)jitterSum / jitterPairs : 0;
        return (avg, max, jitter, lossPct);
    }
    public static async Task<int> MeasurePingLatencyAsync(Ipv4Address targetIp, int timeoutMs = 1200)
    {
        if (targetIp.IsZero) return -1;

        try
        {
            using var ping = new Ping();
            PingReply reply = await ping.SendPingAsync(targetIp.ToIPAddress(), timeoutMs).ConfigureAwait(false);
            if (reply.Status == IPStatus.Success)
            {
                return (int)Math.Max(1L, reply.RoundtripTime);
            }
        }
        catch
        {
            // Host blocks ICMP or unreachable
        }

        return -1;
    }

    public static async Task SweepDeviceLatenciesAsync(IEnumerable<NetworkDevice> devices, CancellationToken ct)
    {
        var tasks = new List<Task>();
        foreach (NetworkDevice device in devices)
        {
            if (ct.IsCancellationRequested) break;
            if (device.IsLocalHost)
            {
                device.PingRttMs = 0;
                continue;
            }

            tasks.Add(Task.Run(async () =>
            {
                int rtt = await MeasurePingLatencyAsync(device.Ip, 1000).ConfigureAwait(false);
                if (rtt >= 0)
                {
                    device.PingRttMs = rtt;
                }
            }, ct));
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation
        }
    }

    public static async Task<bool> SendWakeOnLanAsync(MacAddress targetMac)
    {
        if (targetMac.IsZero || targetMac.IsBroadcast) return false;

        byte[] magicPacket = new byte[PacketPrimitives.WakeOnLanPayloadLength];
        PacketPrimitives.WriteWakeOnLanMagicPacket(magicPacket, targetMac);

        try
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            await udp.SendAsync(magicPacket, magicPacket.Length, new IPEndPoint(IPAddress.Broadcast, 9)).ConfigureAwait(false);
            await udp.SendAsync(magicPacket, magicPacket.Length, new IPEndPoint(IPAddress.Broadcast, 7)).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
