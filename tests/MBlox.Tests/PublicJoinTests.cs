using System.Text.Json;
using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class PublicJoinTests
{
    private static readonly Guid Job = Guid.Parse("2368404b-c865-4815-a673-77c17a12960f");
    private static readonly Guid Other = Guid.Parse("e6cce1e0-b631-400b-b2be-3d37e9e9a1f8");
    private static Task NoWait(TimeSpan _, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
    private static JsonElement Page(Guid? row = null, string? next = null) =>
        JsonSerializer.SerializeToElement(new { data = row is Guid id ? new[] { new { id } } : [], nextPageCursor = next });
    [Fact]
    public async Task ScansPastFormerLimitUsingTwoIndependentOpaqueCursors()
    {
        var requests = new List<string>();
        var next = new Dictionary<string, string>();
        var result = await PortalReader.ConfirmPublicAsync(123, Job, (url, _) =>
        {
            requests.Add(url);
            string sort = requests.Count % 2 == 1 ? "Desc" : "Asc";
            var query = new Uri(url).Query;
            Assert.StartsWith($"?sortOrder={sort}&limit=100", query);
            if (next.TryGetValue(sort, out var previous)) Assert.Contains("&cursor=" + Uri.EscapeDataString(previous), query);
            else Assert.DoesNotContain("cursor=", query);
            next[sort] = sort + "+/=" + requests.Count;
            return Task.FromResult(Page(requests.Count == 7 ? Job : Other, next[sort]));
        }, default, NoWait);
        Assert.Equal(Job, result);
        Assert.Equal(7, requests.Count);
        Assert.All(requests, url => Assert.DoesNotContain(Job.ToString(), url));
    }

    [Theory]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, true, true, true, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, true, true, true)]
    public async Task ChangedOrUnobservedJobAndBrowserPolicyCannotAuthorizeLookup(bool match, bool observed,
        bool consent, bool browser, bool allowBrowserJoin)
    {
        Guid? candidate = observed ? Job : null;
        Guid? exact = match ? Job : Other;
        int requests = 0;
        // The user can disable Join at any time; only a known matching local job
        // and eligible browser launch permit any public server query.
        if (consent && DiscordPresence.CanVerifyObservedJob(candidate, exact, browser, allowBrowserJoin))
            Assert.Equal(Job, await PortalReader.ConfirmPublicAsync(42, candidate, (_, _) =>
            {
                requests++;
                return Task.FromResult(Page(Job));
            }, default, NoWait));
        Assert.Equal(observed && match && consent && (!browser || allowBrowserJoin) ? 1 : 0, requests);
    }

    [Fact]
    public async Task PrivateUnlistedJobNeverReachesResultsUrlsOrLogs()
    {
        int pages = 0;
        var notes = new List<string>();
        var result = await PortalReader.ConfirmPublicAsync(42, Job, (url, _) =>
        {
            Assert.StartsWith("https://games.roblox.com/v1/games/42/servers/Public?", url);
            Assert.DoesNotContain(Job.ToString(), url);
            pages++;
            return Task.FromResult(Page(Other));
        }, default, NoWait, notes.Add);
        Assert.Null(result);
        Assert.Equal(2, pages);
        Assert.DoesNotContain(notes, n => n.Contains(Job.ToString()));
    }

    [Fact]
    public async Task SmallListingCanCatchUpWithoutImmediateRefetch()
    {
        int pages = 0;
        var waits = new List<TimeSpan>();
        var result = await PortalReader.ConfirmPublicAsync(42, Job,
            (_, _) => Task.FromResult(Page(++pages == 2 ? Job : null)), default,
            (t, _) => { waits.Add(t); return Task.CompletedTask; });
        Assert.Equal(Job, result);
        Assert.Contains(waits, t => t >= TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task RepeatedCursorAndUnboundedPageSourcesHaveFiniteBudgets()
    {
        foreach (bool repeats in new[] { true, false })
        {
            int calls = 0;
            var result = await PortalReader.ConfirmPublicAsync(42, Job, (_, _) =>
            {
                ++calls;
                return Task.FromResult(Page(Other, repeats ? "same" : calls.ToString()));
            }, default, NoWait);
            Assert.Null(result);
            Assert.Equal(repeats ? 3 : 24, calls);
        }
    }

    [Fact]
    public async Task CanceledPageCannotPublishOrFetchAnotherPage()
    {
        using var cts = new CancellationTokenSource();
        var page = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var lookup = PortalReader.ConfirmPublicAsync(42, Job, (_, _) => { calls++; return page.Task; }, cts.Token, NoWait);
        cts.Cancel();
        page.SetResult(Page(Job));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(429, 17, 17)]
    [InlineData(429, 0, 60)]
    [InlineData(503, 0, 3)]
    public async Task TemporaryFailuresRetrySamePageAfterBackoff(int status, int retry, int expected)
    {
        var urls = new List<string>();
        var delays = new List<TimeSpan>();
        var result = await PortalReader.ConfirmPublicAsync(42, Job, (url, _) =>
        {
            urls.Add(url);
            if (urls.Count == 1) throw new PortalHttpException(status, retry);
            return Task.FromResult(Page(Job));
        }, default, (t, _) => { delays.Add(t); return Task.CompletedTask; });
        Assert.Equal(Job, result);
        Assert.Equal(urls[0], urls[1]);
        Assert.Equal(TimeSpan.FromSeconds(expected), Assert.Single(delays));
    }

    [Theory]
    [InlineData(403, 0)]
    [InlineData(404, 0)]
    [InlineData(429, 600)]
    public async Task DeniedOrLongCooldownDoesNotSpinOrDisclose(int status, int retry)
    {
        int calls = 0, waits = 0;
        var result = await PortalReader.ConfirmPublicAsync(42, Job, (_, _) =>
        { calls++; throw new PortalHttpException(status, retry); }, default,
            (_, _) => { waits++; return Task.CompletedTask; });
        Assert.Null(result);
        Assert.Equal(1, calls);
        Assert.Equal(0, waits);
    }

    [Fact]
    public async Task SupersedingLaunchCancelsRetryAfterBeforeAnotherRequest()
    {
        using var cts = new CancellationTokenSource();
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        var lookup = PortalReader.ConfirmPublicAsync(42, Job, (_, _) =>
        { requests++; throw new PortalHttpException(429, 17); }, cts.Token,
            (span, ct) => { delayed.SetResult(); return Task.Delay(Timeout.InfiniteTimeSpan, ct); });
        await delayed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(0, "2368404b-c865-4815-a673-77c17a12960f")]
    [InlineData(-1, "2368404b-c865-4815-a673-77c17a12960f")]
    [InlineData(42, "00000000-0000-0000-0000-000000000000")]
    [InlineData(42, null)]
    public async Task MissingOrInvalidExactDestinationCannotQueryOrPickAnotherPublicJob(long place, string? job)
    {
        int pages = 0;
        var result = await PortalReader.ConfirmPublicAsync(place, job == null ? null : Guid.Parse(job),
            (_, _) => { pages++; return Task.FromResult(Page(Job)); }, default, NoWait);
        Assert.Null(result);
        Assert.Equal(0, pages);
    }

    [Fact]
    public async Task RetryBudgetIsSharedAcrossPagesAndDoesNotRestartAfterPaging()
    {
        int calls = 0;
        var waits = new List<TimeSpan>();
        var result = await PortalReader.ConfirmPublicAsync(42, Job, (_, _) =>
        {
            ++calls;
            // Each distinct page is transiently unavailable. Never expand the
            // verification budget into two retries for every subsequent cursor.
            if (calls % 2 == 1) throw new PortalHttpException(503);
            return Task.FromResult(Page(Other, "next_" + calls));
        }, default, (t, _) => { waits.Add(t); return Task.CompletedTask; });
        Assert.Null(result);
        Assert.Equal(5, calls);
        Assert.Equal(1, waits.Count(t => t == TimeSpan.FromSeconds(3)));
        Assert.Equal(1, waits.Count(t => t == TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public async Task APrivateOrMalformedListDoesNotBecomeAJoinableDestination()
    {
        var payloads = new[] {
            JsonSerializer.Deserialize<JsonElement>("{}"),
            JsonSerializer.SerializeToElement(new { data = (object?)null }),
            JsonSerializer.SerializeToElement(new { data = new object?[] { null, 17, new { id = 12 }, new { id = "not-a-job" } } }),
            JsonSerializer.SerializeToElement(new { data = new[] { new { id = Job.ToString("B") } } })
        };
        foreach (var page in payloads)
        {
            var result = await PortalReader.ConfirmPublicAsync(42, Job, (_, _) => Task.FromResult(page),
                default, NoWait);
            Assert.Null(result);
        }
    }

    [Fact]
    public void MetadataOnlyUsesMatchingPublicUniverseTitle()
    {
        var data = JsonSerializer.SerializeToElement(new { data = new[] {
            new { id = 100L, name = "Wrong title" }, new { id = 200L, name = "  Right title  " },
            new { id = 300L, name = "Bad\nname" }
        } });
        Assert.Equal("Right title", PortalReader.GameNameForUniverse(data, 200));
        Assert.Null(PortalReader.GameNameForUniverse(data, 300));
        Assert.Null(PortalReader.GameNameForUniverse(data, 400));
    }
}
