using System.Text.Json;
using MBlox.Core.Launch;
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
    private static Task<PortalItem?> NoSelf(CancellationToken _) =>
        throw new InvalidOperationException("Explicit jobs must not read any user presence");
    private static PortalItem Self(long user, long place, Guid? job)
    {
        Assert.True(LaunchTarget.TryParse(job == null ? $"{place}" : $"{place}:{job:D}", out var target, out _));
        return new(user, "", "", true) { InGame = true, Destination = target };
    }

    [Fact]
    public async Task ScansPastFormerLimitUsingTwoIndependentOpaqueCursors()
    {
        var requests = new List<string>();
        var next = new Dictionary<string, string>();
        var result = await PortalReader.ConfirmPublicAsync(123, Job, 0, NoSelf, (url, _) =>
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

    [Fact]
    public async Task LateOrIncompleteSelfPresenceIsRetriedAndCheckedAfterListing()
    {
        int reads = 0, lists = 0;
        var states = new Queue<PortalItem?>([null, Self(7, 42, null), Self(7, 41, Job), Self(7, 42, Job), Self(7, 42, Job)]);
        var result = await PortalReader.ConfirmPublicAsync(42, null, 7,
            _ => { reads++; return Task.FromResult(states.Dequeue()); },
            (_, _) => { lists++; return Task.FromResult(Page(Job)); }, default, NoWait);
        Assert.Equal(Job, result);
        Assert.Equal(5, reads);
        Assert.Equal(1, lists);
    }

    [Fact]
    public async Task NoLateMatchWhenSelfTeleportsOrStopsSharingDuringSearch()
    {
        foreach (PortalItem? moved in new PortalItem?[] { null, Self(8, 42, Job), Self(7, 41, Job), Self(7, 42, Other) })
        {
            var states = new Queue<PortalItem?>([Self(7, 42, Job), moved]);
            var result = await PortalReader.ConfirmPublicAsync(42, null, 7, _ => Task.FromResult(states.Dequeue()),
                (_, _) => Task.FromResult(Page(Job)), default, NoWait);
            Assert.Null(result);
            Assert.Empty(states);
        }
    }

    [Fact]
    public async Task PrivateUnlistedJobNeverReachesResultsUrlsOrLogs()
    {
        int pages = 0;
        var notes = new List<string>();
        var result = await PortalReader.ConfirmPublicAsync(42, Job, 7, NoSelf, (url, _) =>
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
        var result = await PortalReader.ConfirmPublicAsync(42, Job, 0, NoSelf,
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
            var result = await PortalReader.ConfirmPublicAsync(42, Job, 0, NoSelf, (_, _) =>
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
        var lookup = PortalReader.ConfirmPublicAsync(42, Job, 0, NoSelf, (_, _) => { calls++; return page.Task; }, cts.Token, NoWait);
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
        var result = await PortalReader.ConfirmPublicAsync(42, Job, 0, NoSelf, (url, _) =>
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
        var result = await PortalReader.ConfirmPublicAsync(42, Job, 0, NoSelf, (_, _) =>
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
        var lookup = PortalReader.ConfirmPublicAsync(42, Job, 0, NoSelf, (_, _) =>
        { requests++; throw new PortalHttpException(429, 17); }, cts.Token,
            (span, ct) => { delayed.SetResult(); return Task.Delay(Timeout.InfiniteTimeSpan, ct); });
        await delayed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task RejectsMissingAccountEmptyGuidAndNeverPublishedDestination()
    {
        int reads = 0, pages = 0;
        Task<PortalItem?> Missing(CancellationToken _) { reads++; return Task.FromResult<PortalItem?>(null); }
        Task<JsonElement> Get(string _, CancellationToken token) { pages++; return Task.FromResult(Page(Job)); }
        Assert.Null(await PortalReader.ConfirmPublicAsync(42, Guid.Empty, 7, Missing, Get, default, NoWait));
        Assert.Null(await PortalReader.ConfirmPublicAsync(42, null, 0, Missing, Get, default, NoWait));
        Assert.Equal(0, reads);
        Assert.Null(await PortalReader.ConfirmPublicAsync(42, null, 7, Missing, Get, default, NoWait));
        Assert.Equal(6, reads);
        Assert.Equal(0, pages);
    }

    [Theory]
    [InlineData(8, 2, 42, "2368404b-c865-4815-a673-77c17a12960f", false)]
    [InlineData(7, 4, 42, "2368404b-c865-4815-a673-77c17a12960f", false)]
    [InlineData(7, 2, 0, "2368404b-c865-4815-a673-77c17a12960f", false)]
    [InlineData(7, 2, 42, null, false)]
    [InlineData(7, 2, 42, "00000000-0000-0000-0000-000000000000", false)]
    [InlineData(7, 2, 42, "2368404b-c865-4815-a673-77c17a12960f", true)]
    public async Task RequestsOnlyFreshSharedDestinationOfActiveAccount(int user, int status, int place, string? job, bool shared)
    {
        var urls = new List<string>();
        var reader = new PortalReader((url, body, _) =>
        {
            urls.Add(url);
            Assert.Equal(7, JsonSerializer.SerializeToElement(body).GetProperty("userIds")[0].GetInt32());
            return Task.FromResult(JsonSerializer.SerializeToElement(new {
                userPresences = new[] { new { userId = user, userPresenceType = status, placeId = place, gameId = job } }
            }));
        });
        var first = await reader.SelfPresenceAsync(7, default);
        await reader.SelfPresenceAsync(7, default);
        Assert.Equal(shared, first?.Destination?.JobId == Job);
        Assert.Equal(2, urls.Count);
        Assert.All(urls, url => Assert.Equal("https://presence.roblox.com/v1/presence/users", url));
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
