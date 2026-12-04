using System;
using System.Runtime.InteropServices;
using System.Text;
using Companion.Core.Contracts;

namespace Companion.Infrastructure.Storage;

/// <summary>
/// 基于 Windows 原生 crypt32.dll DPAPI（当前用户域 CurrentUser + 专属熵值）的静态敏感凭证保护器。
/// 零第三方 NuGet 依赖，密文仅可由同一台机器上的当前 Windows 登录用户解密，100% 自动识别并兼容迁移旧版 Base64/明文数据。
/// </summary>
public sealed class WindowsDpapiProtector : ISecretProtector
{
    public const string CipherPrefix = "DPAPI:v1:";
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("BetterGiCompanion.DPAPI.CurrentUser.v1");

    public static WindowsDpapiProtector Instance { get; } = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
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

    public bool IsProtectedValue(string? stored) =>
        !string.IsNullOrWhiteSpace(stored) &&
        stored.StartsWith(CipherPrefix, StringComparison.Ordinal);

    public string ProtectBytes(byte[] plainBytes)
    {
        if (plainBytes == null || plainBytes.Length == 0) return string.Empty;
        byte[] cipher = ProtectRaw(plainBytes);
        return CipherPrefix + Convert.ToBase64String(cipher);
    }

    public bool TryUnprotectBytes(string? stored, out byte[] plainBytes, out bool wasLegacyUnprotected)
    {
        plainBytes = Array.Empty<byte>();
        wasLegacyUnprotected = false;
        if (string.IsNullOrWhiteSpace(stored)) return false;

        string trimmed = stored.Trim();
        if (IsProtectedValue(trimmed))
        {
            try
            {
                byte[] cipher = Convert.FromBase64String(trimmed[CipherPrefix.Length..]);
                plainBytes = UnprotectRaw(cipher);
                return plainBytes.Length > 0;
            }
            catch
            {
                plainBytes = Array.Empty<byte>();
                return false;
            }
        }

        // 兼容读取旧版明文 Base64 存档
        try
        {
            plainBytes = Convert.FromBase64String(trimmed);
            wasLegacyUnprotected = plainBytes.Length > 0;
            return wasLegacyUnprotected;
        }
        catch
        {
            return false;
        }
    }

    public string ProtectString(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;
        if (IsProtectedValue(plainText)) return plainText;
        return ProtectBytes(Encoding.UTF8.GetBytes(plainText));
    }

    public bool TryUnprotectString(string? stored, out string plainText, out bool wasLegacyUnprotected)
    {
        plainText = string.Empty;
        wasLegacyUnprotected = false;
        if (string.IsNullOrEmpty(stored)) return true;

        if (IsProtectedValue(stored))
        {
            if (!TryUnprotectBytes(stored, out byte[] bytes, out _)) return false;
            plainText = Encoding.UTF8.GetString(bytes);
            return true;
        }

        plainText = stored;
        wasLegacyUnprotected = true;
        return true;
    }

    private static byte[] ProtectRaw(byte[] plain)
    {
        DataBlob inBlob = default;
        DataBlob entBlob = default;
        DataBlob outBlob = default;
        try
        {
            inBlob = AllocBlob(plain);
            entBlob = AllocBlob(AppEntropy);
            if (!CryptProtectData(ref inBlob, "BetterGiCompanionSecret", ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                throw new InvalidOperationException($"Windows DPAPI 加密失败 (Win32={Marshal.GetLastWin32Error()})");
            }
            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(ref inBlob);
            FreeHGlobalBlob(ref entBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[] UnprotectRaw(byte[] cipher)
    {
        DataBlob inBlob = default;
        DataBlob entBlob = default;
        DataBlob outBlob = default;
        try
        {
            inBlob = AllocBlob(cipher);
            entBlob = AllocBlob(AppEntropy);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                throw new InvalidOperationException($"Windows DPAPI 解密失败 (Win32={Marshal.GetLastWin32Error()})");
            }
            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(ref inBlob);
            FreeHGlobalBlob(ref entBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = ptr };
    }

    private static void FreeHGlobalBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
        }
    }
}
