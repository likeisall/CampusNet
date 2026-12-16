using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CampusNet.Core.Services;

public static class PasswordProtector
{
    public const string Prefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] AppEntropy = "CampusNet-WinUI-DPAPI-v1"u8.ToArray();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static bool IsProtected(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           value.TrimStart().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static string EnsureProtected(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        return IsProtected(value) ? value.Trim() : Protect(value);
    }

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return "";

        var inputBytes = Encoding.UTF8.GetBytes(plainText);
        var inBlob = default(DataBlob);
        var entropyBlob = default(DataBlob);
        var outBlob = default(DataBlob);

        try
        {
            inBlob = AllocBlob(inputBytes);
            entropyBlob = AllocBlob(AppEntropy);

            if (!CryptProtectData(
                ref inBlob,
                "CampusNet Account Password",
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outBlob))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows DPAPI 加密失败");
            }

            var cipherBytes = new byte[outBlob.cbData];
            if (outBlob.cbData > 0 && outBlob.pbData != IntPtr.Zero)
                Marshal.Copy(outBlob.pbData, cipherBytes, 0, outBlob.cbData);

            return Prefix + Convert.ToBase64String(cipherBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(inputBytes);
            FreeHGlobalBlob(ref inBlob);
            FreeHGlobalBlob(ref entropyBlob);
            FreeLocalBlob(ref outBlob);
        }
    }

    public static bool TryUnprotect(string? stored, out string plainText)
    {
        if (string.IsNullOrEmpty(stored))
        {
            plainText = "";
            return true;
        }

        var trimmed = stored.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            plainText = stored;
            return true;
        }

        var payload = trimmed[Prefix.Length..];
        byte[] cipherBytes;
        try
        {
            cipherBytes = Convert.FromBase64String(payload);
        }
        catch
        {
            plainText = "";
            return false;
        }

        var inBlob = default(DataBlob);
        var entropyBlob = default(DataBlob);
        var outBlob = default(DataBlob);

        try
        {
            inBlob = AllocBlob(cipherBytes);
            entropyBlob = AllocBlob(AppEntropy);

            if (!CryptUnprotectData(
                ref inBlob,
                IntPtr.Zero,
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outBlob))
            {
                plainText = "";
                return false;
            }

            var plainBytes = new byte[outBlob.cbData];
            try
            {
                if (outBlob.cbData > 0 && outBlob.pbData != IntPtr.Zero)
                    Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);

                plainText = Encoding.UTF8.GetString(plainBytes);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch
        {
            plainText = "";
            return false;
        }
        finally
        {
            FreeHGlobalBlob(ref inBlob);
            FreeHGlobalBlob(ref entropyBlob);
            FreeLocalBlob(ref outBlob);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        if (bytes.Length == 0)
            return new DataBlob { cbData = 0, pbData = IntPtr.Zero };

        var ptr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return new DataBlob { cbData = bytes.Length, pbData = ptr };
        }
        catch
        {
            Marshal.FreeHGlobal(ptr);
            throw;
        }
    }

    private static void ZeroNativeMemory(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0) return;
        for (var i = 0; i < length; i++)
            Marshal.WriteByte(ptr, i, 0);
    }

    private static void FreeHGlobalBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            try
            {
                ZeroNativeMemory(blob.pbData, blob.cbData);
            }
            finally
            {
                Marshal.FreeHGlobal(blob.pbData);
                blob.pbData = IntPtr.Zero;
            }
        }
        blob.cbData = 0;
    }

    private static void FreeLocalBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            try
            {
                ZeroNativeMemory(blob.pbData, blob.cbData);
            }
            finally
            {
                LocalFree(blob.pbData);
                blob.pbData = IntPtr.Zero;
            }
        }
        blob.cbData = 0;
    }
}
