using System.Collections.Concurrent;
using MBlox.Desktop.Windows;

namespace MBlox.Tests;

public sealed class SingleInstanceTests
{
    [Theory]
    [InlineData("roblox-player:1+launchmode:play", true)]
    [InlineData("ROBLOX-PLAYER:1+launchmode:play", true)]
    [InlineData("roblox-player:", false)]
    [InlineData("roblox://placeId=123", false)]
    [InlineData("https://www.roblox.com", false)]
    [InlineData("roblox-player:1\n2", false)]
    [InlineData("roblox-player:1\"2", false)]
    public void BrowserArgsOnlyAcceptExpectedScheme(string input, bool valid)
    {
        Assert.Equal(valid, SingleInstance.TryReadArgs([input], out var actual));
        Assert.Equal(valid ? input : null, actual);
        Assert.True(SingleInstance.TryReadArgs([], out var ordinary));
        Assert.Null(ordinary);
        Assert.False(SingleInstance.TryReadArgs([input, "extra"], out _));
    }

    [Fact]
    public void SecondInstanceForwardsBothActivationAndBrowserLaunch()
    {
        var name = $"mblox-test-{Guid.NewGuid():N}";
        using var primary = new SingleInstance(name, name);
        Assert.True(primary.TryBecomePrimary());
        var received = new ConcurrentQueue<string?>();
        primary.Listen(received.Enqueue);
        const string uri = "roblox-player:1+launchmode:play+test:opaque";
        // Mutex ownership is bound to this thread; the second instance runs separately.
#pragma warning disable xUnit1031
        Task.Run(async () =>
        {
            using var secondary = new SingleInstance(name, name);
            Assert.False(secondary.TryBecomePrimary());
            Assert.Equal(SingleInstance.ForwardResult.Delivered, await secondary.ForwardAsync(null));
            var expected = OperatingSystem.IsWindows()
                ? SingleInstance.ForwardResult.Delivered : SingleInstance.ForwardResult.Rejected;
            Assert.Equal(expected, await secondary.ForwardAsync(uri));
        }).GetAwaiter().GetResult();
#pragma warning restore xUnit1031
        Assert.Equal(OperatingSystem.IsWindows() ? new string?[] { null, uri } : new string?[] { null },
            received.ToArray());
    }
}