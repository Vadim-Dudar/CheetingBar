using System.Runtime.InteropServices;
using System.Text;

namespace CheetingBar.Core.Config;

/// <summary>
/// Encrypts and decrypts user API keys at rest using Windows DPAPI (CurrentUser scope)
/// with zero external NuGet dependencies.
/// </summary>
public static class WindowsSecretProtector
{
    public const string EncryptedPrefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CheetingBar.Release.v1.Secrets");

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
        {
            return string.Empty;
        }

        var trimmed = plainText.Trim();
        if (trimmed.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (!OperatingSystem.IsWindows())
        {
            return trimmed;
        }

        try
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(trimmed);
            byte[] cipherBytes = ProtectBytesWindows(plainBytes);
            return EncryptedPrefix + Convert.ToBase64String(cipherBytes);
        }
        catch
        {
            // Fallback to trimmed string if DPAPI is unavailable in a restricted environment.
            return trimmed;
        }
    }

    public static string Unprotect(string? storedValue)
    {
        if (string.IsNullOrWhiteSpace(storedValue))
        {
            return string.Empty;
        }

        var trimmed = storedValue.Trim();
        if (!trimmed.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (!OperatingSystem.IsWindows())
        {
            return string.Empty;
        }

        try
        {
            var base64 = trimmed[EncryptedPrefix.Length..];
            byte[] cipherBytes = Convert.FromBase64String(base64);
            byte[] plainBytes = UnprotectBytesWindows(cipherBytes);
            return Encoding.UTF8.GetString(plainBytes).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static byte[] ProtectBytesWindows(byte[] plainBytes)
    {
        var inputBlob = default(DATA_BLOB);
        var entropyBlob = default(DATA_BLOB);
        var outputBlob = default(DATA_BLOB);

        try
        {
            inputBlob = CreateBlob(plainBytes);
            entropyBlob = CreateBlob(Entropy);

            const int cryptProtectUiForbidden = 0x1;
            if (!CryptProtectData(
                    ref inputBlob,
                    "CheetingBar API Key",
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    cryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new InvalidOperationException($"CryptProtectData failed: {Marshal.GetLastWin32Error()}");
            }

            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(ref inputBlob);
            FreeHGlobalBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.pbData);
            }
        }
    }

    private static byte[] UnprotectBytesWindows(byte[] cipherBytes)
    {
        var inputBlob = default(DATA_BLOB);
        var entropyBlob = default(DATA_BLOB);
        var outputBlob = default(DATA_BLOB);

        try
        {
            inputBlob = CreateBlob(cipherBytes);
            entropyBlob = CreateBlob(Entropy);

            const int cryptProtectUiForbidden = 0x1;
            if (!CryptUnprotectData(
                    ref inputBlob,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    cryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new InvalidOperationException($"CryptUnprotectData failed: {Marshal.GetLastWin32Error()}");
            }

            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(ref inputBlob);
            FreeHGlobalBlob(ref entropyBlob);
            if (outputBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.pbData);
            }
        }
    }

    private static DATA_BLOB CreateBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DATA_BLOB
        {
            cbData = bytes.Length,
            pbData = ptr
        };
    }

    private static void FreeHGlobalBlob(ref DATA_BLOB blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
