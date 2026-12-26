// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>What the Authenticode check found on a Windows executable.</summary>
public enum PublisherSignature
{
    /// <summary>No signature at all - every release before SignPath signing.</summary>
    None,
    /// <summary>A valid signature whose signer is <see cref="UpdateTrust.Signer"/>.</summary>
    SignPath,
    /// <summary>A signature that does not verify, or a valid one from any other signer.</summary>
    Untrusted,
}
