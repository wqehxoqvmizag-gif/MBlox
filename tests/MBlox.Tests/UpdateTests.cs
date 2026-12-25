using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MBlox.Core.Updates;

namespace MBlox.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("MB-update-test-").FullName;
    private readonly FakeGitHub _github = new();
    private readonly HttpClient _http;
    private readonly GitHubUpdates _updates;
    private readonly TestClock _clock = new();
    private readonly List<int> _progress = [];
    private readonly byte[] _installer = RandomNumberGenerator.GetBytes(200000);
    private string Staging => Path.Combine(_root, "staging");

    public UpdateTests()
    {
        _http = new(_github);
        _updates = new(_http, new Version(0, 9, 0, 0), _clock);
        Release();
    }

    private void Release(string tag = "v0.10.0", bool draft = false, bool prerelease = false,
        string? digest = null, long? size = null, string? baseUrl = null, bool signature = true, bool duplicate = false)
    {
        var prefix = baseUrl ?? $"https://github.com/{ReleasePackage.Repository}/releases/download/{tag}/";
        object Asset(string name, long length, string? hash) => new
            { name, size = length, state = "uploaded", browser_download_url = prefix + name, digest = hash };
        var file = Asset(ReleasePackage.FileName, size ?? _installer.Length, digest);
        List<object> assets = [file];
        if (signature) assets.Add(Asset(ReleasePackage.FileName + ".sig", 256, null));
        if (duplicate) assets.Add(file);
        _github.Metadata = JsonSerializer.Serialize(new
        {
            tag_name = tag, draft, prerelease, assets,
            body = "## Changes\r\n- a\n* b\n\nc\nd"
        });
    }

    [Theory]
    [InlineData("v0.10.0", true)]
    [InlineData("0.9.1", true)]
    [InlineData("V1.0.0", true)]
    [InlineData("v0.9.0", false)]
    [InlineData("0.8.99", false)]
    [InlineData("v0.10.0-preview.3", false)]
    [InlineData("2.0", false)]
    [InlineData("2.0.0.0", false)]
    [InlineData("2.00.0", false)]
    [InlineData("65535.0.0", false)]
    [InlineData("v1.0.0/../x", false)]
    [InlineData("v2.0.0\n", false)]
    [InlineData("", false)]
    public async Task OnlyNewerStableTagsAreOffered(string tag, bool offered)
    {
        Release(tag);
        var package = await _updates.CheckAsync(default);
        Assert.Equal(offered, package != null);
        if (offered) Assert.Equal(string.Join(Environment.NewLine, "• a", "• b", "• c"), package!.Notes);
        Assert.Equal([GitHubUpdates.Latest], _github.Requests);
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task DraftPreviewAndMissingReleaseDoNotDownload()
    {
        Release(draft: true);
        Assert.Null(await _updates.CheckAsync(default));
        Release(prerelease: true);
        Assert.Null(await _updates.CheckAsync(default));
        _github.Status = HttpStatusCode.NotFound;
        Assert.Null(await _updates.CheckAsync(default));
        Assert.All(_github.Requests, url => Assert.Equal(GitHubUpdates.Latest, url));
    }

    [Fact]
    public async Task FaultsDoNotPreventManualRetry()
    {
        _github.Status = HttpStatusCode.Forbidden;
        await Assert.ThrowsAsync<HttpRequestException>(() => _updates.CheckAsync(default));
        _github.Status = HttpStatusCode.OK;
        _github.Metadata = "{";
        await Assert.ThrowsAsync<JsonException>(() => _updates.CheckAsync(default));
        _github.Metadata = new string('x', 1024 * 1024 + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => _updates.CheckAsync(default));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _updates.CheckAsync(cancel.Token));
        Release();
        Assert.NotNull(await _updates.CheckAsync(default));
    }

    [Theory]
    [InlineData(429, "30", null, 30)]
    [InlineData(403, "75", null, 75)]
    [InlineData(403, null, "120", 120)]
    [InlineData(429, null, null, 60)]
    [InlineData(429, "864000", null, 86400)]
    public async Task RateLimitBlocksRequestsUntilRetryDeadline(int status, string? retry, string? reset, int delay)
    {
        _github.Status = (HttpStatusCode)status;
        _github.RetryAfter = retry;
        if (reset != null)
        {
            _github.RateLimitRemaining = "0";
            _github.RateLimitReset = _clock.Now.AddSeconds(int.Parse(reset)).ToUnixTimeSeconds().ToString();
        }
        var first = await Assert.ThrowsAsync<UpdateRateLimitException>(() => _updates.CheckAsync(default));
        Assert.Equal(_clock.Now.AddSeconds(delay), first.RetryAt);
        Assert.Equal(first.RetryAt, _updates.RetryAt);
        _github.Status = HttpStatusCode.OK;
        _clock.Now = first.RetryAt.AddSeconds(-1);
        var second = await Assert.ThrowsAsync<UpdateRateLimitException>(() => _updates.CheckAsync(default));
        Assert.Equal(first.RetryAt, second.RetryAt);
        Assert.Single(_github.Requests);
        _clock.Now = first.RetryAt;
        Assert.Null(_updates.RetryAt);
        Assert.NotNull(await _updates.CheckAsync(default));
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task RateLimitHonorsHttpDateWithoutMakingExtraRequests()
    {
        _github.Status = HttpStatusCode.TooManyRequests;
        var until = _clock.Now.AddSeconds(90);
        _github.RetryAfter = until.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var result = await Assert.ThrowsAsync<UpdateRateLimitException>(() => _updates.CheckAsync(default));
        Assert.Equal(until, result.RetryAt);
        Assert.Single(_github.Requests);
    }

    [Fact]
    public async Task ForbidWithoutRateLimitEvidenceDoesNotBlockManualCheck()
    {
        _github.Status = HttpStatusCode.Forbidden;
        _github.RateLimitRemaining = "34";
        _github.RateLimitReset = _clock.Now.AddMinutes(20).ToUnixTimeSeconds().ToString();
        await Assert.ThrowsAsync<HttpRequestException>(() => _updates.CheckAsync(default));
        Assert.Null(_updates.RetryAt);
        _github.Status = HttpStatusCode.OK;
        Assert.NotNull(await _updates.CheckAsync(default));
    }

    [Fact]
    public async Task RejectsAmbiguousExternalIncompleteAndOversizedAssets()
    {
        Release(duplicate: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _updates.CheckAsync(default));
        Release(baseUrl: "https://github.com/other/project/");
        await Assert.ThrowsAsync<InvalidDataException>(() => _updates.CheckAsync(default));
        Release(signature: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => _updates.CheckAsync(default));
        Release(size: long.MaxValue);
        await Assert.ThrowsAsync<InvalidDataException>(() => _updates.CheckAsync(default));
        Assert.All(_github.Requests, url => Assert.Equal(GitHubUpdates.Latest, url));
    }

    private byte[] Sign(string version = "0.10.0")
    {
        using var key = RSA.Create(2048);
        _github.Package = _installer;
        _github.Signature = key.SignData(ReleasePackage.SignedBytes(Version.Parse(version), SHA256.HashData(_installer)),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return key.ExportSubjectPublicKeyInfo();
    }

    private async Task<VerifiedInstaller> Download(byte[] key, CancellationToken token = default,
        Action<int>? onProgress = null)
    {
        var offer = await _updates.CheckAsync(token);
        Assert.NotNull(offer);
        return await _updates.DownloadAsync(offer, key, Staging, new ImmediateProgress(onProgress ?? _progress.Add), token);
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("signature")]
    [InlineData("tampered")]
    [InlineData("truncated")]
    [InlineData("wrong-key")]
    [InlineData("replay")]
    [InlineData("redirect")]
    [InlineData("missing")]
    public async Task InvalidPackagesNeverReachSetup(string failure)
    {
        var key = Sign(failure == "replay" ? "0.8.1" : "0.10.0");
        switch (failure)
        {
            case "digest": Release(digest: "sha256:00"); break;
            case "signature": _github.Signature[0] ^= 1; break;
            case "tampered": _github.Package[0] ^= 1; break;
            case "truncated": _github.Package = _installer[..^1]; break;
            case "wrong-key": using (var other = RSA.Create(2048)) key = other.ExportSubjectPublicKeyInfo(); break;
            case "redirect": _github.Redirect = "https://release-assets.githubusercontent.com.invalid/setup"; break;
            case "missing": _github.Signature = []; break;
        }
        var error = await Record.ExceptionAsync(() => Download(key));
        Assert.True(error is CryptographicException or InvalidDataException, error?.ToString());
        Assert.DoesNotContain(_github.Requests, u => u.Contains(".invalid"));
        Assert.False(Directory.Exists(Staging) && Directory.EnumerateFileSystemEntries(Staging).Any());
    }

    [Fact]
    public async Task CancellationAndDeferRemoveTemporaryFiles()
    {
        var key = Sign();
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Download(key, cancel.Token, _ => cancel.Cancel()));
        Assert.Empty(Directory.GetFileSystemEntries(Staging));
        var verified = await Download(key);
        verified.Dispose();
        Assert.Empty(Directory.GetFileSystemEntries(Staging));
        Assert.Throws<InvalidOperationException>(() => verified.Start(_root, _ => Assert.Fail()));
    }

    [Fact]
    public void CleanupOnlyDeletesStaleStagedInstallers()
    {
        string Create(string folder, string name, int days)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Staging, folder)).FullName, name);
            File.WriteAllText(path, "keep unless stale installer");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
            return path;
        }
        var id = Guid.NewGuid().ToString("N");
        var old = Create(id, ReleasePackage.FileName, 2);
        var other = Create(id, "settings.json", 2);
        var current = Create(Guid.NewGuid().ToString("N"), ReleasePackage.FileName, 0);
        var unknown = Create("unrelated", ReleasePackage.FileName, 2);
        MBlox.Desktop.UI.ToolStorage.ClearOldInstallers(Staging, DateTime.UtcNow.AddDays(-1));
        Assert.False(File.Exists(old));
        Assert.All(new[] { other, current, unknown }, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task VerifiedHandoffUpdatesOneTemporaryCopyOnlyAfterConsent()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "Programs", "M B")).FullName;
        var app = Path.Combine(target, "MBlox.exe");
        File.WriteAllText(app, "old");
        var data = new[] { "Portal/Sessions/account", "Portal/history", "launcher.json", "GameFlags/flags",
            "Profiles/default", "Backups/flags", "Roblox/Player" }.Select(p => Path.Combine(_root, "data", p)).ToArray();
        foreach (var path in data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, path);
        }
        _github.Redirect = "https://release-assets.githubusercontent.com/test-asset";
        Release(digest: "sha256:" + Convert.ToHexStringLower(SHA256.HashData(_installer)));
        using var verified = await Download(Sign());
        Assert.Equal(100, _progress.Last());
        Assert.True(_progress.SequenceEqual(_progress.Distinct().Order()));
        Assert.Throws<IOException>(() => verified.Start(target, _ => throw new IOException("Unable to start")));
        Assert.Equal("old", File.ReadAllText(app));
        verified.Start(target, info =>
        {
            Assert.False(info.UseShellExecute);
            Assert.Equal(ReleasePackage.FileName, Path.GetFileName(info.FileName));
            Assert.Equal(["/SP-", "/NORESTART", "/MBUPDATE=1", "/DIR=" + target], info.ArgumentList);
            Assert.Equal(_installer, File.ReadAllBytes(info.FileName));
            // Stand-in for Inno Setup on non-Windows test hosts.
            File.Copy(info.FileName, Path.Combine(info.ArgumentList.Last()[5..], "MBlox.exe"), true);
        });
        Assert.Throws<InvalidOperationException>(() => verified.Start(target, _ => Assert.Fail()));
        Assert.Equal(_installer, File.ReadAllBytes(app));
        Assert.Single(Directory.GetFiles(_root, "MBlox.exe", SearchOption.AllDirectories));
        Assert.All(data, path => Assert.Equal(path, File.ReadAllText(path)));
    }

    private sealed class ImmediateProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2025-01-02T03:04:05Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string Metadata = "";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public byte[] Package = [], Signature = [];
        public string? Redirect;
        public string? RetryAfter, RateLimitRemaining, RateLimitReset;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Null(request.Headers.Authorization);
            Assert.NotEmpty(request.Headers.UserAgent);
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            if (url == GitHubUpdates.Latest)
            {
                var response = new HttpResponseMessage(Status) { Content = new StringContent(Metadata) };
                if (RetryAfter != null) response.Headers.TryAddWithoutValidation("Retry-After", RetryAfter);
                if (RateLimitRemaining != null) response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", RateLimitRemaining);
                if (RateLimitReset != null) response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", RateLimitReset);
                return Task.FromResult(response);
            }
            if (url.EndsWith(".sig"))
                return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(Signature) });
            if (Redirect != null && url != Redirect)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(Redirect) } });
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(Package) });
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_root, true);
    }
}
