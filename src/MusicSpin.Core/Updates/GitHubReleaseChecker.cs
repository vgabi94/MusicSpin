using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MusicSpin.Core.Updates;

/// <summary>Checks GitHub Releases for newer stable MusicSpin versions.</summary>
public sealed class GitHubReleaseChecker
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http;
    private readonly Uri _releasesEndpoint;
    private readonly TimeProvider _time;

    public GitHubReleaseChecker(HttpClient http, TimeProvider? time = null, Uri? releasesEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _time = time ?? TimeProvider.System;
        _releasesEndpoint = releasesEndpoint ?? UpdatePlatform.ReleasesApiUri;
    }

    public async Task<UpdateCheckResult> CheckAsync(AppVersion currentVersion, string runtimeIdentifier, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        using var request = new HttpRequestMessage(HttpMethod.Get, _releasesEndpoint);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("MusicSpin", currentVersion.DisplayVersion));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            throw new UpdateException(UpdateFailureKind.Network, "The update check timed out. Check your connection and try again.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateException(UpdateFailureKind.Network, "Check your connection and try again.", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(false, currentVersion, null, _time.GetUtcNow());
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                throw new UpdateException(UpdateFailureKind.RateLimited, "GitHub API rate limit reached. Try again later.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException(UpdateFailureKind.Network,
                    $"GitHub returned HTTP {(int)response.StatusCode}. Try again later.");
            }

            JsonDocument document;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
            {
                throw new UpdateException(UpdateFailureKind.InvalidResponse, "Received an invalid response from GitHub Releases.", ex);
            }

            using (document)
            {
                var best = SelectLatestStable(document.RootElement, currentVersion, runtimeIdentifier);
                return new UpdateCheckResult(best is not null, currentVersion, best, _time.GetUtcNow());
            }
        }
    }

    internal static UpdateRelease? SelectLatestStable(JsonElement root, AppVersion currentVersion, string runtimeIdentifier)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new UpdateException(UpdateFailureKind.InvalidResponse, "Received an unexpected response format from GitHub Releases.");
        }

        UpdateRelease? best = null;
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (GetBool(item, "draft") || GetBool(item, "prerelease"))
            {
                continue;
            }

            var tagName = GetString(item, "tag_name");
            if (!AppVersion.TryParse(tagName, out var version) || version is null || !version.IsNewerStableThan(currentVersion))
            {
                continue;
            }

            if (best is not null && version.CompareTo(best.Version) <= 0)
            {
                continue;
            }

            var htmlUrlText = GetString(item, "html_url");
            var htmlUrl = Uri.TryCreate(htmlUrlText, UriKind.Absolute, out var parsedHtml) && UpdatePlatform.IsAllowedReleaseHtmlUri(parsedHtml)
                ? parsedHtml
                : UpdatePlatform.ReleaseTagUri(tagName!);

            DateTimeOffset? publishedAt = null;
            if (GetString(item, "published_at") is { } publishedText
                && DateTimeOffset.TryParse(publishedText, out var parsedDate))
            {
                publishedAt = parsedDate.ToUniversalTime();
            }

            var assets = ParseAssets(item);
            var packageAsset = UpdatePlatform.FindPackageAsset(assets, version, runtimeIdentifier);
            var checksumsAsset = UpdatePlatform.FindChecksumsAsset(assets);

            best = new UpdateRelease(version, tagName!, htmlUrl, packageAsset, checksumsAsset, publishedAt);
        }

        return best;
    }

    private static List<UpdateAsset> ParseAssets(JsonElement release)
    {
        var result = new List<UpdateAsset>();
        if (!release.TryGetProperty("assets", out var assetsElement) || assetsElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var asset in assetsElement.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetString(asset, "name");
            var urlText = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name)
                || !Uri.TryCreate(urlText, UriKind.Absolute, out var url)
                || !UpdatePlatform.IsAllowedHttpsUri(url))
            {
                continue;
            }

            var size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var parsedSize) && parsedSize >= 0
                ? parsedSize
                : 0L;
            result.Add(new UpdateAsset(name, url, size));
        }

        return result;
    }

    private static bool GetBool(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
