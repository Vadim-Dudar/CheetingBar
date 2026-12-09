using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CheetingBar.Core.Config;

/// <summary>
/// Fail-closed encryption and decryption for user API keys and confidential exam prep
/// context at rest using Windows DPAPI (CurrentUser scope) with zero external NuGet dependencies.
/// </summary>
public static class WindowsSecretProtector
{
    public const string EncryptedPrefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CheetingBar.Release.v1.Secrets");

    /// <summary>
    /// Thread-local test hook for deterministic failure simulation without altering production state.
    /// </summary>
    [ThreadStatic]
    internal static Func<byte[], byte[]>? ProtectBytesOverride;

    [ThreadStatic]
    internal static Func<byte[], byte[]>? UnprotectBytesOverride;

    /// <summary>
    /// Encrypts a trimmed secret (e.g. API key) with Windows DPAPI (CurrentUser).
    /// Throws <see cref="CryptographicException"/> if DPAPI fails or is unavailable — never falls back to plaintext.
    /// </summary>
    public static string Protect(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
        {
            return string.Empty;
        }

        var trimmed = plainText.Trim();
        if (trimmed.StartsWith(EncryptedPrefix, StringComparison.Ordinal) &&
            CanUnprotectProtectedBlob(trimmed))
        {
            return trimmed;
        }

        return ProtectRawValue(trimmed, "CheetingBar API Key");
    }

    /// <summary>
    /// Encrypts confidential free-form text (e.g. exam prep notes) while preserving formatting.
    /// Throws <see cref="CryptographicException"/> if DPAPI fails or is unavailable — never falls back to plaintext.
    /// </summary>
    public static string ProtectText(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
        {
            return string.Empty;
        }

        if (plainText.StartsWith(EncryptedPrefix, StringComparison.Ordinal) &&
            CanUnprotectProtectedBlob(plainText))
        {
            return plainText;
        }

        return ProtectRawValue(plainText, "CheetingBar Prep Context");
    }

    /// <summary>
    /// Decrypts a stored secret (trimmed). Tampered/unreadable DPAPI blobs degrade to empty string.
    /// Legacy plaintext values without the <see cref="EncryptedPrefix"/> prefix are returned trimmed for migration.
    /// </summary>
    public static string Unprotect(string? storedValue)
    {
        TryUnprotect(storedValue, out var plainText, out _);
        return plainText;
    }

    /// <summary>
    /// Decrypts confidential free-form text preserving formatting. Tampered/unreadable DPAPI blobs degrade to empty string.
    /// Legacy plaintext values without the <see cref="EncryptedPrefix"/> prefix are returned unchanged for migration.
    /// </summary>
    public static string UnprotectText(string? storedValue)
    {
        TryUnprotectText(storedValue, out var plainText, out _);
        return plainText;
    }

    internal static bool TryUnprotect(string? storedValue, out string plainText, out bool wasEncrypted)
    {
        if (string.IsNullOrWhiteSpace(storedValue))
        {
            plainText = string.Empty;
            wasEncrypted = false;
            return true;
        }

        var trimmed = storedValue.Trim();
        if (!trimmed.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            plainText = trimmed;
            wasEncrypted = false;
            return true;
        }

        wasEncrypted = true;
        if (TryUnprotectRawValue(trimmed, out var raw))
        {
            plainText = raw.Trim();
            return true;
        }

        plainText = string.Empty;
        return false;
    }

    internal static bool TryUnprotectText(string? storedValue, out string plainText, out bool wasEncrypted)
    {
        if (string.IsNullOrWhiteSpace(storedValue))
        {
            plainText = string.Empty;
            wasEncrypted = false;
            return true;
        }

        if (!storedValue.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            plainText = storedValue;
            wasEncrypted = false;
            return true;
        }

        wasEncrypted = true;
        if (TryUnprotectRawValue(storedValue, out var raw))
        {
            plainText = raw;
            return true;
        }

        plainText = string.Empty;
        return false;
    }

    private static string ProtectRawValue(string value, string description)
    {
        var protectOverride = ProtectBytesOverride;
        if (protectOverride is null && !OperatingSystem.IsWindows())
        {
            throw new CryptographicException(
                "Windows DPAPI is required to encrypt sensitive settings at rest and is unavailable on this platform.");
        }

        byte[] plainBytes = Encoding.UTF8.GetBytes(value);
        try
        {
            byte[] cipherBytes = protectOverride is not null
                ? protectOverride(plainBytes)
                : ProtectBytesWindows(plainBytes, description);

            if (cipherBytes is null || cipherBytes.Length == 0)
            {
                throw new CryptographicException("Windows DPAPI returned an empty ciphertext buffer.");
            }

            return EncryptedPrefix + Convert.ToBase64String(cipherBytes);
        }
        catch (CryptographicException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CryptographicException(
                "Не вдалося зашифрувати конфіденційні дані через Windows DPAPI. Збереження скасовано, щоб уникнути запису відкритим текстом.",
                ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static bool CanUnprotectProtectedBlob(string candidate)
    {
        // Only treat a "dpapi:" value as already encrypted when it genuinely decrypts under DPAPI.
        // This preserves Protect(Protect(x)) idempotency while still encrypting user text that starts with "dpapi:".
        return TryUnprotectRawValue(candidate, out _);
    }

    private static bool TryUnprotectRawValue(string prefixedValue, out string plainText)
    {
        plainText = string.Empty;

        var unprotectOverride = UnprotectBytesOverride;
        if (unprotectOverride is null && !OperatingSystem.IsWindows())
        {
            return false;
        }

        var base64 = prefixedValue[EncryptedPrefix.Length..];
        if (string.IsNullOrWhiteSpace(base64))
        {
            return false;
        }

        byte[]? plainBytes = null;
        try
        {
            byte[] cipherBytes = Convert.FromBase64String(base64);
            if (cipherBytes.Length == 0)
            {
                return false;
            }

            plainBytes = unprotectOverride is not null
                ? unprotectOverride(cipherBytes)
                : UnprotectBytesWindows(cipherBytes);

            if (plainBytes is null)
            {
                return false;
            }

            plainText = Encoding.UTF8.GetString(plainBytes);
            return true;
        }
        catch
        {
            plainText = string.Empty;
            return false;
        }
        finally
        {
            if (plainBytes is not null)
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
    }

    private static byte[] ProtectBytesWindows(byte[] plainBytes, string description)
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
                    description,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    cryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new CryptographicException($"CryptProtectData failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(ref inputBlob, zeroBeforeFree: true);
            FreeHGlobalBlob(ref entropyBlob, zeroBeforeFree: false);
            FreeLocalBlob(ref outputBlob, zeroBeforeFree: false);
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
                throw new CryptographicException($"CryptUnprotectData failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(ref inputBlob, zeroBeforeFree: false);
            FreeHGlobalBlob(ref entropyBlob, zeroBeforeFree: false);
            FreeLocalBlob(ref outputBlob, zeroBeforeFree: true);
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

    private static void FreeHGlobalBlob(ref DATA_BLOB blob, bool zeroBeforeFree)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            if (zeroBeforeFree && blob.cbData > 0)
            {
                ZeroUnmanagedMemory(blob.pbData, blob.cbData);
            }

            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    private static void FreeLocalBlob(ref DATA_BLOB blob, bool zeroBeforeFree)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            if (zeroBeforeFree && blob.cbData > 0)
            {
                ZeroUnmanagedMemory(blob.pbData, blob.cbData);
            }

            LocalFree(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    private static unsafe void ZeroUnmanagedMemory(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(new Span<byte>(ptr.ToPointer(), length));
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
