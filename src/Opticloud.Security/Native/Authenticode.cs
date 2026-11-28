using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Opticloud.Security.Native;

public enum SignatureStatus { Valid, Unsigned, Invalid, Untrusted, Error, NotAccessible }

public sealed record SignatureInfo(SignatureStatus Status, string? Signer, bool ByCatalog, uint Code)
{
    public bool IsValid => Status == SignatureStatus.Valid;
    public string Describe() => Status switch
    {
        SignatureStatus.Valid => $"firmado por {Signer ?? "(desconocido)"}{(ByCatalog ? " (catálogo de Windows)" : "")}",
        SignatureStatus.Unsigned => "sin firma digital",
        SignatureStatus.Invalid => $"firma INVÁLIDA (el archivo fue modificado después de firmarse, 0x{Code:X8})",
        SignatureStatus.Untrusted => $"firma no confiable (raíz no confiable, revocada o expirada, 0x{Code:X8})",
        SignatureStatus.NotAccessible => "no se pudo leer el archivo",
        _ => $"no se pudo verificar (0x{Code:X8})",
    };
}

/// <summary>
/// Verificación Authenticode con WinVerifyTrust: firma incrustada y, si no hay, firma por catálogo
/// (así firma Windows la mayoría de sus binarios). Sin red: no consulta revocación online.
/// Resultados en caché por ruta + tamaño + fecha de modificación.
/// </summary>
public static class Authenticode
{
    private static readonly ConcurrentDictionary<(string, long, long), SignatureInfo> Cache = new();

    public static SignatureInfo Verify(string path)
    {
        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists) return new(SignatureStatus.NotAccessible, null, false, 0); }
        catch { return new(SignatureStatus.NotAccessible, null, false, 0); }
        var key = (path.ToLowerInvariant(), fi.Length, fi.LastWriteTimeUtc.Ticks);
        return Cache.GetOrAdd(key, _ => VerifyUncached(path));
    }

    private static SignatureInfo VerifyUncached(string path)
    {
        var embedded = VerifyEmbedded(path, out var signer);
        if (embedded == 0) return new(SignatureStatus.Valid, signer, false, 0);
        if (embedded is TRUST_E_NOSIGNATURE or TRUST_E_SUBJECT_FORM_UNKNOWN or TRUST_E_PROVIDER_UNKNOWN)
        {
            var cat = VerifyCatalog(path, out signer, out bool foundInCatalog);
            if (foundInCatalog) return Classify(cat, signer, byCatalog: true);
            return new(SignatureStatus.Unsigned, null, false, embedded);
        }
        return Classify(embedded, null, byCatalog: false);
    }

    private static SignatureInfo Classify(uint code, string? signer, bool byCatalog) => code switch
    {
        0 => new(SignatureStatus.Valid, signer, byCatalog, 0),
        TRUST_E_BAD_DIGEST or 0x80096011 /* TRUST_E_CERT_SIGNATURE */ => new(SignatureStatus.Invalid, signer, byCatalog, code),
        CERT_E_UNTRUSTEDROOT or TRUST_E_EXPLICIT_DISTRUST or CERT_E_EXPIRED or CERT_E_REVOKED or CERT_E_CHAINING or TRUST_E_SUBJECT_NOT_TRUSTED
            => new(SignatureStatus.Untrusted, signer, byCatalog, code),
        TRUST_E_NOSIGNATURE => new(SignatureStatus.Unsigned, null, false, code),
        _ => new(SignatureStatus.Error, signer, byCatalog, code),
    };

    // ---------------- WinVerifyTrust ----------------

    private const uint TRUST_E_NOSIGNATURE = 0x800B0100, TRUST_E_SUBJECT_FORM_UNKNOWN = 0x800B0003, TRUST_E_PROVIDER_UNKNOWN = 0x800B0001,
        TRUST_E_BAD_DIGEST = 0x80096010, CERT_E_UNTRUSTEDROOT = 0x800B0109, TRUST_E_EXPLICIT_DISTRUST = 0x800B0111,
        CERT_E_EXPIRED = 0x800B0101, CERT_E_REVOKED = 0x800B010C, CERT_E_CHAINING = 0x800B010A, TRUST_E_SUBJECT_NOT_TRUSTED = 0x800B0004;

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WTD_UI_NONE = 2, WTD_REVOKE_NONE = 0, WTD_CHOICE_FILE = 1, WTD_CHOICE_CATALOG = 2;
    private const uint WTD_STATEACTION_VERIFY = 1, WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x10, WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000; // nada de red

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_CATALOG_INFO
    {
        public uint cbStruct;
        public uint dwCatalogVersion;
        public string pcwszCatalogFilePath;
        public string pcwszMemberTag;
        public string pcwszMemberFilePath;
        public IntPtr hMemberFile;
        public IntPtr pbCalculatedFileHash;
        public uint cbCalculatedFileHash;
        public IntPtr pcCatalogContext;
        public IntPtr hCatAdmin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pInfo;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner, [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CertGetNameStringW(IntPtr pCertContext, uint dwType, uint dwFlags, IntPtr pvTypePara, StringBuilder? pszNameString, uint cchNameString);

    private static uint VerifyEmbedded(string path, out string? signer)
    {
        var file = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(file, pFile, false);
            return Run(pFile, WTD_CHOICE_FILE, out signer);
        }
        finally { Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile); Marshal.FreeHGlobal(pFile); }
    }

    private static uint Run(IntPtr pInfo, uint choice, out string? signer)
    {
        signer = null;
        var data = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = WTD_UI_NONE,
            fdwRevocationChecks = WTD_REVOKE_NONE,
            dwUnionChoice = choice,
            pInfo = pInfo,
            dwStateAction = WTD_STATEACTION_VERIFY,
            dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL,
        };
        var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        var result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        try { signer = ReadSigner(data.hWVTStateData); } catch { signer = null; }
        data.dwStateAction = WTD_STATEACTION_CLOSE;
        WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        return result;
    }

    private static string? ReadSigner(IntPtr state)
    {
        if (state == IntPtr.Zero) return null;
        var prov = WTHelperProvDataFromStateData(state);
        if (prov == IntPtr.Zero) return null;
        var sgnr = WTHelperGetProvSignerFromChain(prov, 0, false, 0);
        if (sgnr == IntPtr.Zero) return null;
        var provCert = WTHelperGetProvCertFromChain(sgnr, 0);
        if (provCert == IntPtr.Zero) return null;
        var pCert = Marshal.ReadIntPtr(provCert, IntPtr.Size); // CRYPT_PROVIDER_CERT { DWORD cbStruct; PCCERT_CONTEXT pCert; ... }
        if (pCert == IntPtr.Zero) return null;
        const uint CERT_NAME_SIMPLE_DISPLAY_TYPE = 4;
        var n = CertGetNameStringW(pCert, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, IntPtr.Zero, null, 0);
        if (n <= 1) return null;
        var sb = new StringBuilder((int)n);
        CertGetNameStringW(pCert, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, IntPtr.Zero, sb, n);
        return sb.ToString();
    }

    // ---------------- Catálogos ----------------

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(out IntPtr phCatAdmin, IntPtr pgSubsystem, string pwszHashAlgorithm, IntPtr pStrongHashPolicy, uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr hCatAdmin, IntPtr hFile, ref uint pcbHash, byte[]? pbHash, uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr hCatAdmin, byte[] pbHash, uint cbHash, uint dwFlags, IntPtr phPrevCatInfo);

    [DllImport("wintrust.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr hCatAdmin, IntPtr hCatInfo, uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CATALOG_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string wszCatalogFile;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATCatalogInfoFromContext(IntPtr hCatInfo, ref CATALOG_INFO psCatInfo, uint dwFlags);

    private static uint VerifyCatalog(string path, out string? signer, out bool found)
    {
        signer = null; found = false;
        foreach (var alg in new[] { "SHA256", "SHA1" })
        {
            if (!CryptCATAdminAcquireContext2(out var hAdmin, IntPtr.Zero, alg, IntPtr.Zero, 0)) continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var hFile = fs.SafeFileHandle.DangerousGetHandle();
                uint cb = 0;
                CryptCATAdminCalcHashFromFileHandle2(hAdmin, hFile, ref cb, null, 0);
                if (cb == 0) continue;
                var hash = new byte[cb];
                if (!CryptCATAdminCalcHashFromFileHandle2(hAdmin, hFile, ref cb, hash, 0)) continue;
                var hCat = CryptCATAdminEnumCatalogFromHash(hAdmin, hash, cb, 0, IntPtr.Zero);
                if (hCat == IntPtr.Zero) continue;
                try
                {
                    var ci = new CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<CATALOG_INFO>(), wszCatalogFile = "" };
                    if (!CryptCATCatalogInfoFromContext(hCat, ref ci, 0)) continue;
                    found = true;
                    var info = new WINTRUST_CATALOG_INFO
                    {
                        cbStruct = (uint)Marshal.SizeOf<WINTRUST_CATALOG_INFO>(),
                        pcwszCatalogFilePath = ci.wszCatalogFile,
                        pcwszMemberTag = Convert.ToHexString(hash),
                        pcwszMemberFilePath = path,
                        hMemberFile = hFile,
                        hCatAdmin = hAdmin,
                    };
                    var p = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_CATALOG_INFO>());
                    try
                    {
                        Marshal.StructureToPtr(info, p, false);
                        return Run(p, WTD_CHOICE_CATALOG, out signer);
                    }
                    finally { Marshal.DestroyStructure<WINTRUST_CATALOG_INFO>(p); Marshal.FreeHGlobal(p); }
                }
                finally { CryptCATAdminReleaseCatalogContext(hAdmin, hCat, 0); }
            }
            catch (IOException) { return 0x80070020; }
            catch (UnauthorizedAccessException) { return 0x80070005; }
            finally { CryptCATAdminReleaseContext(hAdmin, 0); }
        }
        return TRUST_E_NOSIGNATURE;
    }
}
