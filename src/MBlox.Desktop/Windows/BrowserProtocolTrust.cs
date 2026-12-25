using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MBlox.Desktop.Windows;

// Ask the Windows Authenticode policy provider to verify the PE signature and chain,
// then examine *that provider's selected signer*, not untrusted PE version metadata.
internal static class BrowserProtocolTrust
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    internal static bool IsRobloxPublisher(FileStream locked)
    {
        if (!OperatingSystem.IsWindows()) return false;
        nint path = Marshal.StringToCoTaskMemUni(locked.Name);
        nint item = 0;
        var action = GenericVerifyV2;
        var data = new TrustData
        {
            Size = (uint)Marshal.SizeOf<TrustData>(),
            Ui = 2, // WTD_UI_NONE
            Choice = 1, // WTD_CHOICE_FILE
            State = 1, // WTD_STATEACTION_VERIFY
            ProviderFlags = 0x80 | 0x2000 // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT | WTD_DISABLE_MD2_MD4
        };
        try
        {
            var file = new TrustFile
            {
                Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path,
                Handle = locked.SafeFileHandle.DangerousGetHandle()
            };
            item = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
            Marshal.StructureToPtr(file, item, false);
            data.Item = item;
            if (WinVerifyTrust(-1, ref action, ref data) != 0 || data.StateData == 0) return false;

            nint provider = WTHelperProvDataFromStateData(data.StateData);
            nint signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            nint certificate = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
            if (certificate == 0) return false;
            nint context = Marshal.PtrToStructure<ProviderCertPrefix>(certificate).Context;
            if (context == 0) return false;
            var publisher = new StringBuilder(160);
            // CERT_NAME_ATTR_TYPE, X.500 organizationName. The signer may renew its certificate.
            uint written = CertGetNameStringW(context, 3, 0, "2.5.4.10", publisher, (uint)publisher.Capacity);
            return written > 1 && publisher.ToString().Equals("Roblox Corporation", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (data.StateData != 0)
            {
                data.State = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(-1, ref action, ref data);
            }
            if (item != 0) Marshal.FreeHGlobal(item);
            Marshal.FreeCoTaskMem(path);
            GC.KeepAlive(locked);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { internal uint Size; internal nint Path, Handle, KnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal nint Policy, Sip;
        internal uint Ui, Revocation, Choice;
        internal nint Item;
        internal uint State;
        internal nint StateData, Url;
        internal uint ProviderFlags, UiContext;
        internal nint SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertPrefix { internal uint Size; internal nint Context; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint signer,
        [MarshalAs(UnmanagedType.Bool)] bool counter, uint counterSigner);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint cert);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CertGetNameStringW(nint context, uint type, uint flags,
        [MarshalAs(UnmanagedType.LPStr)] string oid, StringBuilder name, uint size);
}