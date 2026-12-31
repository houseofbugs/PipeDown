using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PipeDown.Services;

public sealed class LinuxReleaseCandidate
{
    public string Tag { get; init; } = "";
    public bool IsDraft { get; init; }
    public bool IsPrerelease { get; init; }
    public string HtmlUrl { get; init; } = LinuxUpdater.ReleasesPageUrl;
    public string? DebDownloadUrl { get; init; }
    public string? TarballDownloadUrl { get; init; }
    public string? Sha256SumsUrl { get; init; }
}

public sealed class LinuxUpdateCheckResult
{
    public bool Success { get; init; }
    public bool IsUpdateAvailable { get; init; }
    public string CurrentDisplayVersion { get; init; } = LinuxUpdater.GetDisplayVersion();
    public string LatestTag { get; init; } = "";
    public string ReleaseUrl { get; init; } = LinuxUpdater.ReleasesPageUrl;
    public string? DebDownloadUrl { get; init; }
    public string? TarballDownloadUrl { get; init; }
    public string? Sha256SumsUrl { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Strictly pinned HTTPS GitHub Releases update checker for PipeDown Linux (.deb &amp; portable .tar.gz).
/// Paginates through releases, filters drafts/channel/platform/architecture, and compares versions
/// numerically across all eligible releases (handling shuffled releases and beta.2 vs beta.10 properly).
/// </summary>
public static class LinuxUpdater
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/houseofbugs/PipeDown/releases?per_page=50";
    public const string ReleasesPageUrl = "https://github.com/houseofbugs/PipeDown/releases";

    private static readonly Regex ShaLineRegex = new(@"^([0-9a-fA-F]{64})\s+[* ]?(.+)$", RegexOptions.Compiled);
    private static readonly Regex NextLinkRegex = new(@"<([^>]+)>\s*;\s*rel=""next""", RegexOptions.Compiled);

    public static string GetDisplayVersion()
    {
        var infoAttr = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            string raw = infoAttr.InformationalVersion;
            int plusIdx = raw.IndexOf('+');
            if (plusIdx > 0) raw = raw[..plusIdx];
            return raw.StartsWith('v') ? raw : $"v{raw}";
        }

        var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 3, 0);
        return $"v{v.Major}.{v.Minor}.{v.Build}";
    }

    public static Version GetCurrentNumericVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 3, 0);
        return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
    }

    public static bool IsCurrentBuildBeta =>
        GetDisplayVersion().Contains("beta", StringComparison.OrdinalIgnoreCase);

    public static bool TryParseTagVersion(string? tag, out Version version, out int betaNum)
    {
        version = new Version(0, 0, 0);
        betaNum = int.MaxValue; // stable release strictly outranks any beta of the same X.Y.Z
        if (string.IsNullOrWhiteSpace(tag))
            return false;

        string cleaned = tag.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOf('-');
        string core = dashIdx > 0 ? cleaned[..dashIdx] : cleaned;
        string suffix = dashIdx > 0 ? cleaned[(dashIdx + 1)..] : "";

        if (!Version.TryParse(core, out var parsed) || parsed == null)
            return false;

        version = new Version(Math.Max(0, parsed.Major), Math.Max(0, parsed.Minor), Math.Max(0, parsed.Build));
        if (!string.IsNullOrEmpty(suffix))
        {
            var m = Regex.Match(suffix, @"beta\.?(\d+)", RegexOptions.IgnoreCase);
            betaNum = m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
        }
        return true;
    }

    public static int CompareParsedVersions((Version Ver, int Beta) a, (Version Ver, int Beta) b)
    {
        int cmp = a.Ver.CompareTo(b.Ver);
        if (cmp != 0) return cmp;
        return a.Beta.CompareTo(b.Beta);
    }

    public static bool IsAllowedGitHubDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps)
            return false;

        string host = uri.Host;
        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/houseofbugs/PipeDown/", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/repos/houseofbugs/PipeDown/", StringComparison.OrdinalIgnoreCase);

        return string.Equals(host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryExtractExpectedSha256(string sha256SumsContent, string fileName, out string expectedHex)
    {
        expectedHex = "";
        if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(fileName))
            return false;

        using var reader = new StringReader(sha256SumsContent);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = ShaLineRegex.Match(line.Trim());
            if (!m.Success) continue;

            string name = Path.GetFileName(m.Groups[2].Value.Trim());
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                expectedHex = m.Groups[1].Value.ToLowerInvariant();
                return true;
            }
        }
        return false;
    }

    public static bool VerifySha256Hex(string expectedHex, ReadOnlySpan<byte> bytes)
    {
        if (string.IsNullOrWhiteSpace(expectedHex) || expectedHex.Length != 64)
            return false;
        string actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Selects the highest semantically newer eligible Linux x64 release from an arbitrary-order list.
    /// </summary>
    public static LinuxUpdateCheckResult SelectLatestEligibleRelease(
        IEnumerable<LinuxReleaseCandidate> candidates,
        string currentDisplayVersion,
        bool includePrereleases)
    {
        TryParseTagVersion(currentDisplayVersion, out Version curVer, out int curBeta);
        var currentKey = (curVer, curBeta);

        LinuxReleaseCandidate? best = null;
        (Version Ver, int Beta) bestKey = (new Version(0, 0, 0), -1);

        foreach (var cand in candidates)
        {
            if (cand.IsDraft)
                continue;
            if (cand.IsPrerelease && !includePrereleases)
                continue;
            if (string.IsNullOrWhiteSpace(cand.DebDownloadUrl) && string.IsNullOrWhiteSpace(cand.TarballDownloadUrl))
                continue;
            if (!TryParseTagVersion(cand.Tag, out Version relVer, out int relBeta))
                continue;

            var key = (relVer, relBeta);
            if (best == null || CompareParsedVersions(key, bestKey) > 0)
            {
                best = cand;
                bestKey = key;
            }
        }

        if (best == null)
        {
            return new LinuxUpdateCheckResult
            {
                Success = true,
                IsUpdateAvailable = false,
                CurrentDisplayVersion = currentDisplayVersion
            };
        }

        bool isNewer = CompareParsedVersions(bestKey, currentKey) > 0;
        return new LinuxUpdateCheckResult
        {
            Success = true,
            IsUpdateAvailable = isNewer,
            CurrentDisplayVersion = currentDisplayVersion,
            LatestTag = best.Tag,
            ReleaseUrl = IsAllowedGitHubDownloadUrl(best.HtmlUrl) ? best.HtmlUrl : ReleasesPageUrl,
            DebDownloadUrl = best.DebDownloadUrl,
            TarballDownloadUrl = best.TarballDownloadUrl,
            Sha256SumsUrl = best.Sha256SumsUrl
        };
    }

    public static async Task<LinuxUpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        string currentDisplay = GetDisplayVersion();
        var candidates = new List<LinuxReleaseCandidate>();

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"PipeDown-Linux/{currentDisplay}");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            string? nextUrl = ReleasesApiUrl;
            for (int page = 0; page < 3 && !string.IsNullOrWhiteSpace(nextUrl); page++)
            {
                if (!IsAllowedGitHubDownloadUrl(nextUrl))
                    break;

                using var resp = await client.GetAsync(nextUrl, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    if (page == 0)
                    {
                        return new LinuxUpdateCheckResult
                        {
                            Success = false,
                            CurrentDisplayVersion = currentDisplay,
                            ErrorMessage = $"GitHub API returned HTTP {(int)resp.StatusCode}"
                        };
                    }
                    break;
                }

                string json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    break;

                foreach (var rel in doc.RootElement.EnumerateArray())
                {
                    bool isDraft = rel.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean();
                    bool isPre = rel.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean();
                    string tag = rel.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "") : "";
                    string htmlUrl = rel.TryGetProperty("html_url", out var urlProp) ? (urlProp.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

                    string? debUrl = null;
                    string? tarUrl = null;
                    string? shaUrl = null;

                    if (rel.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assetsProp.EnumerateArray())
                        {
                            string name = asset.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? "") : "";
                            string dl = asset.TryGetProperty("browser_download_url", out var dlProp) ? (dlProp.GetString() ?? "") : "";
                            if (!IsAllowedGitHubDownloadUrl(dl))
                                continue;

                            if (name.EndsWith("_amd64.deb", StringComparison.OrdinalIgnoreCase) ||
                                name.EndsWith("-amd64.deb", StringComparison.OrdinalIgnoreCase))
                                debUrl = dl;
                            else if (name.Contains("linux-x64", StringComparison.OrdinalIgnoreCase) &&
                                     name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                                tarUrl = dl;
                            else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                                shaUrl = dl;
                        }
                    }

                    candidates.Add(new LinuxReleaseCandidate
                    {
                        Tag = tag,
                        IsDraft = isDraft,
                        IsPrerelease = isPre,
                        HtmlUrl = htmlUrl,
                        DebDownloadUrl = debUrl,
                        TarballDownloadUrl = tarUrl,
                        Sha256SumsUrl = shaUrl
                    });
                }

                // Follow GitHub Link pagination header when present
                nextUrl = null;
                if (resp.Headers.TryGetValues("Link", out var linkValues))
                {
                    foreach (string lv in linkValues)
                    {
                        var m = NextLinkRegex.Match(lv);
                        if (m.Success && IsAllowedGitHubDownloadUrl(m.Groups[1].Value))
                        {
                            nextUrl = m.Groups[1].Value;
                            break;
                        }
                    }
                }
            }

            return SelectLatestEligibleRelease(candidates, currentDisplay, includePrereleases: IsCurrentBuildBeta);
        }
        catch (Exception ex)
        {
            return new LinuxUpdateCheckResult
            {
                Success = false,
                CurrentDisplayVersion = currentDisplay,
                ErrorMessage = ex.Message
            };
        }
    }
}
