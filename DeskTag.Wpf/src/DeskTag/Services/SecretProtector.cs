using System.Runtime.InteropServices;
using System.Text;

namespace DeskTag.Services;

/// <summary>
/// 基于 Windows 原生 DPAPI (crypt32.dll) 的本地密钥保护器：
/// - 零外部 NuGet 依赖，直接使用当前 Windows 登录用户密钥加密（CRYPTPROTECT_UI_FORBIDDEN）；
/// - 密文带 "dpapi:" 前缀，自动兼容旧版明文配置平滑迁移；
/// - 跨机或换账号无法解密时安全返回空字符串而不崩溃。
/// </summary>
public static class SecretProtector
{
    public const string CipherPrefix = "dpapi:";
    private const uint CryptProtectUiForbidden = 0x01;
    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("DeskTag.SecretProtector.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public IntPtr PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>使用当前用户 Windows DPAPI 加密敏感字符串（幂等，已加密文本不重复加密）。</summary>
    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;
        if (plainText.StartsWith(CipherPrefix, StringComparison.Ordinal)) return plainText;

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        var inBlob = default(DataBlob);
        var entropyBlob = default(DataBlob);
        var outBlob = default(DataBlob);

        try
        {
            inBlob = AllocBlob(plainBytes);
            entropyBlob = AllocBlob(EntropyBytes);

            if (!CryptProtectData(ref inBlob, "DeskTagSecret", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                // 极端受限环境下加密失败时回退原值，保证功能不中断
                return plainText;
            }

            byte[] cipherBytes = new byte[outBlob.CbData];
            Marshal.Copy(outBlob.PbData, cipherBytes, 0, outBlob.CbData);
            return CipherPrefix + Convert.ToBase64String(cipherBytes);
        }
        catch
        {
            return plainText;
        }
        finally
        {
            FreeHGlobalBlob(ref inBlob);
            FreeHGlobalBlob(ref entropyBlob);
            if (outBlob.PbData != IntPtr.Zero) LocalFree(outBlob.PbData);
        }
    }

    /// <summary>解密由 Protect 生成的 DPAPI 密文；若是旧版明文则原样返回以实现无感迁移。</summary>
    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (!stored.StartsWith(CipherPrefix, StringComparison.Ordinal)) return stored;

        byte[] cipherBytes;
        try
        {
            cipherBytes = Convert.FromBase64String(stored[CipherPrefix.Length..]);
        }
        catch
        {
            return string.Empty;
        }

        var inBlob = default(DataBlob);
        var entropyBlob = default(DataBlob);
        var outBlob = default(DataBlob);

        try
        {
            inBlob = AllocBlob(cipherBytes);
            entropyBlob = AllocBlob(EntropyBytes);

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                return string.Empty;
            }

            byte[] plainBytes = new byte[outBlob.CbData];
            Marshal.Copy(outBlob.PbData, plainBytes, 0, outBlob.CbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            FreeHGlobalBlob(ref inBlob);
            FreeHGlobalBlob(ref entropyBlob);
            if (outBlob.PbData != IntPtr.Zero) LocalFree(outBlob.PbData);
        }
    }

    public static bool IsProtected(string? value)
        => !string.IsNullOrEmpty(value) && value.StartsWith(CipherPrefix, StringComparison.Ordinal);

    private static DataBlob AllocBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { CbData = bytes.Length, PbData = ptr };
    }

    private static void FreeHGlobalBlob(ref DataBlob blob)
    {
        if (blob.PbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.PbData);
            blob.PbData = IntPtr.Zero;
            blob.CbData = 0;
        }
    }
}
