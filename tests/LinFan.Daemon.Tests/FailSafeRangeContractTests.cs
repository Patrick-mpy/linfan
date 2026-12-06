// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Services;
using LinFan.Ipc.Messages;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The highest fail-safe limit is written down three times - Core may not reference the IPC contract: what
/// <c>setFailSafeTemp</c> accepts, what the sanitizer keeps from the file and what the GUI may suggest must stay one value.
/// </summary>
public class FailSafeRangeContractTests
{
    [Fact]
    public void TheHighestLimit_IsTheSameEverywhere()
    {
        Assert.Equal(IpcCommand.MaxFailSafeTempC, FailSafeSuggestion.MaxC);
        Assert.Equal(IpcCommand.MaxFailSafeTempC, ConfigSanitizer.MaxFailSafeC);
    }
}
