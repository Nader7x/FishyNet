using System.IO;
using FishyNet.Features;
using FishyNet.ViewModels;
using Xunit;

namespace FishyNet.Tests;

public sealed class WindowsStartupServiceTests
{
    [Fact]
    public void BuildTaskXml_ConfiguresInteractiveElevatedBatteryFriendlyUnlimitedLogonTask()
    {
        string xml = WindowsStartupService.BuildTaskXml(
            @"C:\Program Files\FishyNet\FishyNet.exe",
            @"C:\Program Files\FishyNet",
            @"DESKTOP-TEST\Nader");

        Assert.Contains("<LogonType>InteractiveToken</LogonType>", xml);
        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<UserId>DESKTOP-TEST\\Nader</UserId>", xml);
        Assert.Contains("<Delay>PT8S</Delay>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", xml);
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml);
        Assert.Contains("<Command>C:\\Program Files\\FishyNet\\FishyNet.exe</Command>", xml);
        Assert.Contains("<Arguments>--minimized</Arguments>", xml);
        Assert.Contains("<WorkingDirectory>C:\\Program Files\\FishyNet</WorkingDirectory>", xml);
    }

    [Fact]
    public void BuildTaskXml_EscapesXmlSpecialCharactersInPathsAndUser()
    {
        string xml = WindowsStartupService.BuildTaskXml(
            @"C:\Apps\Fish & Net\FishyNet.exe",
            @"C:\Apps\Fish & Net",
            @"PC\A&B");

        Assert.Contains("Fish &amp; Net", xml);
        Assert.Contains("PC\\A&amp;B", xml);
    }

    [Fact]
    public void EnableAndDisable_InvokeSchtasksWithXmlAndCleanUpTempFile()
    {
        bool registered = false;
        string? capturedXmlPath = null;
        string? capturedXmlContent = null;
        var invocations = new List<string>();

        var service = new WindowsStartupService(
            runner: (file, args) =>
            {
                invocations.Add($"{file} {string.Join(' ', args)}");
                if (args.Contains("/Query"))
                {
                    return (registered ? 0 : 1, string.Empty);
                }

                if (args.Contains("/Create"))
                {
                    int xmlIdx = args.ToList().IndexOf("/XML");
                    Assert.True(xmlIdx >= 0 && xmlIdx + 1 < args.Count);
                    capturedXmlPath = args[xmlIdx + 1];
                    Assert.True(File.Exists(capturedXmlPath));
                    capturedXmlContent = File.ReadAllText(capturedXmlPath);
                    registered = true;
                    return (0, "SUCCESS");
                }

                if (args.Contains("/Delete"))
                {
                    registered = false;
                    return (0, "SUCCESS");
                }

                return (1, "UNKNOWN");
            },
            exePathProvider: () => @"C:\Program Files\FishyNet\FishyNet.exe",
            userIdProvider: () => @"TESTPC\User",
            cleanupLegacyRegistry: false);

        Assert.False(service.IsEnabled());

        StartupTaskResult enableRes = service.Enable();
        Assert.True(enableRes.Success);
        Assert.True(enableRes.IsEnabled);
        Assert.True(service.IsEnabled());
        Assert.NotNull(capturedXmlPath);
        Assert.False(File.Exists(capturedXmlPath)); // temp XML must be cleaned up
        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", capturedXmlContent);

        StartupTaskResult disableRes = service.Disable();
        Assert.True(disableRes.Success);
        Assert.False(disableRes.IsEnabled);
        Assert.False(service.IsEnabled());
    }

    [Fact]
    public void MainViewModel_StartWithWindows_TogglesStartupService()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "FishyNet_StartupVmTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            bool registered = false;
            var startupSvc = new WindowsStartupService(
                runner: (_, args) =>
                {
                    if (args.Contains("/Query")) return (registered ? 0 : 1, string.Empty);
                    if (args.Contains("/Create")) { registered = true; return (0, "OK"); }
                    if (args.Contains("/Delete")) { registered = false; return (0, "OK"); }
                    return (1, string.Empty);
                },
                exePathProvider: () => @"C:\Program Files\FishyNet\FishyNet.exe",
                userIdProvider: () => @"TESTPC\User",
                cleanupLegacyRegistry: false);

            var profileStore = new DeviceProfileStore(Path.Combine(tempDir, "profiles.json"));
            var vm = new MainViewModel(
                profileStore,
                null,
                null,
                null,
                Path.Combine(tempDir, "app-history.json"),
                hostsSinkhole: new HostsFileSinkholeService(Path.Combine(tempDir, "hosts"), flushDnsOnChange: false),
                startupService: startupSvc);

            Assert.False(vm.StartWithWindows);

            vm.StartWithWindows = true;
            Assert.True(vm.StartWithWindows);
            Assert.True(registered);

            vm.StartWithWindows = false;
            Assert.False(vm.StartWithWindows);
            Assert.False(registered);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
