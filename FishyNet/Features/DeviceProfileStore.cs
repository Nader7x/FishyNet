using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FishyNet.Core;
using FishyNet.Core.Packets;

namespace FishyNet.Features;

public sealed class SavedDeviceProfile
{
    public string MacAddress { get; set; } = string.Empty;
    public string CustomNickname { get; set; } = string.Empty;
    public string Category { get; set; } = "Device";
    public int DownloadCapKBps { get; set; }
    public int UploadCapKBps { get; set; }
    public bool IsBlocked { get; set; }
    public bool IsSpoofed { get; set; } = true;
    public long DailyQuotaMB { get; set; }
    public int QuotaFallbackDownloadKBps { get; set; }
    public int QuotaFallbackUploadKBps { get; set; }
    public bool IsTrusted { get; set; } = true;
    public List<string> BlockedDomains { get; set; } = [];
}

public sealed record BandwidthPresetProfile(
    string Id,
    string Name,
    string Description,
    int DownloadCapKBps,
    int UploadCapKBps,
    bool BlockAll);

public sealed class SavedSmartRuleState
{
    public string Name { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public double LatencyThresholdMs { get; set; }
    public int ThrottleCapKBps { get; set; }
}

public sealed class AppPreferences
{
    public bool UseBitsPerSecond { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool NotifyOnNewDevice { get; set; } = true;
    public bool NotifyOnArpAlert { get; set; } = true;
    public bool NotifyOnQuotaExceeded { get; set; } = true;
    public string? PreferredAdapterId { get; set; }
    public string ThemePaletteId { get; set; } = "obsidian_cyan";
    public bool ThrottleAllEnabled { get; set; }
    public int ThrottleAllDownloadCapKBps { get; set; }
    public int ThrottleAllUploadCapKBps { get; set; }
    public List<SavedDeviceProfile> Devices { get; set; } = [];
    public List<string> GlobalBlockedDomains { get; set; } = [];
    public List<string> BlockedAppPaths { get; set; } = [];
    public List<SavedSmartRuleState> SmartRules { get; set; } = [];
    public List<string> EnabledBlocklistPacks { get; set; } = [];
    public bool ApplyDnsSinkholeToHostPc { get; set; }
    public bool IntruderGuardEnabled { get; set; }
    public int IntruderGuestCapKBps { get; set; }
    public int IspBillingCycleStartDay { get; set; } = 1;
    public int IspMonthlyCapGB { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppPreferences))]
internal partial class ProfileStoreJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Manages persistent device customizations (nicknames, categories, caps, quotas, domain rules)
/// and user preferences using AOT-safe System.Text.Json source generation.
/// </summary>
public sealed class DeviceProfileStore
{
    private readonly string _filePath;
    private readonly object _sync = new();
    private AppPreferences _preferences = new();

    public static IReadOnlyList<BandwidthPresetProfile> BuiltInPresets { get; } =
    [
        new("unrestricted", "Unrestricted", "Full LAN speed (0 KB/s cap)", 0, 0, false),
        new("gaming", "Gaming Priority", "Cap background hosts to 180 KB/s Down / 60 KB/s Up for low latency", 180, 60, false),
        new("streaming_sd", "SD Streaming", "Cap to 400 KB/s Down / 100 KB/s Up (~3.2 Mbps)", 400, 100, false),
        new("strict", "Strict Throttle", "Light browsing only: 64 KB/s Down / 32 KB/s Up", 64, 32, false),
        new("quarantine", "Quarantine (Block)", "Drop all forwarded packets & DNS queries", 0, 0, true)
    ];

    internal int SaveCount { get; private set; }

    public AppPreferences Preferences => _preferences;

    public DeviceProfileStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _filePath = customFilePath;
        }
        else
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FishyNet");
            Directory.CreateDirectory(dir);
            _filePath = Path.Combine(dir, "profiles.json");

            if (!File.Exists(_filePath))
            {
                string legacyPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SelfishNetV3", "profiles.json");
                if (File.Exists(legacyPath))
                {
                    try { File.Copy(legacyPath, _filePath, overwrite: false); } catch { }
                }
            }
        }

        Load();
    }

    public void Load()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    string json = File.ReadAllText(_filePath);
                    AppPreferences? loaded = JsonSerializer.Deserialize(json, ProfileStoreJsonContext.Default.AppPreferences);
                    if (loaded is not null)
                    {
                        if (string.IsNullOrWhiteSpace(loaded.ThemePaletteId))
                        {
                            loaded.ThemePaletteId = "obsidian_cyan";
                        }
                        loaded.Devices ??= [];
                        loaded.GlobalBlockedDomains ??= [];
                        loaded.BlockedAppPaths ??= [];
                        loaded.SmartRules ??= [];
                        loaded.EnabledBlocklistPacks ??= [];
                        _preferences = loaded;
                    }
                }
            }
            catch
            {
                _preferences = new AppPreferences();
            }
        }
    }

    public void ReplacePreferences(AppPreferences imported)
    {
        lock (_sync)
        {
            imported.Devices ??= [];
            imported.GlobalBlockedDomains ??= [];
            imported.BlockedAppPaths ??= [];
            imported.SmartRules ??= [];
            imported.EnabledBlocklistPacks ??= [];
            _preferences = imported;
            SaveLocked();
        }
    }

    public void Save()
    {
        lock (_sync)
        {
            SaveLocked();
        }
    }

    public void ApplySavedProfileToDevice(NetworkDevice device)
    {
        if (device.IsLocalHost || device.IsGateway) return;

        string macKey = device.Mac.ToString();
        lock (_sync)
        {
            SavedDeviceProfile? saved = FindSavedProfileLocked(macKey);

            if (saved is not null)
            {
                if (!string.IsNullOrWhiteSpace(saved.CustomNickname))
                {
                    device.CustomNickname = saved.CustomNickname;
                }
                if (!string.IsNullOrWhiteSpace(saved.Category))
                {
                    device.DeviceCategory = saved.Category;
                }
                device.DownloadCapKBps = saved.DownloadCapKBps;
                device.UploadCapKBps = saved.UploadCapKBps;
                device.IsBlocked = saved.IsBlocked;
                device.IsSpoofed = saved.IsSpoofed;
                device.DailyQuotaBytes = saved.DailyQuotaMB * 1024L * 1024L;
                device.QuotaFallbackDownloadKBps = saved.QuotaFallbackDownloadKBps;
                device.QuotaFallbackUploadKBps = saved.QuotaFallbackUploadKBps;
                device.IsTrusted = saved.IsTrusted;
                device.SetBlockedDomains(saved.BlockedDomains.Concat(_preferences.GlobalBlockedDomains));
            }
            else if (_preferences.GlobalBlockedDomains.Count > 0)
            {
                device.SetBlockedDomains(_preferences.GlobalBlockedDomains);
            }
        }
    }

    public void UpdateFromDevice(NetworkDevice device)
    {
        if (device.IsLocalHost || device.IsGateway) return;

        lock (_sync)
        {
            UpsertDeviceLocked(device);
            SaveLocked();
        }
    }

    /// <summary>
    /// Updates saved profiles for multiple devices and persists preferences in a single lock
    /// and a single atomic temporary-file write.
    /// </summary>
    public void UpdateBatch(IEnumerable<NetworkDevice> devices)
    {
        if (devices is null) return;

        lock (_sync)
        {
            foreach (NetworkDevice device in devices)
            {
                if (device is null || device.IsLocalHost || device.IsGateway) continue;
                UpsertDeviceLocked(device);
            }

            SaveLocked();
        }
    }

    private SavedDeviceProfile? FindSavedProfileLocked(string macKey)
    {
        List<SavedDeviceProfile> list = _preferences.Devices;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].MacAddress, macKey, StringComparison.OrdinalIgnoreCase))
            {
                return list[i];
            }
        }
        return null;
    }

    private void UpsertDeviceLocked(NetworkDevice device)
    {
        string macKey = device.Mac.ToString();
        SavedDeviceProfile? existing = FindSavedProfileLocked(macKey);

        if (existing is null)
        {
            existing = new SavedDeviceProfile { MacAddress = macKey };
            _preferences.Devices.Add(existing);
        }

        existing.CustomNickname = device.CustomNickname;
        existing.Category = device.DeviceCategory;
        existing.DownloadCapKBps = device.DownloadCapKBps;
        existing.UploadCapKBps = device.UploadCapKBps;
        existing.IsBlocked = device.IsBlocked;
        existing.IsSpoofed = device.IsSpoofed;
        existing.DailyQuotaMB = device.DailyQuotaBytes / (1024L * 1024L);
        existing.QuotaFallbackDownloadKBps = device.QuotaFallbackDownloadKBps;
        existing.QuotaFallbackUploadKBps = device.QuotaFallbackUploadKBps;
        existing.IsTrusted = device.IsTrusted;
        existing.BlockedDomains = [.. device.BlockedDomains];
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = _filePath + ".tmp";
            string json = JsonSerializer.Serialize(_preferences, ProfileStoreJsonContext.Default.AppPreferences);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _filePath, overwrite: true);
            SaveCount++;
        }
        catch
        {
            // Ignore disk write errors on read-only paths
        }
    }
}
