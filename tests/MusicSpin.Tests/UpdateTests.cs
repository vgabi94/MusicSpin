using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using MusicSpin.Core.Hosting;
using MusicSpin.Core.Settings;
using MusicSpin.Core.Updates;
using MusicSpin.Tests.Shared;

namespace MusicSpin.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _root = TempDir.Create("updates");

    public void Dispose() => TempDir.TryDelete(_root);

    // ---- AppVersion ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("1.2.0", 1, 2, 0, null, true, "1.2.0")]
    [InlineData("v1.2.0", 1, 2, 0, null, true, "1.2.0")]
    [InlineData("V2.10.3+abc1234", 2, 10, 3, null, true, "2.10.3")]
    [InlineData("1.4", 1, 4, 0, null, true, "1.4.0")]
    [InlineData("1.2.0-beta.1", 1, 2, 0, "beta.1", false, "1.2.0-beta.1")]
    [InlineData("v1.2.0-rc.2+deadbeef", 1, 2, 0, "rc.2", false, "1.2.0-rc.2")]
    public void AppVersion_parses_valid_versions(string raw, int major, int minor, int patch, string? pre, bool stable, string display)
    {
        Assert.True(AppVersion.TryParse(raw, out var version));
        Assert.NotNull(version);
        Assert.Equal((major, minor, patch, pre, stable, display),
            (version.Major, version.Minor, version.Patch, version.Prerelease, version.IsStable, version.DisplayVersion));
    }

    [Theory]
    [Trait("Category", "Unhappy")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1")]
    [InlineData("1.2.3.4")]
    [InlineData("1.2.0-")]
    [InlineData("v1.x.0")]
    [InlineData("-1.0.0")]
    public void AppVersion_rejects_invalid_strings(string? raw)
    {
        Assert.False(AppVersion.TryParse(raw, out var version));
        Assert.Null(version);
    }

    [Fact]
    public void AppVersion_compares_and_filters_newer_stable_releases()
    {
        var v110 = AppVersion.Parse("1.1.0");
        var v120Beta = AppVersion.Parse("1.2.0-beta.1");
        var v120 = AppVersion.Parse("1.2.0");
        var v109 = AppVersion.Parse("1.0.9");

        Assert.True(v120.IsNewerStableThan(v110));
        Assert.True(v120.IsNewerStableThan(v120Beta));
        Assert.False(v120Beta.IsNewerStableThan(v110));
        Assert.False(v110.IsNewerStableThan(v110));
        Assert.False(v109.IsNewerStableThan(v110));
        Assert.True(v110 < v120);
        Assert.True(v120Beta < v120);
        Assert.True(v120 > v110);
        Assert.True(v120 >= AppVersion.Parse("1.2.0"));
        Assert.True(v110 <= AppVersion.Parse("1.1.0"));
    }

    // ---- UpdatePlatform ------------------------------------------------------------------------------------------

    [Fact]
    public void ParseSha256Sum_reads_standard_and_binary_manifest_formats()
    {
        var hashA = new string('a', 64);
        var hashB = new string('B', 64);
        var manifest = $"""
            {hashA}  musicspin-1.2.0-win-x64.tar.gz
            {hashB} *./musicspin-1.2.0-linux-x64.tar.gz
            not-a-valid-line
            1234  musicspin-1.2.0-osx-arm64.tar.gz
            """;

        Assert.Equal(hashA, UpdatePlatform.ParseSha256Sum(manifest, "musicspin-1.2.0-win-x64.tar.gz"));
        Assert.Equal(hashB.ToLowerInvariant(), UpdatePlatform.ParseSha256Sum(manifest, "musicspin-1.2.0-linux-x64.tar.gz"));
        Assert.Null(UpdatePlatform.ParseSha256Sum(manifest, "musicspin-1.2.0-osx-arm64.tar.gz"));
        Assert.Null(UpdatePlatform.ParseSha256Sum(manifest, "missing.tar.gz"));
    }

    [Fact]
    public void FindPackageAsset_prefers_tar_gz_and_falls_back_to_zip()
    {
        var version = AppVersion.Parse("1.2.0");
        var zip = new UpdateAsset("musicspin-1.2.0-win-x64.zip", new Uri("https://github.com/vgabi94/MusicSpin/releases/download/v1.2.0/musicspin-1.2.0-win-x64.zip"), 100);
        var tarGz = new UpdateAsset("musicspin-1.2.0-win-x64.tar.gz", new Uri("https://github.com/vgabi94/MusicSpin/releases/download/v1.2.0/musicspin-1.2.0-win-x64.tar.gz"), 100);
        var linux = new UpdateAsset("musicspin-1.2.0-linux-x64.tar.gz", new Uri("https://github.com/vgabi94/MusicSpin/releases/download/v1.2.0/musicspin-1.2.0-linux-x64.tar.gz"), 100);

        Assert.Equal(tarGz, UpdatePlatform.FindPackageAsset([linux, zip, tarGz], version, "win-x64"));
        Assert.Equal(zip, UpdatePlatform.FindPackageAsset([linux, zip], version, "win-x64"));
        Assert.Null(UpdatePlatform.FindPackageAsset([linux], version, "win-x64"));
    }

    [Theory]
    [Trait("Category", "Unhappy")]
    [InlineData("http://github.com/vgabi94/MusicSpin/releases/tag/v1.2.0", false)]
    [InlineData("https://evil.example/vgabi94/MusicSpin/releases/tag/v1.2.0", false)]
    [InlineData("https://github.com/other/repo/releases/tag/v1.2.0", false)]
    [InlineData("https://github.com/vgabi94/MusicSpin/releases/tag/v1.2.0", true)]
    public void IsAllowedReleaseHtmlUri_restricts_to_https_MusicSpin_repo(string url, bool allowed)
        => Assert.Equal(allowed, UpdatePlatform.IsAllowedReleaseHtmlUri(new Uri(url)));

    // ---- GitHubReleaseChecker ------------------------------------------------------------------------------------

    [Fact]
    public async Task Checker_picks_highest_newer_stable_release_ignoring_drafts_and_prereleases()
    {
        HttpRequestMessage? seenRequest = null;
        var json = """
            [
              {
                "tag_name": "v1.3.0-beta.1",
                "draft": false,
                "prerelease": true,
                "html_url": "https://github.com/vgabi94/MusicSpin/releases/tag/v1.3.0-beta.1",
                "assets": []
              },
              {
                "tag_name": "v2.0.0",
                "draft": true,
                "prerelease": false,
                "html_url": "https://github.com/vgabi94/MusicSpin/releases/tag/v2.0.0",
                "assets": []
              },
              {
                "tag_name": "v1.1.5",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/vgabi94/MusicSpin/releases/tag/v1.1.5",
                "assets": []
              },
              {
                "tag_name": "v1.2.0",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/vgabi94/MusicSpin/releases/tag/v1.2.0",
                "published_at": "2026-12-20T10:00:00Z",
                "assets": [
                  {
                    "name": "musicspin-1.2.0-win-x64.tar.gz",
                    "browser_download_url": "https://github.com/vgabi94/MusicSpin/releases/download/v1.2.0/musicspin-1.2.0-win-x64.tar.gz",
                    "size": 12345
                  },
                  {
                    "name": "SHA256SUMS.txt",
                    "browser_download_url": "https://github.com/vgabi94/MusicSpin/releases/download/v1.2.0/SHA256SUMS.txt",
                    "size": 256
                  }
                ]
              }
            ]
            """;

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            seenRequest = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }));

        var checker = new GitHubReleaseChecker(http, time);
        var result = await checker.CheckAsync(AppVersion.Parse("1.1.0"), "win-x64", TestContext.Current.CancellationToken);

        Assert.True(result.IsUpdateAvailable);
        Assert.NotNull(result.Release);
        Assert.Equal("1.2.0", result.Release.Version.DisplayVersion);
        Assert.Equal("v1.2.0", result.Release.TagName);
        Assert.Equal(new Uri("https://github.com/vgabi94/MusicSpin/releases/tag/v1.2.0"), result.Release.HtmlUrl);
        Assert.Equal("musicspin-1.2.0-win-x64.tar.gz", result.Release.PackageAsset?.Name);
        Assert.Equal("SHA256SUMS.txt", result.Release.ChecksumsAsset?.Name);
        Assert.Equal(time.GetUtcNow(), result.CheckedAtUtc);
        Assert.NotNull(seenRequest);
        Assert.Contains(seenRequest.Headers.UserAgent, ua => ua.Product?.Name == "MusicSpin");
        Assert.Contains(seenRequest.Headers.Accept, a => a.MediaType == "application/vnd.github+json");
    }

    [Fact]
    public async Task Checker_reports_up_to_date_when_only_current_or_older_releases_exist_or_404()
    {
        using var httpSame = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""[{"tag_name":"v1.1.0","draft":false,"prerelease":false,"assets":[]}]""", Encoding.UTF8, "application/json"),
        }));
        var resSame = await new GitHubReleaseChecker(httpSame).CheckAsync(AppVersion.Parse("1.1.0"), "linux-x64", TestContext.Current.CancellationToken);
        Assert.False(resSame.IsUpdateAvailable);
        Assert.Null(resSame.Release);

        using var http404 = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var res404 = await new GitHubReleaseChecker(http404).CheckAsync(AppVersion.Parse("1.1.0"), "linux-x64", TestContext.Current.CancellationToken);
        Assert.False(res404.IsUpdateAvailable);
        Assert.Null(res404.Release);
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public async Task Checker_sanitizes_untrusted_release_html_url_and_drops_http_assets()
    {
        var json = """
            [
              {
                "tag_name": "v1.2.0",
                "draft": false,
                "prerelease": false,
                "html_url": "http://evil.example/phish",
                "assets": [
                  {
                    "name": "musicspin-1.2.0-win-x64.tar.gz",
                    "browser_download_url": "http://insecure.example/musicspin-1.2.0-win-x64.tar.gz",
                    "size": 100
                  }
                ]
              }
            ]
            """;
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }));

        var result = await new GitHubReleaseChecker(http).CheckAsync(AppVersion.Parse("1.1.0"), "win-x64", TestContext.Current.CancellationToken);
        Assert.True(result.IsUpdateAvailable);
        Assert.Equal(new Uri("https://github.com/vgabi94/MusicSpin/releases/tag/v1.2.0"), result.Release!.HtmlUrl);
        Assert.Null(result.Release.PackageAsset);
    }

    [Theory]
    [Trait("Category", "Unhappy")]
    [InlineData(HttpStatusCode.Forbidden, UpdateFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.TooManyRequests, UpdateFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, UpdateFailureKind.Network)]
    public async Task Checker_maps_http_error_statuses(HttpStatusCode status, UpdateFailureKind expected)
    {
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(status)));
        var ex = await Assert.ThrowsAsync<UpdateException>(() =>
            new GitHubReleaseChecker(http).CheckAsync(AppVersion.Parse("1.1.0"), "win-x64", TestContext.Current.CancellationToken));
        Assert.Equal(expected, ex.Kind);
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public async Task Checker_maps_network_and_malformed_json_errors()
    {
        using var netHttp = new HttpClient(new StubHttpHandler(_ => throw new HttpRequestException("offline")));
        var netEx = await Assert.ThrowsAsync<UpdateException>(() =>
            new GitHubReleaseChecker(netHttp).CheckAsync(AppVersion.Parse("1.1.0"), "win-x64", TestContext.Current.CancellationToken));
        Assert.Equal(UpdateFailureKind.Network, netEx.Kind);

        using var badJson = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{ invalid", Encoding.UTF8, "application/json"),
        }));
        var jsonEx = await Assert.ThrowsAsync<UpdateException>(() =>
            new GitHubReleaseChecker(badJson).CheckAsync(AppVersion.Parse("1.1.0"), "win-x64", TestContext.Current.CancellationToken));
        Assert.Equal(UpdateFailureKind.InvalidResponse, jsonEx.Kind);
    }

    // ---- UpdatePackagePreparer -----------------------------------------------------------------------------------

    [Fact]
    public async Task Preparer_downloads_verifies_extracts_tar_gz_and_skips_usrdata()
    {
        var installDir = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var stagingRoot = Directory.CreateDirectory(Path.Combine(_root, "staging")).FullName;
        var archiveBytes = CreateTarGz(new Dictionary<string, string>
        {
            ["./MusicSpin.exe"] = "new-app-binary",
            ["./music-spin.exe"] = "new-cli-binary",
            ["./docs/README.md"] = "new docs",
            ["./.usrdata/settings.json"] = "should-not-extract",
        });
        var sha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var release = MakeRelease("1.2.0", "win-x64", "musicspin-1.2.0-win-x64.tar.gz", archiveBytes.Length);

        using var http = new HttpClient(new StubHttpHandler(req =>
            req.RequestUri == release.ChecksumsAsset!.DownloadUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha}  {release.PackageAsset!.Name}\n") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) }));

        var stages = new List<UpdateStage>();
        var progress = new SyncProgress<UpdateProgress>(p => stages.Add(p.Stage));
        var preparer = new UpdatePackagePreparer(http);

        using var prepared = await preparer.DownloadAndPrepareAsync(release, "win-x64", installDir, progress, stagingRoot, TestContext.Current.CancellationToken);

        Assert.Equal("new-app-binary", File.ReadAllText(Path.Combine(prepared.ExtractedDirectory, "MusicSpin.exe")));
        Assert.Equal("new-cli-binary", File.ReadAllText(Path.Combine(prepared.ExtractedDirectory, "music-spin.exe")));
        Assert.Equal("new docs", File.ReadAllText(Path.Combine(prepared.ExtractedDirectory, "docs", "README.md")));
        Assert.False(Directory.Exists(Path.Combine(prepared.ExtractedDirectory, ".usrdata")));
        Assert.Contains(UpdateStage.Downloading, stages);
        Assert.Contains(UpdateStage.Verifying, stages);
        Assert.Contains(UpdateStage.Extracting, stages);
    }

    [Fact]
    public async Task Preparer_supports_zip_archive_fallback()
    {
        var installDir = Directory.CreateDirectory(Path.Combine(_root, "install-zip")).FullName;
        var stagingRoot = Directory.CreateDirectory(Path.Combine(_root, "staging-zip")).FullName;
        var archiveBytes = CreateZip(new Dictionary<string, string>
        {
            ["MusicSpin"] = "linux-app",
            ["music-spin"] = "linux-cli",
        });
        var sha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var release = MakeRelease("1.2.0", "linux-x64", "musicspin-1.2.0-linux-x64.zip", archiveBytes.Length);

        using var http = new HttpClient(new StubHttpHandler(req =>
            req.RequestUri == release.ChecksumsAsset!.DownloadUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha}  {release.PackageAsset!.Name}\n") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) }));

        using var prepared = await new UpdatePackagePreparer(http).DownloadAndPrepareAsync(
            release, "linux-x64", installDir, stagingRoot: stagingRoot, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("linux-app", File.ReadAllText(Path.Combine(prepared.ExtractedDirectory, "MusicSpin")));
        Assert.Equal("linux-cli", File.ReadAllText(Path.Combine(prepared.ExtractedDirectory, "music-spin")));
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public async Task Preparer_rejects_checksum_mismatch_and_cleans_up_staging()
    {
        var installDir = Directory.CreateDirectory(Path.Combine(_root, "install-badsha")).FullName;
        var stagingRoot = Directory.CreateDirectory(Path.Combine(_root, "staging-badsha")).FullName;
        var archiveBytes = CreateTarGz(new Dictionary<string, string> { ["MusicSpin.exe"] = "app", ["music-spin.exe"] = "cli" });
        var wrongSha = new string('0', 64);
        var release = MakeRelease("1.2.0", "win-x64", "musicspin-1.2.0-win-x64.tar.gz", archiveBytes.Length);

        using var http = new HttpClient(new StubHttpHandler(req =>
            req.RequestUri == release.ChecksumsAsset!.DownloadUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{wrongSha}  {release.PackageAsset!.Name}\n") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) }));

        var ex = await Assert.ThrowsAsync<UpdateException>(() =>
            new UpdatePackagePreparer(http).DownloadAndPrepareAsync(release, "win-x64", installDir, stagingRoot: stagingRoot, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(UpdateFailureKind.IntegrityFailed, ex.Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public async Task Preparer_rejects_path_traversal_in_archive()
    {
        var installDir = Directory.CreateDirectory(Path.Combine(_root, "install-slip")).FullName;
        var stagingRoot = Directory.CreateDirectory(Path.Combine(_root, "staging-slip")).FullName;
        var archiveBytes = CreateZip(new Dictionary<string, string>
        {
            ["../escaped.txt"] = "evil",
            ["MusicSpin.exe"] = "app",
            ["music-spin.exe"] = "cli",
        });
        var sha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var release = MakeRelease("1.2.0", "win-x64", "musicspin-1.2.0-win-x64.zip", archiveBytes.Length);

        using var http = new HttpClient(new StubHttpHandler(req =>
            req.RequestUri == release.ChecksumsAsset!.DownloadUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha}  {release.PackageAsset!.Name}\n") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) }));

        var ex = await Assert.ThrowsAsync<UpdateException>(() =>
            new UpdatePackagePreparer(http).DownloadAndPrepareAsync(release, "win-x64", installDir, stagingRoot: stagingRoot, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(UpdateFailureKind.ExtractionFailed, ex.Kind);
        Assert.False(File.Exists(Path.Combine(stagingRoot, "escaped.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public async Task Preparer_rejects_missing_asset_missing_checksums_and_incomplete_payload()
    {
        var installDir = Directory.CreateDirectory(Path.Combine(_root, "install-invalid")).FullName;
        var stagingRoot = Directory.CreateDirectory(Path.Combine(_root, "staging-invalid")).FullName;
        using var unusedHttp = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var preparer = new UpdatePackagePreparer(unusedHttp);

        var noAsset = new UpdateRelease(AppVersion.Parse("1.2.0"), "v1.2.0", UpdatePlatform.ReleaseTagUri("v1.2.0"), null, null, null);
        var exMissing = await Assert.ThrowsAsync<UpdateException>(() =>
            preparer.DownloadAndPrepareAsync(noAsset, "win-x64", installDir, stagingRoot: stagingRoot, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(UpdateFailureKind.MissingAsset, exMissing.Kind);

        var noChecksums = noAsset with
        {
            PackageAsset = new UpdateAsset("musicspin-1.2.0-win-x64.tar.gz", new Uri("https://github.com/vgabi94/MusicSpin/releases/download/v1.2.0/musicspin-1.2.0-win-x64.tar.gz"), 10),
        };
        var exNoSums = await Assert.ThrowsAsync<UpdateException>(() =>
            preparer.DownloadAndPrepareAsync(noChecksums, "win-x64", installDir, stagingRoot: stagingRoot, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(UpdateFailureKind.IntegrityFailed, exNoSums.Kind);

        var incompleteBytes = CreateTarGz(new Dictionary<string, string> { ["README.md"] = "only readme" });
        var sha = Convert.ToHexStringLower(SHA256.HashData(incompleteBytes));
        var incompleteRelease = MakeRelease("1.2.0", "osx-arm64", "musicspin-1.2.0-osx-arm64.tar.gz", incompleteBytes.Length);
        using var incompleteHttp = new HttpClient(new StubHttpHandler(req =>
            req.RequestUri == incompleteRelease.ChecksumsAsset!.DownloadUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha}  {incompleteRelease.PackageAsset!.Name}\n") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(incompleteBytes) }));

        var exIncomplete = await Assert.ThrowsAsync<UpdateException>(() =>
            new UpdatePackagePreparer(incompleteHttp).DownloadAndPrepareAsync(incompleteRelease, "osx-arm64", installDir, stagingRoot: stagingRoot, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(UpdateFailureKind.InvalidPackage, exIncomplete.Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public async Task Preparer_fails_before_download_when_install_directory_missing()
    {
        var calls = 0;
        using var http = new HttpClient(new StubHttpHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var release = MakeRelease("1.2.0", "win-x64", "musicspin-1.2.0-win-x64.tar.gz", 10);

        var ex = await Assert.ThrowsAsync<UpdateException>(() =>
            new UpdatePackagePreparer(http).DownloadAndPrepareAsync(release, "win-x64", Path.Combine(_root, "does-not-exist"), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(UpdateFailureKind.InstallNotWritable, ex.Kind);
        Assert.Equal(0, calls);
    }

    // ---- StagedUpdateApplier & Settings persistence --------------------------------------------------------------

    [Fact]
    public void ApplyInPlace_replaces_app_files_and_preserves_usrdata()
    {
        var installDir = Directory.CreateDirectory(Path.Combine(_root, "app-live")).FullName;
        var extractedDir = Directory.CreateDirectory(Path.Combine(_root, "app-new")).FullName;
        var backupDir = Path.Combine(_root, "app-backup");

        File.WriteAllText(Path.Combine(installDir, "MusicSpin"), "v1.1.0");
        File.WriteAllText(Path.Combine(installDir, "music-spin"), "cli-1.1.0");
        Directory.CreateDirectory(Path.Combine(installDir, "docs"));
        File.WriteAllText(Path.Combine(installDir, "docs", "old.md"), "old-doc");

        var userData = Directory.CreateDirectory(Path.Combine(installDir, ".usrdata")).FullName;
        File.WriteAllText(Path.Combine(userData, "settings.json"), """{"theme":"light"}""");
        File.WriteAllText(Path.Combine(userData, "library.db"), "user-library-bytes");

        File.WriteAllText(Path.Combine(extractedDir, "MusicSpin"), "v1.2.0");
        File.WriteAllText(Path.Combine(extractedDir, "music-spin"), "cli-1.2.0");
        Directory.CreateDirectory(Path.Combine(extractedDir, "docs"));
        File.WriteAllText(Path.Combine(extractedDir, "docs", "README.md"), "new-doc");
        // Even if a rogue .usrdata appeared in extracted, ApplyInPlace must skip it.
        Directory.CreateDirectory(Path.Combine(extractedDir, ".usrdata"));
        File.WriteAllText(Path.Combine(extractedDir, ".usrdata", "settings.json"), """{"theme":"corrupted"}""");

        StagedUpdateApplier.ApplyInPlace(extractedDir, installDir, backupDir);

        Assert.Equal("v1.2.0", File.ReadAllText(Path.Combine(installDir, "MusicSpin")));
        Assert.Equal("cli-1.2.0", File.ReadAllText(Path.Combine(installDir, "music-spin")));
        Assert.Equal("new-doc", File.ReadAllText(Path.Combine(installDir, "docs", "README.md")));
        Assert.False(File.Exists(Path.Combine(installDir, "docs", "old.md")));
        Assert.Equal("""{"theme":"light"}""", File.ReadAllText(Path.Combine(userData, "settings.json")));
        Assert.Equal("user-library-bytes", File.ReadAllText(Path.Combine(userData, "library.db")));
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public void ApplyInPlace_rolls_back_previous_files_when_a_later_file_is_locked()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Exclusive file sharing lock used to simulate mid-swap failure on Windows
        }

        var installDir = Directory.CreateDirectory(Path.Combine(_root, "app-rollback")).FullName;
        var extractedDir = Directory.CreateDirectory(Path.Combine(_root, "app-rollback-new")).FullName;
        var backupDir = Path.Combine(_root, "app-rollback-backup");

        File.WriteAllText(Path.Combine(installDir, "a-first.dll"), "old-first");
        File.WriteAllText(Path.Combine(installDir, "z-locked.dll"), "old-locked");
        File.WriteAllText(Path.Combine(extractedDir, "a-first.dll"), "new-first");
        File.WriteAllText(Path.Combine(extractedDir, "z-locked.dll"), "new-locked");

        using var lockStream = new FileStream(Path.Combine(installDir, "z-locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var ex = Assert.Throws<UpdateException>(() => StagedUpdateApplier.ApplyInPlace(extractedDir, installDir, backupDir));
        Assert.Equal(UpdateFailureKind.InstallFailed, ex.Kind);
        Assert.Equal("old-first", File.ReadAllText(Path.Combine(installDir, "a-first.dll")));
    }

    [Fact]
    public void ConsumeDeferredError_reads_once_and_deletes_the_error_file()
    {
        var data = new DataDirectory(Path.Combine(_root, "deferred"), DataDirectorySource.Override);
        Directory.CreateDirectory(data.Path);
        Assert.Null(StagedUpdateApplier.ConsumeDeferredError(data));

        var errorPath = Path.Combine(data.Path, UpdatePlatform.UpdateErrorFileName);
        File.WriteAllText(errorPath, "Update rolled back due to locked file.");

        Assert.Equal("Update rolled back due to locked file.", StagedUpdateApplier.ConsumeDeferredError(data));
        Assert.False(File.Exists(errorPath));
        Assert.Null(StagedUpdateApplier.ConsumeDeferredError(data));
    }

    [Fact]
    public void Windows_apply_script_quotes_paths_skips_usrdata_and_forwards_data_dir()
    {
        var script = StagedUpdateApplier.BuildWindowsApplyScript(
            @"C:\Temp\o'hare\staging",
            @"C:\Temp\o'hare\staging\extracted",
            @"C:\Apps\MusicSpin",
            @"C:\Temp\o'hare\staging\backup",
            4242,
            @"C:\Apps\MusicSpin\MusicSpin.exe",
            @"D:\My'Data\music",
            @"D:\My'Data\music\update-error.txt");

        Assert.Contains("'C:\\Temp\\o''hare\\staging'", script, StringComparison.Ordinal);
        Assert.Contains("$_.Name -ine '.usrdata'", script, StringComparison.Ordinal);
        Assert.Contains("'--data-dir', 'D:\\My''Data\\music'", script, StringComparison.Ordinal);
        Assert.Contains("$parentPid = 4242", script, StringComparison.Ordinal);
    }

    [Fact]
    public void AppSettings_persists_CheckForUpdatesAtStartup_and_LastUpdateCheckUtc()
    {
        var data = new DataDirectory(Path.Combine(_root, "settings"), DataDirectorySource.Override);
        var store = new SettingsStore(data);
        var defaults = store.Load();
        Assert.True(defaults.CheckForUpdatesAtStartup);
        Assert.Null(defaults.LastUpdateCheckUtc);

        var checkedAt = new DateTimeOffset(2026, 12, 20, 15, 30, 0, TimeSpan.Zero);
        store.Save(defaults with { CheckForUpdatesAtStartup = false, LastUpdateCheckUtc = checkedAt });

        var reloaded = store.Load();
        Assert.False(reloaded.CheckForUpdatesAtStartup);
        Assert.Equal(checkedAt, reloaded.LastUpdateCheckUtc);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private static UpdateRelease MakeRelease(string version, string rid, string assetName, long size)
    {
        var parsed = AppVersion.Parse(version);
        var tag = $"v{version}";
        return new UpdateRelease(
            parsed,
            tag,
            UpdatePlatform.ReleaseTagUri(tag),
            new UpdateAsset(assetName, new Uri($"https://github.com/vgabi94/MusicSpin/releases/download/{tag}/{assetName}"), size),
            new UpdateAsset("SHA256SUMS.txt", new Uri($"https://github.com/vgabi94/MusicSpin/releases/download/{tag}/SHA256SUMS.txt"), 128),
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    }

    private static byte[] CreateTarGz(Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(bytes),
                };
                writer.WriteEntry(entry);
            }
        }

        return ms.ToArray();
    }

    private static byte[] CreateZip(Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.Write(content);
            }
        }

        return ms.ToArray();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(request));
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
