using System.Diagnostics;
using System.IO;
using System.Text;

namespace FishyNet.Features;

public sealed record HostsSinkholeResult(bool Success, int EntryCount, string Message);

/// <summary>
/// Manages an opt-in, cleanly reversible tagged block inside the Windows hosts file
/// (%SystemRoot%\System32\drivers\etc\hosts) so FishyNet DNS Sinkhole packs can also
/// enforce domain blocking locally on the Host PC where Npcap cannot drop local packets.
/// Preserves all existing user entries untouched.
/// </summary>
public sealed class HostsFileSinkholeService
{
    public const string BeginMarker = "# BEGIN FishyNet Sinkhole";
    public const string EndMarker = "# END FishyNet Sinkhole";

    private readonly string _hostsPath;
    private readonly bool _flushDnsOnChange;
    private readonly Lock _sync = new();

    public string HostsFilePath => _hostsPath;

    public HostsFileSinkholeService(string? customHostsPath = null, bool flushDnsOnChange = true)
    {
        _hostsPath = string.IsNullOrWhiteSpace(customHostsPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts")
            : customHostsPath;
        _flushDnsOnChange = flushDnsOnChange;
    }

    public HostsSinkholeResult ApplyBlockedDomains(IEnumerable<string> domains)
    {
        ArgumentNullException.ThrowIfNull(domains);

        var normalized = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in domains)
        {
            if (TrySanitizeDomain(raw, out string clean))
            {
                normalized.Add(clean);

                // Also block www.<apex> when a 2-label apex domain (e.g. tiktok.com) is listed
                if (!clean.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && CountDots(clean) == 1)
                {
                    normalized.Add("www." + clean);
                }
            }
        }

        if (normalized.Count == 0)
        {
            return RemoveSinkholeBlock();
        }

        lock (_sync)
        {
            try
            {
                string existing = File.Exists(_hostsPath)
                    ? File.ReadAllText(_hostsPath, Encoding.UTF8)
                    : string.Empty;

                string stripped = StripManagedBlock(existing);
                var sb = new StringBuilder(stripped.Length + (normalized.Count * 32) + 96);
                sb.Append(stripped);
                if (sb.Length > 0 && !stripped.EndsWith("\r\n", StringComparison.Ordinal) && !stripped.EndsWith('\n'))
                {
                    sb.AppendLine();
                }

                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.AppendLine(BeginMarker);
                foreach (string domain in normalized)
                {
                    sb.Append("0.0.0.0 ").AppendLine(domain);
                }
                sb.AppendLine(EndMarker);

                WriteHostsFileSafe(sb.ToString());
                if (_flushDnsOnChange)
                {
                    TryFlushDnsCache();
                }

                return new HostsSinkholeResult(
                    true,
                    normalized.Count,
                    $"Host PC DNS Sinkhole updated ({normalized.Count} entries in hosts file).");
            }
            catch (Exception ex)
            {
                return new HostsSinkholeResult(false, 0, $"Failed to update hosts file: {ex.Message}");
            }
        }
    }

    public HostsSinkholeResult RemoveSinkholeBlock()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_hostsPath))
                {
                    return new HostsSinkholeResult(true, 0, "Host PC DNS Sinkhole cleared.");
                }

                string existing = File.ReadAllText(_hostsPath, Encoding.UTF8);
                if (!existing.Contains(BeginMarker, StringComparison.Ordinal))
                {
                    return new HostsSinkholeResult(true, 0, "Host PC DNS Sinkhole cleared.");
                }

                string stripped = StripManagedBlock(existing);
                WriteHostsFileSafe(stripped);
                if (_flushDnsOnChange)
                {
                    TryFlushDnsCache();
                }

                return new HostsSinkholeResult(true, 0, "Host PC DNS Sinkhole removed from hosts file.");
            }
            catch (Exception ex)
            {
                return new HostsSinkholeResult(false, 0, $"Failed to clean hosts file: {ex.Message}");
            }
        }
    }

    internal static string StripManagedBlock(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var kept = new List<string>(lines.Length);
        bool insideBlock = false;

        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.Equals(BeginMarker, StringComparison.Ordinal))
            {
                insideBlock = true;
                continue;
            }

            if (insideBlock)
            {
                if (trimmed.Equals(EndMarker, StringComparison.Ordinal))
                {
                    insideBlock = false;
                }
                continue;
            }

            kept.Add(line);
        }

        // Trim trailing blank lines introduced before our managed block while preserving normal EOF newline
        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1]))
        {
            kept.RemoveAt(kept.Count - 1);
        }

        if (kept.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(Environment.NewLine, kept) + Environment.NewLine;
    }

    internal static bool TrySanitizeDomain(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string candidate = raw.Trim().TrimStart('*').Trim('.').ToLowerInvariant();
        if (candidate.Length is < 3 or > 253 || !candidate.Contains('.'))
        {
            return false;
        }

        // Disallow localhost / loopback names so we never break local host resolution
        if (candidate is "localhost" or "localhost.localdomain")
        {
            return false;
        }

        bool prevDot = false;
        foreach (char c in candidate)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.';
            if (!ok)
            {
                return false;
            }

            if (c == '.')
            {
                if (prevDot) return false;
                prevDot = true;
            }
            else
            {
                prevDot = false;
            }
        }

        normalized = candidate;
        return true;
    }

    private static int CountDots(string value)
    {
        int count = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '.') count++;
        }
        return count;
    }

    private void WriteHostsFileSafe(string content)
    {
        string? dir = Path.GetDirectoryName(_hostsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(_hostsPath))
        {
            FileAttributes attrs = File.GetAttributes(_hostsPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(_hostsPath, attrs & ~FileAttributes.ReadOnly);
            }
        }

        File.WriteAllText(_hostsPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void TryFlushDnsCache()
    {
        try
        {
            using Process? proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ipconfig",
                Arguments = "/flushdns",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            proc?.WaitForExit(3000);
        }
        catch
        {
            // Non-fatal: Windows refreshes hosts cache automatically even if flushdns fails
        }
    }
}
