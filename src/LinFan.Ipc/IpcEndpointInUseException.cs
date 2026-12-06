// SPDX-License-Identifier: GPL-3.0-or-later

namespace LinFan.Ipc;

/// <summary>
/// Another daemon holds the endpoint. The caller must not take it over: the fans are that daemon's. Whether it still
/// serves (<see cref="Serving"/>) or holds the endpoint without sending anything - stopped, stuck, still starting -
/// decides whether the fans may stay as it left them.
/// </summary>
public sealed class IpcEndpointInUseException : IOException
{
    public IpcEndpointInUseException(string endpoint, bool serving, int? holderProcessId = null)
        : base(serving
            ? $"A daemon already runs on the IPC endpoint {endpoint}."
            : $"A process that sends nothing holds the IPC endpoint {endpoint}.")
    {
        Endpoint = endpoint;
        Serving = serving;
        HolderProcessId = holderProcessId;
    }

    public string Endpoint { get; }

    /// <summary>The other daemon sent its snapshot (or closed the probe at its client cap): it runs.</summary>
    public bool Serving { get; }

    /// <summary>The holding process, where the transport can name it (the Windows pipe); <c>null</c> otherwise.</summary>
    public int? HolderProcessId { get; }
}
