using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LadderEditor;

internal static class LocalSecretProtection
{
    private const string Prefix = "dpapi-user-v1:";
    private const uint UiForbidden = 1;

    public static string Protect(string secret)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Saving protected controller credentials requires Windows.");

        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            return Prefix + Convert.ToBase64String(Transform(plain, protect: true));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static bool TryUnprotect(string? protectedSecret, out string? secret)
    {
        secret = null;
        if (protectedSecret is null) return true;
        if (!OperatingSystem.IsWindows() || !protectedSecret.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        try
        {
            var plain = Transform(Convert.FromBase64String(protectedSecret[Prefix.Length..]), protect: false);
            try
            {
                secret = Encoding.UTF8.GetString(plain);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return false;
        }
    }

    // Keep binary key material out of immutable managed strings. Callers wipe plaintext buffers.
    internal static byte[] ProtectBytes(byte[] secret) => Transform(secret, protect: true);
    internal static byte[] UnprotectBytes(byte[] encrypted) => Transform(encrypted, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Protecting local controller credentials requires Windows.");

        // With only the UI-forbidden flag, Windows binds the blob to the current user.
        var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
        DataBlob output = default;
        try
        {
            var input = new DataBlob { Size = data.Length, Data = pinned.AddrOfPinnedObject() };
            var success = protect
                ? CryptProtectData(ref input, 0, 0, 0, 0, UiForbidden, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, UiForbidden, out output);
            if (!success) throw new CryptographicException(Marshal.GetLastPInvokeError());

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            pinned.Free();
            if (output.Data != 0)
            {
                if (!protect)
                    for (var offset = 0; offset < output.Size; offset++) Marshal.WriteByte(output.Data, offset, 0);
                LocalFree(output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public nint Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, nint description, nint entropy, nint reserved,
        nint prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, nint description, nint entropy, nint reserved,
        nint prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LocalFree(nint memory);
}
