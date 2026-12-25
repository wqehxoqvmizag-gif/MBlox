using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class UpdateNoticeTests
{
    private static readonly Version New = new(0, 4, 3);

    [Fact]
    public void BackgroundOrHiddenOfferWaitsForActivationAndOnlyShowsOnce()
    {
        var notice = new UpdateNotice();
        notice.Set(New);
        Assert.False(notice.TryShow(New, foreground: false));
        Assert.True(notice.TryShow(New, foreground: true));
        Assert.False(notice.TryShow(New, foreground: true));
        notice.Set(new Version(New.ToString()));
        Assert.False(notice.TryShow(New, foreground: true));
    }

    [Fact]
    public void ExplicitRecheckAndDifferentReleaseCanBeShown()
    {
        var notice = new UpdateNotice();
        notice.Set(New);
        Assert.True(notice.TryShow(New, true));
        notice.Set(New, manual: true);
        Assert.True(notice.TryShow(New, true));
        var newer = new Version(0, 4, 4);
        notice.Set(newer);
        Assert.False(notice.TryShow(New, true));
        Assert.True(notice.TryShow(newer, true));
    }

    [Fact]
    public void NoOfferOrCancelledOfferStaysSilent()
    {
        var notice = new UpdateNotice();
        Assert.False(notice.TryShow(New, true));
        notice.Set(New);
        notice.Set(null);
        Assert.False(notice.TryShow(New, true));
    }
}
