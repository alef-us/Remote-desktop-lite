using SIPSorceryMedia.Abstractions;

namespace RemoteDesktop.Transport;

/// <summary>Shared VP8 constants for the host and the viewer.</summary>
public static class VpxCodec
{
    public const int PayloadId = 96;
    public const int ClockRate = 90000;

    public static readonly VideoCodecsEnum Vp8 = VideoCodecsEnum.VP8;
}
