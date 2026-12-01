using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FishyNet.Features;

public sealed record UpdateAvailability(string LatestTag, Version LatestVersion, string ReleaseUrl);

internal sealed class GitHubLatestReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }
}

[JsonSerializable(typeof(GitHubLatestReleaseDto))]
internal partial class UpdateCheckerJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Lightweight, Native AOT-safe GitHub Releases update checker for Nader7x/FishyNet.
/// Runs asynchronously once on startup and silently returns null when offline or up to date.
/// </summary>
public static class UpdateCheckerService
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/Nader7x/FishyNet/releases/latest";

    private static readonly HttpClient SharedClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"FishyNet/{GetCurrentVersion()}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static Version GetCurrentVersion()
    {
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        return v is not null ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(3, 4, 1);
    }

    public static bool TryParseReleaseTag(string? tagName, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tagName)) return false;

        string cleaned = tagName.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0) cleaned = cleaned[..dashIdx];

        if (!Version.TryParse(cleaned, out Version? parsed) || parsed is null) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }

    public static async Task<UpdateAvailability?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            using HttpResponseMessage resp = await SharedClient.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            GitHubLatestReleaseDto? dto = await JsonSerializer.DeserializeAsync(
                stream, UpdateCheckerJsonContext.Default.GitHubLatestReleaseDto, ct).ConfigureAwait(false);

            if (dto is null || dto.Draft || dto.Prerelease || string.IsNullOrWhiteSpace(dto.HtmlUrl))
            {
                return null;
            }

            if (!TryParseReleaseTag(dto.TagName, out Version latest))
            {
                return null;
            }

            Version current = GetCurrentVersion();
            if (latest > current)
            {
                return new UpdateAvailability(dto.TagName!.Trim(), latest, dto.HtmlUrl.Trim());
            }
        }
        catch
        {
            // Ignore offline / rate-limit / network errors
        }

        return null;
    }
}
