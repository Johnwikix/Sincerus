using System.Buffers.Binary;

namespace BassPlayerIpc.Shared;

/// <summary>Opt-in GetDspState reply. The regular push stream and legacy requests keep their original size.</summary>
public readonly record struct OutputEvidence(DspState State, long PlaybackId, int DecoderInputRate,
    int DecoderOutputRate, int SessionRate)
{
    public const byte Request = 1;
    public const int Size = DspProtocol.StateSize + 20;

    public void Write(Span<byte> data)
    {
        DspProtocol.WriteState(data[..DspProtocol.StateSize], State);
        var tail = data[DspProtocol.StateSize..];
        BinaryPrimitives.WriteInt64LittleEndian(tail, PlaybackId);
        BinaryPrimitives.WriteInt32LittleEndian(tail[8..], DecoderInputRate);
        BinaryPrimitives.WriteInt32LittleEndian(tail[12..], DecoderOutputRate);
        BinaryPrimitives.WriteInt32LittleEndian(tail[16..], SessionRate);
    }

    public static OutputEvidence Read(ReadOnlySpan<byte> data)
    {
        if (data.Length != Size) throw new InvalidDataException("Invalid output evidence size.");
        var tail = data[DspProtocol.StateSize..];
        return new(DspProtocol.ReadState(data[..DspProtocol.StateSize]), BinaryPrimitives.ReadInt64LittleEndian(tail),
            BinaryPrimitives.ReadInt32LittleEndian(tail[8..]), BinaryPrimitives.ReadInt32LittleEndian(tail[12..]),
            BinaryPrimitives.ReadInt32LittleEndian(tail[16..]));
    }
}
