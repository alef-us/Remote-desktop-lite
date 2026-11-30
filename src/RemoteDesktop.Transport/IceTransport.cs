using RemoteDesktop.Protocol;
using SIPSorcery.Net;
using System.Net.Sockets;

namespace RemoteDesktop.Transport;

public static class IceTransport
{
    public static RTCConfiguration Configure(IceConfiguration ice, bool relayOnly)
    {
        ice.Validate(DateTimeOffset.UtcNow);
        if (relayOnly && !ice.Servers.Any(server => IceServerUrl.IsTurn(server.Url)))
            throw new InvalidDataException("Relay-only mode requires a configured TURN server; direct fallback is disabled.");
        return new RTCConfiguration
        {
            iceTransportPolicy = relayOnly ? RTCIceTransportPolicy.relay : RTCIceTransportPolicy.all,
            iceServers = ice.Servers.Select(server => new RTCIceServer
            {
                urls = server.Url,
                username = server.Username,
                credential = server.Credential,
                credentialType = RTCIceCredentialType.password
            }).ToList()
        };
    }
}

public sealed record IcePath(RTCIceCandidateType LocalType, RTCIceCandidateType RemoteType,
    RTCIceProtocol MediaProtocol, ProtocolType? LocalRelayTransport)
{
    public bool Relayed => LocalType == RTCIceCandidateType.relay || RemoteType == RTCIceCandidateType.relay;
    public override string ToString() =>
        $"ICE: {(Relayed ? "relay" : "direct")}; local={LocalType}, remote={RemoteType}, media={MediaProtocol}" +
        (LocalRelayTransport is { } transport ? $"; local TURN={transport}" : "");
}
