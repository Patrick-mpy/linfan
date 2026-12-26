// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace LinFan.App.Services;

/// <summary>
/// Windows: checks an executable's embedded Authenticode signature with <c>WinVerifyTrust</c> and reads the signer of the
/// signature that was verified (not just the first certificate in the file). Revocation is not checked (neither the
/// revocation option nor the policy's own check) - that would send a request to the certificate authority on every
/// update; the chain itself is built as Windows always does.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class AuthenticodeCheck
{
    private const int TrustENoSignature = unchecked((int)0x800B0100);
    private const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    private const int TrustEProviderUnknown = unchecked((int)0x800B0001);

    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdRevocationCheckNone = 0x10;

    private static Guid _genericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    /// <summary>Never throws: a file that cannot be read or checked is <see cref="PublisherSignature.Untrusted"/>.</summary>
    /// <param name="signer">
    /// The signer that counts as <see cref="PublisherSignature.SignPath"/>; tests pass another one to prove the name is read.
    /// </param>
    public static PublisherSignature Check(string path, string signer = UpdateTrust.Signer)
    {
        IntPtr pathPtr = IntPtr.Zero, filePtr = IntPtr.Zero;
        var data = new WinTrustData();
        bool verified = false;
        try
        {
            pathPtr = Marshal.StringToHGlobalUni(path);
            var file = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = pathPtr };
            filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(file, filePtr, false);
            data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeNone,
                dwUnionChoice = WtdChoiceFile,
                pFile = filePtr,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = WtdRevocationCheckNone,
            };
            int status = WinVerifyTrust(new IntPtr(-1), ref _genericVerifyV2, ref data);
            verified = true;
            if (status == 0)
                return string.Equals(SignerName(data.hWVTStateData), signer, StringComparison.Ordinal)
                    ? PublisherSignature.SignPath
                    : PublisherSignature.Untrusted;
            // Microsoft's own pattern: only these last errors behind TRUST_E_NOSIGNATURE mean „no signature“ - anything
            // else is a signature that is there but broken.
            int lastError = Marshal.GetLastPInvokeError();
            return status == TrustENoSignature
                && lastError is TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown
                ? PublisherSignature.None
                : PublisherSignature.Untrusted;
        }
        catch (Exception ex) when (ex is ExternalException or System.Security.Cryptography.CryptographicException
                                       or DllNotFoundException or EntryPointNotFoundException)
        {
            return PublisherSignature.Untrusted;
        }
        finally
        {
            if (verified)
            {
                data.dwStateAction = WtdStateActionClose;
                WinVerifyTrust(new IntPtr(-1), ref _genericVerifyV2, ref data);
            }
            if (filePtr != IntPtr.Zero)
                Marshal.FreeHGlobal(filePtr);
            if (pathPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(pathPtr);
        }
    }

    /// <summary>Common name of the signer certificate of the signature WinVerifyTrust just verified, else <c>null</c>.</summary>
    private static string? SignerName(IntPtr stateData)
    {
        IntPtr provider = WTHelperProvDataFromStateData(stateData);
        if (provider == IntPtr.Zero)
            return null;
        IntPtr signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == IntPtr.Zero)
            return null;
        IntPtr providerCert = WTHelperGetProvCertFromChain(signer, 0);
        if (providerCert == IntPtr.Zero)
            return null;
        // CRYPT_PROVIDER_CERT: DWORD cbStruct, then (pointer-aligned) PCCERT_CONTEXT pCert.
        IntPtr certContext = Marshal.ReadIntPtr(providerCert, IntPtr.Size);
        if (certContext == IntPtr.Zero)
            return null;
        using var cert = new X509Certificate2(certContext); // duplicates the context; the state data keeps its own
        return cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid actionId, ref WinTrustData data);

    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);

    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr provData, uint signerIndex, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certIndex);
}
