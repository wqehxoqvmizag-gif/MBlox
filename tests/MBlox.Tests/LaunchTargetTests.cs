using MBlox.Core.Launch;

namespace MBlox.Tests;

public sealed class LaunchTargetTests
{
    [Theory]
    [InlineData("1", 1L)]
    [InlineData("  000920587237\r\n", 920587237L)]
    [InlineData("123456789012345", 123456789012345L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public void PlaceAloneIsNormalized(string input, long expected)
    {
        Assert.True(LaunchTarget.TryParse(input, out var target, out var error));
        Assert.Equal(TargetError.None, error);
        Assert.Equal(expected, target.PlaceId);
        Assert.Null(target.JobId);
        Assert.Equal($"roblox://placeId={expected}", target.ToRobloxUri());
    }

    [Fact]
    public void ExplicitServerUsesGameInstanceId()
    {
        const string input = "  042 : FFFE0123-4567-89AB-CDEF-1234567890AB  ";
        Assert.True(LaunchTarget.TryParse(input, out var target, out _));
        Assert.Equal(Guid.Parse("fffe0123-4567-89ab-cdef-1234567890ab"), target.JobId);
        Assert.Equal("roblox://placeId=42&gameInstanceId=fffe0123-4567-89ab-cdef-1234567890ab",
            target.ToRobloxUri());
    }

    [Theory]
    [InlineData(null, TargetError.Empty)]
    [InlineData("", TargetError.Empty)]
    [InlineData("   \t", TargetError.Empty)]
    [InlineData("0", TargetError.InvalidPlaceId)]
    [InlineData("-42", TargetError.InvalidPlaceId)]
    [InlineData("+42", TargetError.InvalidPlaceId)]
    [InlineData("1 2", TargetError.InvalidPlaceId)]
    [InlineData("1.2", TargetError.InvalidPlaceId)]
    [InlineData("９８", TargetError.InvalidPlaceId)]
    [InlineData("9223372036854775808", TargetError.InvalidPlaceId)]
    [InlineData("123\0", TargetError.InvalidPlaceId)]
    [InlineData("12\n34", TargetError.InvalidPlaceId)]
    [InlineData("https://www.roblox.com/games/42", TargetError.InvalidPlaceId)]
    [InlineData("roblox://placeId=42", TargetError.InvalidPlaceId)]
    [InlineData("123&other=abc", TargetError.InvalidPlaceId)]
    [InlineData(":abc", TargetError.InvalidPlaceId)]
    [InlineData("123:   ", TargetError.MissingJobId)]
    [InlineData("123:abc:def", TargetError.TooManyParts)]
    [InlineData("123:abc", TargetError.InvalidJobId)]
    [InlineData("123:00000000-0000-0000-0000-000000000000", TargetError.InvalidJobId)]
    [InlineData("123:fffe0123456789abcdef1234567890ab", TargetError.InvalidJobId)]
    [InlineData("123:fffe0123-4567-89ab-cdef-1234567890ab&other=abc", TargetError.InvalidJobId)]
    [InlineData("123:{fffe0123-4567-89ab-cdef-1234567890ab}", TargetError.InvalidJobId)]
    [InlineData("123:ZZZZ0123-4567-89ab-cdef-1234567890ab", TargetError.InvalidJobId)]
    public void RejectsMalformedInput(string? input, TargetError expected)
    {
        Assert.False(LaunchTarget.TryParse(input, out var target, out var error));
        Assert.Null(target);
        Assert.Equal(expected, error);
    }
}
