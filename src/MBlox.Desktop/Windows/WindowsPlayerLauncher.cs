using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using MBlox.Core.Launch;

namespace MBlox.Desktop.Windows;

internal sealed class WindowsPlayerLauncher : IPlayerLauncher
{
    public DispatchResult Open(LaunchTarget target) => OpenLink(target.ToRobloxUri());

    public static DispatchResult OpenDownloadPage() => OpenLink("https://www.roblox.com/download");

    private static DispatchResult OpenLink(string link)
    {
        try
        {
            // With UseShellExecute, Windows may activate an existing handler and
            // return no process. This only acknowledges dispatch, not a game join.
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = link,
                Verb = "open",
                UseShellExecute = true,
                ErrorDialog = false
            });
            return DispatchResult.Sent;
        }
        catch (Win32Exception error)
        {
            return error.NativeErrorCode switch
            {
                1223 => DispatchResult.Cancelled,
                2 or 3 or 31 or 1155 => DispatchResult.NoAssociation,
                _ => DispatchResult.Failed
            };
        }
        catch (Exception error) when (error is InvalidOperationException or SecurityException
            or UnauthorizedAccessException or System.IO.IOException)
        {
            return DispatchResult.Failed;
        }
    }
}
