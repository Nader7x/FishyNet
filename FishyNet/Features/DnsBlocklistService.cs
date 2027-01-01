using System.Collections.Concurrent;
using FishyNet.Core.Packets;

namespace FishyNet.Features;

public sealed record DnsBlocklistPack(
    string Id,
    string Name,
    string Description,
    IReadOnlyList<string> Domains);

/// <summary>
/// Curated DNS sinkhole category packs backed by O(domain length) zero-allocation DomainMatcher suffix tries,
/// with temporary allowlists (e.g. 15 min / 1 hr), blocked-query accounting, and block-reason diagnostics.
/// </summary>
public sealed class DnsBlocklistService
{
    public static IReadOnlyList<DnsBlocklistPack> BuiltInPacks { get; } =
    [
        new(
            "ads_trackers",
            "Ads & Trackers",
            "Blocks major ad networks, telemetry endpoints, and cross-site trackers",
            [
                "doubleclick.net", "googlesyndication.com", "googleadservices.com", "adservice.google.com",
                "pagead2.googlesyndication.com", "amazon-adsystem.com", "adnxs.com", "criteo.com",
                "taboola.com", "outbrain.com", "scorecardresearch.com", "quantserve.com",
                "hotjar.com", "mixpanel.com", "segment.io", "appsflyer.com", "adjust.com",
                "ads.twitter.com", "ads.tiktok.com", "pixel.facebook.com", "an.facebook.com",
                "ads.yahoo.com", "rubiconproject.com", "pubmatic.com", "openx.net", "casalemedia.com",
                "moatads.com", "branch.io", "chartboost.com", "unityads.unity3d.com", "vungle.com"
            ]),
        new(
            "malware_phishing",
            "Malware & Phishing",
            "Blocks known malicious/cryptojacking and high-risk telemetry domains",
            [
                "coinhive.com", "coin-hive.com", "authedmine.com", "cryptoloot.pro", "minero.cc",
                "jsecoin.com", "ppoi.org", "webminepool.com", "browsermine.com", "malwaredomainlist.com"
            ]),
        new(
            "social_media",
            "Social Media",
            "Blocks TikTok, Instagram, Facebook, X/Twitter, Snapchat, and Reddit",
            [
                "tiktok.com", "tiktokcdn.com", "musical.ly", "instagram.com", "cdninstagram.com",
                "facebook.com", "fbcdn.net", "twitter.com", "x.com", "twimg.com",
                "snapchat.com", "sc-cdn.net", "reddit.com", "redd.it", "threads.net"
            ]),
        new(
            "gaming_streaming",
            "Gaming & Streaming",
            "Blocks major video streaming and game store domains (ideal for study/work hours)",
            [
                "youtube.com", "googlevideo.com", "youtu.be", "netflix.com", "nflxvideo.net",
                "twitch.tv", "ttvnw.net", "steampowered.com", "steamcontent.com", "epicgames.com",
                "roblox.com", "rbxcdn.com", "disneyplus.com", "hulu.com", "primevideo.com"
            ]),
        new(
            "adult_content",
            "Adult Content",
            "Family-safe filter blocking major adult content domains",
            [
                "pornhub.com", "xvideos.com", "xnxx.com", "xhamster.com", "redtube.com",
                "youporn.com", "onlyfans.com", "chaturbate.com", "stripchat.com"
            ])
    ];

    private readonly Dictionary<string, (DnsBlocklistPack Pack, DomainMatcher Matcher)> _packMatchers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _enabledPackIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _tempAllowUntilUtcTicks = new(StringComparer.OrdinalIgnoreCase);
    private long _blockedQueryCount;

    public long BlockedQueryCount => Interlocked.Read(ref _blockedQueryCount);
    public IReadOnlyCollection<string> EnabledPackIds => (IReadOnlyCollection<string>)_enabledPackIds.Keys;

    public DnsBlocklistService()
    {
        foreach (DnsBlocklistPack pack in BuiltInPacks)
        {
            var matcher = new DomainMatcher();
            matcher.SetRules(pack.Domains);
            _packMatchers[pack.Id] = (pack, matcher);
        }
    }

    public void SetEnabledPacks(IEnumerable<string>? packIds)
    {
        _enabledPackIds.Clear();
        if (packIds is null) return;

        foreach (string id in packIds)
        {
            if (_packMatchers.ContainsKey(id))
            {
                _enabledPackIds[id] = 1;
            }
        }
    }

    public bool IsPackEnabled(string packId) => _enabledPackIds.ContainsKey(packId);

    public void SetPackEnabled(string packId, bool enabled)
    {
        if (!_packMatchers.ContainsKey(packId)) return;
        if (enabled) _enabledPackIds[packId] = 1;
        else _enabledPackIds.TryRemove(packId, out _);
    }

    public void AllowTemporarily(string domain, TimeSpan duration, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(domain) || duration <= TimeSpan.Zero) return;
        string normalized = domain.Trim().Trim('.').ToLowerInvariant();
        long expires = (utcNow ?? DateTime.UtcNow).Add(duration).Ticks;
        _tempAllowUntilUtcTicks[normalized] = expires;
    }

    public bool IsTemporarilyAllowed(string domain, DateTime? utcNow = null)
    {
        if (_tempAllowUntilUtcTicks.IsEmpty || string.IsNullOrEmpty(domain)) return false;
        long nowTicks = (utcNow ?? DateTime.UtcNow).Ticks;

        if (_tempAllowUntilUtcTicks.TryGetValue(domain, out long expires))
        {
            if (nowTicks < expires) return true;
            _tempAllowUntilUtcTicks.TryRemove(domain, out _);
        }

        return false;
    }

    /// <summary>
    /// Fast O(domain length) check against enabled category packs, respecting temporary allow overrides.
    /// </summary>
    public bool TryCheckBlocked(string domain, out string reason, DateTime? utcNow = null)
    {
        reason = string.Empty;
        if (_enabledPackIds.IsEmpty || string.IsNullOrEmpty(domain))
        {
            return false;
        }

        if (IsTemporarilyAllowed(domain, utcNow))
        {
            return false;
        }

        foreach (string packId in _enabledPackIds.Keys)
        {
            if (_packMatchers.TryGetValue(packId, out var entry) && entry.Matcher.IsMatch(domain))
            {
                reason = $"Blocklist: {entry.Pack.Name}";
                return true;
            }
        }

        return false;
    }

    public void RecordBlockedQuery() => Interlocked.Increment(ref _blockedQueryCount);

    /// <summary>
    /// Returns the deduplicated list of domains belonging to all currently enabled sinkhole packs.
    /// </summary>
    public IReadOnlyList<string> GetEnabledDomains()
    {
        if (_enabledPackIds.IsEmpty)
        {
            return [];
        }

        var domains = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string packId in _enabledPackIds.Keys)
        {
            if (_packMatchers.TryGetValue(packId, out var entry))
            {
                foreach (string d in entry.Pack.Domains)
                {
                    if (!IsTemporarilyAllowed(d))
                    {
                        domains.Add(d);
                    }
                }
            }
        }

        return [.. domains];
    }
}
