using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace FishyNet.Features;

public sealed record StartupTaskResult(bool Success, bool IsEnabled, string Message);

/// <summary>
/// Manages an elevated, interactive Windows Task Scheduler logon task ("FishyNet") using
/// Task Scheduler 1.2 XML so FishyNet starts reliably on Windows sign-in without UAC prompts,
/// works on laptop battery power, runs without a 72-hour kill limit, and waits 8 seconds for
/// Explorer's System Tray to initialize.
/// </summary>
public sealed class WindowsStartupService
{
    public const string TaskName = "FishyNet";
    public const string MinimizedArgument = "--minimized";
    public const string LogonDelayIso = "PT8S";

    public delegate (int ExitCode, string Output) ProcessRunner(string fileName, IReadOnlyList<string> arguments);

    private readonly ProcessRunner _runner;
    private readonly Func<string?> _exePathProvider;
    private readonly Func<string> _userIdProvider;
    private readonly bool _cleanupLegacyRegistry;

    public WindowsStartupService(
        ProcessRunner? runner = null,
        Func<string?>? exePathProvider = null,
        Func<string>? userIdProvider = null,
        bool cleanupLegacyRegistry = true)
    {
        _runner = runner ?? RunProcessSync;
        _exePathProvider = exePathProvider ?? (() => Environment.ProcessPath);
        _userIdProvider = userIdProvider ?? GetCurrentWindowsUserId;
        _cleanupLegacyRegistry = cleanupLegacyRegistry;
    }

    public bool IsEnabled()
    {
        try
        {
            (int exitCode, _) = _runner("schtasks.exe", ["/Query", "/TN", TaskName]);
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public StartupTaskResult Enable()
    {
        string? exePath = _exePathProvider();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new StartupTaskResult(false, false, "Unable to determine FishyNet.exe path.");
        }

        string fullExePath = Path.GetFullPath(exePath);
        string workDir = Path.GetDirectoryName(fullExePath) ?? AppContext.BaseDirectory;
        string userId = _userIdProvider();
        string xml = BuildTaskXml(fullExePath, workDir, userId);

        string tempDir = Path.Combine(Path.GetTempPath(), "FishyNet");
        string tempXmlPath = Path.Combine(tempDir, $"startup-task-{Guid.NewGuid():N}.xml");

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);

            (int exitCode, string output) = _runner("schtasks.exe", ["/Create", "/TN", TaskName, "/XML", tempXmlPath, "/F"]);
            if (exitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(output) ? $"exit code {exitCode}" : output.Trim();
                return new StartupTaskResult(false, IsEnabled(), $"Failed to register Windows startup task: {detail}");
            }

            if (_cleanupLegacyRegistry)
            {
                TryRemoveLegacyRunKeys();
            }

            return new StartupTaskResult(true, true, "Windows startup ENABLED (elevated Task Scheduler logon task).");
        }
        catch (Exception ex)
        {
            return new StartupTaskResult(false, false, $"Failed to register Windows startup task: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                {
                    File.Delete(tempXmlPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure
            }
        }
    }

    public StartupTaskResult Disable()
    {
        try
        {
            if (_cleanupLegacyRegistry)
            {
                TryRemoveLegacyRunKeys();
            }

            (int exitCode, string output) = _runner("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"]);
            if (exitCode != 0 && IsEnabled())
            {
                string detail = string.IsNullOrWhiteSpace(output) ? $"exit code {exitCode}" : output.Trim();
                return new StartupTaskResult(false, true, $"Failed to remove Windows startup task: {detail}");
            }

            return new StartupTaskResult(true, false, "Windows startup DISABLED.");
        }
        catch (Exception ex)
        {
            return new StartupTaskResult(false, IsEnabled(), $"Failed to remove Windows startup task: {ex.Message}");
        }
    }

    internal static string BuildTaskXml(string exePath, string workingDirectory, string userId)
    {
        string safeUser = SecurityElement.Escape(userId) ?? string.Empty;
        string safeExe = SecurityElement.Escape(exePath) ?? string.Empty;
        string safeWorkDir = SecurityElement.Escape(workingDirectory) ?? string.Empty;

        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Starts FishyNet elevated and minimized to the Windows System Tray on user sign-in.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{safeUser}</UserId>
      <Delay>{LogonDelayIso}</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{safeUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>false</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{safeExe}</Command>
      <Arguments>{MinimizedArgument}</Arguments>
      <WorkingDirectory>{safeWorkDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
    }

    private static string GetCurrentWindowsUserId()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (!string.IsNullOrWhiteSpace(identity.Name))
            {
                return identity.Name;
            }
        }
        catch
        {
            // Fall through to Environment fallback
        }

        return string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";
    }

    private static void TryRemoveLegacyRunKeys()
    {
        const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        try
        {
            using RegistryKey? hkcu = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
            hkcu?.DeleteValue(TaskName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore
        }

        try
        {
            using RegistryKey? hklm = Registry.LocalMachine.OpenSubKey(runKeyPath, writable: true);
            hklm?.DeleteValue(TaskName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore
        }
    }

    private static (int ExitCode, string Output) RunProcessSync(string fileName, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, $"Failed to start {fileName}");
        }

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}".Trim();
        return (proc.ExitCode, combined);
    }
}
