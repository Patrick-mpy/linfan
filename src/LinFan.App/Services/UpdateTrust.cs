// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.App.Services;

/// <summary>
/// May „Install update“ run a downloaded setup whose hash matched? A setup signed by <see cref="Signer"/> always may. An
/// unsigned one only while this build is unsigned too: once LinFan ships signed, a signed build never installs an
/// unsigned setup, so whoever swaps a release's files cannot step it back. An unsigned build moves up to a signed release
/// on its own. A signature that is present but does not verify, or names someone else, is never accepted.
/// </summary>
public static class UpdateTrust
{
    /// <summary>The signer of LinFan's Windows releases (SignPath's certificate for open-source projects).</summary>
    public const string Signer = "SignPath Foundation";

    public static bool MayRun(PublisherSignature thisBuild, PublisherSignature setup) => setup switch
    {
        PublisherSignature.SignPath => true,
        PublisherSignature.None => thisBuild == PublisherSignature.None,
        _ => false,
    };
}
