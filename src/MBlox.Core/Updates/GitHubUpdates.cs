using System.Net;
using System.Globalization;
using System.Text.Json;
using System.Security.Cryptography;

namespace MBlox.Core.Updates;

public sealed class UpdateRateLimitException(DateTimeOffset retryAt)
    : HttpRequestException("GitHub update requests are rate limited.", null, HttpStatusCode.TooManyRequests)
{
    public DateTimeOffset RetryAt { get; } = retryAt;
}

public sealed class GitHubUpdates(HttpClient http, Version installed, TimeProvider? clock = null)
{
    public const string Latest = $"https://api.github.com/repos/{ReleasePackage.Repository}/releases/latest";
    const long MaxInstaller = 256 * 1024 * 1024;
    const int MaxSignature = 1024;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _rateGate = new();
    private DateTimeOffset _retryAt;

    public DateTimeOffset? RetryAt
    {
        get { lock (_rateGate) return _retryAt > _clock.GetUtcNow() ? _retryAt : null; }
    }

    private void CheckRateLimit()
    {
        if (RetryAt is DateTimeOffset until) throw new UpdateRateLimitException(until);
    }

    private UpdateRateLimitException? RateLimit(HttpResponseMessage response)
    {
        var headers = response.Headers;
        bool exhausted = headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
            remaining.Any(v => v.Trim() == "0");
        var retry = headers.RetryAfter;
        if (response.StatusCode != HttpStatusCode.TooManyRequests &&
            !(response.StatusCode == HttpStatusCode.Forbidden && (exhausted || retry != null))) return null;

        var now = _clock.GetUtcNow();
        DateTimeOffset? until = retry?.Date;
        if (retry?.Delta is TimeSpan delta)
            until = now + (delta > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delta);
        if ((exhausted || until == null || until <= now) &&
            headers.TryGetValues("X-RateLimit-Reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) &&
            seconds is >= 0 and <= 253402300799)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (reset > now && (until == null || reset > until)) until = reset;
        }
        // Default to a short cooldown when no usable server deadline is supplied.
        var next = until is DateTimeOffset supplied && supplied > now
            ? supplied : now.AddMinutes(1);
        if (next > now.AddDays(1)) next = now.AddDays(1);
        lock (_rateGate)
        {
            if (next > _retryAt) _retryAt = next;
            return new UpdateRateLimitException(_retryAt);
        }
    }

    private sealed record Release(string? tag_name, bool? draft, bool? prerelease, string? body, Asset?[]? assets);
    private sealed record Asset(string? name, string? state, long size, string? browser_download_url, string? digest);

    public async Task<ReleasePackage?> CheckAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await GetAsync(new Uri(Latest), false, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var json = await ReadLimitedAsync(response, 1024 * 1024, timeout.Token);
        var release = JsonSerializer.Deserialize<Release>(json) ?? throw new InvalidDataException();
        if (release.draft == true || release.prerelease == true) return null;
        if (release.draft == null || release.prerelease == null) throw new InvalidDataException();
        var version = ReleasePackage.ParseTag(release.tag_name);
        if (version == null || version <= installed) return null;

        var prefix = $"https://github.com/{ReleasePackage.Repository}/releases/download/{release.tag_name}/";
        Asset Require(string name, long limit)
        {
            var matches = release.assets?.Where(a => a?.name == name).ToArray();
            if (matches is not [{ state: "uploaded" } asset] || asset.size <= 0 ||
                asset.size > limit || asset.browser_download_url != prefix + name)
                throw new InvalidDataException("Missing or invalid release asset.");
            return asset;
        }

        var setup = Require(ReleasePackage.FileName, MaxInstaller);
        var signature = Require(ReleasePackage.FileName + ".sig", MaxSignature);
        var notes = (release.body ?? "").Split('\n').Select(s => s.Trim().TrimStart('-', '*', ' ', '•'))
            .Where(s => s.Length > 0 && !s.StartsWith('#')).Take(3)
            .Select(s => "• " + (s.Length > 90 ? s[..89] + "…" : s));
        return new(version, new(setup.browser_download_url!), setup.size, setup.digest,
            new(signature.browser_download_url!), string.Join(Environment.NewLine, notes));
    }

    // Only called by the explicit Update action. Do not fetch even the signature while checking.
    public async Task<VerifiedInstaller> DownloadAsync(ReleasePackage release, byte[] publicKey,
        string stagingRoot, IProgress<int> progress, CancellationToken token)
    {
        if (release.Version <= installed || release.Size is <= 0 or > MaxInstaller)
            throw new InvalidDataException();
        using var key = RSA.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out int consumed);
        if (consumed != publicKey.Length || key.KeySize < 2048) throw new CryptographicException();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        token = timeout.Token;
        using var sigResponse = await GetAsync(release.Signature, true, token);
        var signature = await ReadLimitedAsync(sigResponse, MaxSignature, token);
        if (signature.Length != key.KeySize / 8) throw new CryptographicException();

        using var response = await GetAsync(release.Installer, true, token);
        if (response.Content.Headers.ContentLength is long length && length != release.Size)
            throw new InvalidDataException();
        var directory = Directory.CreateDirectory(Path.Combine(stagingRoot, Guid.NewGuid().ToString("N")));
        var path = Path.Combine(directory.FullName, ReleasePackage.FileName);
        FileStream? locked = null;
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await using var source = await response.Content.ReadAsStreamAsync(token);
                byte[] buffer = new byte[65536];
                int last = -1;
                while (await source.ReadAsync(buffer, token) is > 0 and var count)
                {
                    if (file.Position + count > release.Size) throw new InvalidDataException();
                    await file.WriteAsync(buffer.AsMemory(0, count), token);
                    int percent = (int)(file.Position * 100 / release.Size);
                    if (percent != last) progress.Report(last = percent);
                }
                if (file.Position != release.Size) throw new InvalidDataException();
            }

            // Hash the file on disk and keep it read-only through CreateProcess on Windows.
            locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            var hash = await SHA256.HashDataAsync(locked, token);
            if (locked.Length != release.Size ||
                (release.Digest != null && !string.Equals(release.Digest, "sha256:" + Convert.ToHexString(hash), StringComparison.OrdinalIgnoreCase)) ||
                !key.VerifyData(ReleasePackage.SignedBytes(release.Version, hash), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new CryptographicException("Invalid update signature or digest.");
            token.ThrowIfCancellationRequested();
            return new VerifiedInstaller(locked);
        }
        catch
        {
            locked?.Dispose();
            VerifiedInstaller.Clean(path);
            throw;
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, bool asset, CancellationToken token)
    {
        for (int i = 0; i < 5; i++)
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !(asset ? uri.Host is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"
                        : uri.AbsoluteUri == Latest)) throw new InvalidDataException("Unexpected release URL.");
            token.ThrowIfCancellationRequested();
            CheckRateLimit();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("MBlox/" + installed.ToString(3));
            request.Headers.Accept.ParseAdd(asset ? "application/octet-stream" : "application/vnd.github+json");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK || (!asset && response.StatusCode == HttpStatusCode.NotFound))
                return response;
            using (response)
            {
                if (RateLimit(response) is { } limit) throw limit;
                if (!asset || (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not Uri location)
                    throw new HttpRequestException("GitHub release request failed.", null, response.StatusCode);
                uri = new Uri(uri, location);
            }
        }
        throw new HttpRequestException("Too many redirects.");
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int max, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var bytes = new byte[max + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (count > max) throw new InvalidDataException();
        return bytes[..count];
    }
}
