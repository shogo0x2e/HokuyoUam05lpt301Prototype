using System;

namespace HokuyoUam05lpt301Prototype;

public sealed class UamFrame
{
    public string Header { get; init; } = string.Empty;
    public string SubHeader { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public byte[] RawData { get; init; } = Array.Empty<byte>();

    public byte OperatingMode { get; init; }
    public ushort AreaNumber { get; init; }
    public byte ErrorState { get; init; }
    public byte LockoutState { get; init; }
    public byte Ossd1 { get; init; }
    public byte Ossd2 { get; init; }
    public byte Ossd3 { get; init; }
    public byte Ossd4 { get; init; }
    public uint Timestamp { get; init; }
    public ushort EncoderSpeed { get; init; }
    public ushort[] Distances { get; init; } = Array.Empty<ushort>();
    public ushort[] Distance => Distances;

    public bool HasDistanceData => Distances.Length > 0;

    public static bool IsErrorDistance(ushort distance) => UamCodec.IsErrorDistance(distance);
}
