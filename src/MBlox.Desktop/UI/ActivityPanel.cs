using System.Globalization;
using System.IO;
using System.Text.Json;
using MBlox.Core.Sessions;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    // One bounded, local snapshot on demand. No web profile, account lookup or
    // raw session/private destination data is sent into the portal.
    private void PublishActivity()
    {
        if (_closed || !_ready || _inTray || _page != 0) return;
        object activity;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var zone = TimeZoneInfo.Local;
            string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            var summary = GameSessionStatistics.Calculate(ReadGameSessions(), now, zone, days: 366, recentCount: 50);
            activity = new
            {
                CurrentDay = Day(today),
                Today = summary.Today.TotalSeconds,
                Total = summary.Total.TotalSeconds,
                Days = summary.Days.Select(d => new { Day = Day(d.Day), Seconds = d.Duration.TotalSeconds }),
                Games = summary.Games.Take(10).Select(g => new { g.Name, Seconds = g.Duration.TotalSeconds, g.Sessions }),
                Recent = summary.Recent.Select(g => new { g.Name, g.StartedUtc, Seconds = g.Duration.TotalSeconds })
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            activity = new { Error = true };
        }
        _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { Revision = _revision, Activity = activity }));
    }
}
