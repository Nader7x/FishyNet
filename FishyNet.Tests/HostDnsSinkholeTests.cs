using System.IO;
using FishyNet.Core;
using FishyNet.Core.Packets;
using FishyNet.Features;
using FishyNet.ViewModels;
using Xunit;

namespace FishyNet.Tests;

public sealed class HostDnsSinkholeTests
{
    [Fact]
    public void HostsFileSinkholeService_PreservesExistingContent_UpdatesIdempotently_AndRemovesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "FishyNet_HostsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string hostsFile = Path.Combine(tempDir, "hosts");

        try
        {
            string original = "# Custom user entry" + Environment.NewLine + "127.0.0.1 my.local.dev" + Environment.NewLine;
            File.WriteAllText(hostsFile, original);

            var service = new HostsFileSinkholeService(hostsFile, flushDnsOnChange: false);

            // 1. Apply initial domains (apex domain should also get www. entry; invalid entries rejected)
            HostsSinkholeResult r1 = service.ApplyBlockedDomains(["tiktok.com", "ads.example.com", "bad domain!!", "localhost"]);
            Assert.True(r1.Success);
            Assert.Equal(3, r1.EntryCount); // ads.example.com, tiktok.com, www.tiktok.com

            string content1 = File.ReadAllText(hostsFile);
            Assert.Contains("127.0.0.1 my.local.dev", content1);
            Assert.Contains(HostsFileSinkholeService.BeginMarker, content1);
            Assert.Contains("0.0.0.0 tiktok.com", content1);
            Assert.Contains("0.0.0.0 www.tiktok.com", content1);
            Assert.Contains("0.0.0.0 ads.example.com", content1);
            Assert.DoesNotContain("bad domain", content1);
            Assert.DoesNotContain("0.0.0.0 localhost", content1);

            // 2. Re-apply updated list — must replace block cleanly without duplicate markers
            HostsSinkholeResult r2 = service.ApplyBlockedDomains(["reddit.com"]);
            Assert.True(r2.Success);
            Assert.Equal(2, r2.EntryCount); // reddit.com + www.reddit.com

            string content2 = File.ReadAllText(hostsFile);
            Assert.Contains("127.0.0.1 my.local.dev", content2);
            Assert.DoesNotContain("tiktok.com", content2);
            Assert.Contains("0.0.0.0 reddit.com", content2);
            Assert.Equal(1, CountOccurrences(content2, HostsFileSinkholeService.BeginMarker));
            Assert.Equal(1, CountOccurrences(content2, HostsFileSinkholeService.EndMarker));

            // 3. Remove sinkhole block — original file restored cleanly
            HostsSinkholeResult r3 = service.RemoveSinkholeBlock();
            Assert.True(r3.Success);
            string content3 = File.ReadAllText(hostsFile);
            Assert.Equal(original, content3);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CaptureEngine_GlobalDomainBlocker_BlocksEnabledDnsSinkholePacksForLanDevice()
    {
        var registry = new DeviceRegistry();
        using var engine = new CaptureEngine(registry);
        var blocklists = new DnsBlocklistService();
        blocklists.SetPackEnabled("social_media", true);

        engine.SetGlobalDomainBlocker(domain => blocklists.TryCheckBlocked(domain, out _));

        Ipv4Address.TryParse("192.168.1.42", out Ipv4Address ip);
        MacAddress.TryParse("AA:BB:CC:DD:EE:42", out MacAddress mac);
        var device = new NetworkDevice(ip, mac);

        Assert.True(engine.IsDomainBlockedForDevice(device, "tiktok.com"));
        Assert.True(engine.IsDomainBlockedForDevice(device, "api.tiktok.com"));
        Assert.False(engine.IsDomainBlockedForDevice(device, "github.com"));

        // Disable pack -> allowed again
        blocklists.SetPackEnabled("social_media", false);
        Assert.False(engine.IsDomainBlockedForDevice(device, "tiktok.com"));
    }

    [Fact]
    public void MainViewModel_ApplyDnsSinkholeToHostPc_SyncsAndRemovesHostsEntries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "FishyNet_VmHostsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string hostsFile = Path.Combine(tempDir, "hosts");
        string profilePath = Path.Combine(tempDir, "profiles.json");
        string appHistoryPath = Path.Combine(tempDir, "app-history.json");

        try
        {
            File.WriteAllText(hostsFile, "127.0.0.1 keep.me.local" + Environment.NewLine);
            var profileStore = new DeviceProfileStore(profilePath);
            var hostsSinkhole = new HostsFileSinkholeService(hostsFile, flushDnsOnChange: false);

            var vm = new MainViewModel(profileStore, null, null, null, appHistoryPath, hostsSinkhole);

            // Enable Social Media pack while Host PC toggle is off -> hosts untouched
            DnsBlocklistPackOption socialPack = vm.BlocklistPacks.First(p => p.Id == "social_media");
            vm.ToggleBlocklistPackCommand.Execute(socialPack);
            Assert.True(socialPack.IsEnabled);
            Assert.DoesNotContain(HostsFileSinkholeService.BeginMarker, File.ReadAllText(hostsFile));

            // Turn ON ApplyDnsSinkholeToHostPc -> writes enabled pack domains
            vm.ApplyDnsSinkholeToHostPc = true;
            string afterEnable = File.ReadAllText(hostsFile);
            Assert.Contains("0.0.0.0 tiktok.com", afterEnable);
            Assert.Contains("127.0.0.1 keep.me.local", afterEnable);

            // Turn OFF ApplyDnsSinkholeToHostPc -> cleanly strips managed block
            vm.ApplyDnsSinkholeToHostPc = false;
            string afterDisable = File.ReadAllText(hostsFile);
            Assert.DoesNotContain("tiktok.com", afterDisable);
            Assert.DoesNotContain(HostsFileSinkholeService.BeginMarker, afterDisable);
            Assert.Contains("127.0.0.1 keep.me.local", afterDisable);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
