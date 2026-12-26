// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using LinFan.App.Services;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>Runs on Windows only - elsewhere there is no WinVerifyTrust and the check is never called.</summary>
public class AuthenticodeCheckTests
{
    [Fact]
    public void ALocallyBuiltAssembly_HasNoSignature()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal(PublisherSignature.None, AuthenticodeCheck.Check(typeof(UpdateTrust).Assembly.Location));
    }

    [Fact]
    public void AValidSignatureOfAnotherSigner_IsUntrusted()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // The .NET runtime carries Microsoft's embedded Authenticode signature.
        string coreclr = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");
        Assert.Equal(PublisherSignature.Untrusted, AuthenticodeCheck.Check(coreclr));
    }

    [Fact]
    public void TheSignerIsReadFromTheVerifiedSignature()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // The runtime's signer certificate is issued to „.NET“; matching it proves the name is really read, not null.
        string coreclr = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");
        Assert.Equal(PublisherSignature.SignPath, AuthenticodeCheck.Check(coreclr, signer: ".NET"));
    }

    [Fact]
    public void ABrokenSignature_IsUntrusted_NotUnsigned()
    {
        if (!OperatingSystem.IsWindows())
            return;
        string copy = Path.Combine(Path.GetTempPath(), "linfan-sigtest-" + Guid.NewGuid().ToString("N") + ".dll");
        byte[] bytes = File.ReadAllBytes(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll"));
        bytes[bytes.Length / 2] ^= 0xFF; // inside the signed code - the hash no longer matches
        File.WriteAllBytes(copy, bytes);
        try
        {
            Assert.Equal(PublisherSignature.Untrusted, AuthenticodeCheck.Check(copy));
        }
        finally
        {
            File.Delete(copy);
        }
    }

    [Fact]
    public void AMissingFile_IsUntrusted()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal(PublisherSignature.Untrusted, AuthenticodeCheck.Check(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe")));
    }
}
