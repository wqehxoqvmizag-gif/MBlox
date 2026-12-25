namespace MBlox.Desktop.UI;

// Keep a background offer until the launcher is active; a manual check can ask again.
internal sealed class UpdateNotice
{
    private Version? _lastShown;
    public Version? Pending { get; private set; }

    public void Set(Version? candidate, bool manual = false) =>
        Pending = manual || candidate != _lastShown ? candidate : null;

    public bool TryShow(Version candidate, bool foreground)
    {
        if (!foreground || Pending != candidate) return false;
        _lastShown = candidate;
        Pending = null;
        return true;
    }
}
