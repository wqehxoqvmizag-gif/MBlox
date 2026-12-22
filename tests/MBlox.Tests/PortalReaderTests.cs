using System.Text.Json;
using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class PortalReaderTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static readonly JsonElement Account = Json("""{"id":42,"name":"Test"}""");
    private static PortalReader Reader(params object[] responses)
    {
        var queue = new Queue<object>(responses);
        return new((_, _, _) => queue.Dequeue() switch
        {
            Exception ex => Task.FromException<JsonElement>(ex),
            JsonElement value => Task.FromResult(value),
            string json => Task.FromResult(Json(json)),
            _ => throw new InvalidOperationException()
        });
    }

    [Theory]
    [InlineData("17",17)]
    [InlineData("Thu, 01 Jan 1970 00:01:30 GMT",90)]
    [InlineData(null,60)]
    [InlineData("invalid",60)]
    public void HandlesBothRetryFormats(string? header,int expected) =>
        Assert.Equal(expected, PortalHttpException.RetrySeconds(header,DateTimeOffset.UnixEpoch));

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task LoginAndConnectivityAreDistinct(int page)
    {
        var denied = await Reader(new PortalHttpException(401)).ReadAsync(page);
        Assert.Equal("AuthRequired", denied.State);
        Assert.Null(denied.Account);
        var offline = await Reader(new TimeoutException()).ReadAsync(page);
        Assert.Equal("Offline", offline.State);
        Assert.Empty(offline.Items);
    }

    [Fact]
    public async Task PresenceFailurePreservesNames()
    {
        foreach (var failure in new object[] { new IOException(), new TimeoutException(), "{}" })
        {
            var result = await Reader(Account, """{"data":[{"id":7}]}""",
                """{"data":[{"id":7,"displayName":"Guest"}]}""", failure).ReadAsync(0);
            Assert.Equal("Ready", result.State);
            var friend = Assert.Single(result.Items);
            Assert.Equal("Guest", friend.Name);
            Assert.Equal("Статус недоступен", friend.Detail);
        }
    }

    [Fact]
    public async Task FailureAfterAccountCheckPreservesConfirmedIdentity()
    {
        var result = await Reader(Account, new PortalHttpException(401)).ReadAsync(2);
        Assert.Equal("Offline", result.State);
        Assert.Equal("Test", result.Account);
        Assert.Equal("Аватар · HTTP 401", result.Issue);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task EmptyAvatarStillHasPortrait()
    {
        var result = await Reader(Account, """{"assets":[]}""").ReadAsync(2);
        Assert.Equal("Empty", result.State);
        Assert.Equal(42, result.Avatar);
    }

    [Fact]
    public async Task SupersededReadStopsAfterPendingResponse()
    {
        using var cancel = new CancellationTokenSource();
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var reader = new PortalReader((_, _, _) => { calls++; return pending.Task; });
        var result = reader.ReadAsync(0, cancel.Token);
        cancel.Cancel();
        pending.SetResult(Account);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        Assert.Equal(1, calls);
    }

    private sealed class ForwardStream(byte[] data) : MemoryStream(data)
    {
        public override long Length => throw new NotImplementedException();
        public override long Position
        {
            get => throw new NotImplementedException();
            set => throw new NotImplementedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(3, count));
    }

    [Fact]
    public void ReadsForwardOnlyWebViewResponse()
    {
        using var stream = new ForwardStream("""{"id":42,"name":"Test"}"""u8.ToArray());
        var result = PortalReader.ReadJson(stream, CancellationToken.None);
        Assert.Equal(42, result.GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task DeniedFileAccessIsNotALoginChallenge()
    {
        var result = await Reader(new UnauthorizedAccessException("private detail")).ReadAsync(0);
        Assert.Equal("Offline", result.State);
        Assert.Contains("UnauthorizedAccessException", result.Issue);
        Assert.DoesNotContain("private detail", result.Issue);
    }

    [Fact]
    public async Task FriendsRateLimitKeepsAccountAndIdentifiesEndpoint()
    {
        var result = await Reader(Account, new PortalHttpException(429)).ReadAsync(0);
        Assert.Equal("Test", result.Account);
        Assert.Equal("Друзья · HTTP 429", result.Issue);
    }

    [Fact]
    public async Task PresenceDenialDoesNotOpenLogin()
    {
        var result = await Reader(Account, """{"data":[{"id":7}]}""",
            """{"data":[{"id":7,"displayName":"Guest"}]}""", new PortalHttpException(403)).ReadAsync(0);
        Assert.Equal("Ready", result.State);
        Assert.Equal("Статусы · HTTP 403", result.Issue);
        Assert.Single(result.Items);
    }

    [Theory]
    [InlineData("HostNameNotResolved", "DNS error")]
    [InlineData("ValidProxyAuthenticationRequired", "Прокси требует входа")]
    [InlineData("Timeout", "Timeout")]
    public async Task BrowserFailureReportsStageAndCause(string browserError, string expected)
    {
        var result = await Reader(Account, new PortalNetworkException(browserError)).ReadAsync(0);
        Assert.Equal("Test", result.Account);
        Assert.StartsWith("Друзья · " + expected, result.Issue);
    }

    [Fact]
    public async Task LoginChallengeShowsActualHttpCode()
    {
        var result = await Reader(new PortalHttpException(401)).ReadAsync(0);
        Assert.Equal("Аккаунт · HTTP 401", result.Issue);
    }

    [Fact]
    public async Task TimeoutDoesNotExposeRawExceptionText()
    {
        var logs = new List<string>();
        var reader = new PortalReader((_, _, _) => throw new TimeoutException("private detail"), logs.Add);
        var result = await reader.ReadAsync(0);
        Assert.Contains("Timeout", result.Issue);
        Assert.DoesNotContain("private detail", Assert.Single(logs));
    }
}
