using System.Text;
using System.Text.RegularExpressions;

namespace MBlox.Core.Updates;

public sealed record ReleasePackage(Version Version, Uri Installer, long Size, string? Digest,
    Uri Signature, string Notes)
{
    public const string FileName = "MB-Setup-win-x64.exe";
    public const string Repository = "wqehxoqvmizag-gif/MBlox";

    // Match the three numeric fields used by Directory.Build.props and the Windows file version.
    public static Version? ParseTag(string? tag)
    {
        if (tag is not { Length: > 0 and <= 18 } ||
            !Regex.IsMatch(tag, @"\A[vV]?(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z")) return null;
        var version = Version.Parse(tag.TrimStart('v', 'V'));
        return version.Major < 65535 && version.Minor < 65535 && version.Build < 65535 ? version : null;
    }

    // Shared by the offline publisher and launcher. Bind the hash to product, platform and version.
    public static byte[] SignedBytes(Version version, byte[] hash) =>
        Encoding.ASCII.GetBytes($"{Repository}\n{FileName}\n{version.ToString(3)}\n{Convert.ToHexString(hash)}\n");
}
