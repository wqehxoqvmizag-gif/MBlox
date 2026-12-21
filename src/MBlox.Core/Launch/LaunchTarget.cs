using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace MBlox.Core.Launch;

public enum TargetError { None, Empty, InvalidPlaceId, MissingJobId, InvalidJobId, TooManyParts }

/// <summary>Only a validated target can be passed to the OS launcher.</summary>
public sealed record LaunchTarget
{
    private LaunchTarget(long placeId, Guid? jobId) => (PlaceId, JobId) = (placeId, jobId);

    public long PlaceId { get; }
    public Guid? JobId { get; }

    public static bool TryParse(string? input, [NotNullWhen(true)] out LaunchTarget? target,
        out TargetError error)
    {
        target = null;
        var text = input.AsSpan().Trim();
        if (text.IsEmpty)
        {
            error = TargetError.Empty;
            return false;
        }

        int colon = text.IndexOf(':');
        var place = colon < 0 ? text : text[..colon].TrimEnd();
        if (place.IsEmpty || place.ContainsAnyExceptInRange('0', '9') ||
            !long.TryParse(place, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            error = TargetError.InvalidPlaceId;
            return false;
        }

        Guid? job = null;
        if (colon >= 0)
        {
            var value = text[(colon + 1)..].Trim();
            if (value.IsEmpty)
            {
                error = TargetError.MissingJobId;
                return false;
            }
            if (value.Contains(':'))
            {
                error = TargetError.TooManyParts;
                return false;
            }
            if (value.Length != 36 || value.ContainsAnyExcept("0123456789ABCDEFabcdef-") ||
                !Guid.TryParseExact(value, "D", out var guid) || guid == Guid.Empty)
            {
                error = TargetError.InvalidJobId;
                return false;
            }
            job = guid;
        }

        target = new LaunchTarget(id, job);
        error = TargetError.None;
        return true;
    }

    // Keep the exact case of Roblox's parameter names. No raw input enters the URI.
    public string ToRobloxUri()
    {
        string uri = "roblox://placeId=" + PlaceId.ToString(CultureInfo.InvariantCulture);
        return JobId is { } job ? $"{uri}&gameInstanceId={job:D}" : uri;
    }
}
