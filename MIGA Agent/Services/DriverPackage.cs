using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MIGA_Agent.Services;

// NT KERNEL Windows Packet Filter x64 3.6.2.1, ProductCode {4EC4289E-7F4B-424C-8EA9-B7AC9850FFBE}.
// A new release or signing certificate requires verification and a new application build.
internal static class DriverPackage
{
    internal const int Size = 819200;
    internal const string Url = "https://github.com/wiresock/ndisapi/releases/download/v3.6.2/Windows.Packet.Filter.3.6.2.1.x64.msi";
    private const string Digest = "9C388C0B7F189F7FA98720BAE2CAECF7D64F30910838B80B438ECF8956B8502C";
    private const string Signer = "35DC434CE8081233FCFBFE1FFD901AAE106115C365D15803CE4873A107EAEBD8";

    internal static bool Matches(Stream file) =>
        file.Length == Size && Convert.ToHexString(SHA256.HashData(file)) == Digest;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoData
    {
        public int Size;
        public IntPtr Path, Handle, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public IntPtr Policy, Client;
        public int UI, Revocation, Choice;
        public IntPtr File;
        public int Action;
        public IntPtr State, Url;
        public int Flags, Context;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, int index, int counterSigner, int counterIndex);
    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, int index);

    internal static bool Trusted(string path)
    {
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        var file = new FileInfoData { Size = Marshal.SizeOf<FileInfoData>(), Path = Marshal.StringToHGlobalUni(path) };
        var data = new TrustData { Size = Marshal.SizeOf<TrustData>(), UI = 2, Choice = 1, Action = 1,
            Revocation = 1, Flags = 0x80, File = Marshal.AllocHGlobal(file.Size) };
        try
        {
            Marshal.StructureToPtr(file, data.File, false);
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) return false;
            var provider = WTHelperProvDataFromStateData(data.State);
            if (provider == IntPtr.Zero) return false;
            var signer = WTHelperGetProvSignerFromChain(provider, 0, 0, 0);
            if (signer == IntPtr.Zero) return false;
            var cert = WTHelperGetProvCertFromChain(signer, 0);
            if (cert == IntPtr.Zero) return false;
            // CRYPT_PROVIDER_CERT starts with DWORD cbStruct, then aligned PCCERT_CONTEXT.
            var context = Marshal.ReadIntPtr(cert, IntPtr.Size);
            if (context == IntPtr.Zero) return false;
            using var leaf = new X509Certificate2(context);
            return leaf.GetCertHashString(HashAlgorithmName.SHA256) == Signer;
        }
        finally
        {
            data.Action = 2;
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            Marshal.FreeHGlobal(data.File);
            Marshal.FreeHGlobal(file.Path);
        }
    }
}
