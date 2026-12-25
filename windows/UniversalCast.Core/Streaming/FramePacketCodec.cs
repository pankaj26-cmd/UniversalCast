using System.Buffers.Binary;

namespace UniversalCast.Core.Streaming;

public sealed record ReassembledFrame(
    uint FrameId,
    int Width,
    int Height,
    byte Flags,
    long TimestampMs,
    byte[] Payload)
{
    public const byte FlagJpegVideo = 1;
    public const byte FlagOpusAudio = 2;
}

/// <summary>
/// Binary chunker and bounded reassembler for encrypted WebRTC DataChannel frame transport.
/// Header layout (22 bytes, little-endian):
/// [0..1]   Magic 'U','C' (0x55, 0x43)
/// [2..5]   FrameId (uint32)
/// [6..7]   ChunkIndex (uint16)
/// [8..9]   ChunkCount (uint16)
/// [10..11] Width (uint16)
/// [12..13] Height (uint16)
/// [14]     Flags (1=JPEG video, 2=Opus audio)
/// [15..22] TimestampMs (int64) -> wait: total 23 bytes
/// </summary>
public static class FramePacketCodec
{
    public const byte Magic0 = 0x55; // 'U'
    public const byte Magic1 = 0x43; // 'C'
    public const int HeaderSize = 23;
    public const int DefaultMaxChunkPayload = 16 * 1024; // 16 KB fits SCTP MTU comfortably

    public static IReadOnlyList<byte[]> ChunkFrame(
        uint frameId,
        int width,
        int height,
        byte flags,
        long timestampMs,
        ReadOnlySpan<byte> payload,
        int maxChunkPayload = DefaultMaxChunkPayload)
    {
        if (payload.Length == 0)
            return [];

        var chunkPayloadSize = Math.Clamp(maxChunkPayload, 1024, 60 * 1024);
        var chunkCount = (payload.Length + chunkPayloadSize - 1) / chunkPayloadSize;
        if (chunkCount > ushort.MaxValue)
            throw new ArgumentException("Frame payload exceeds maximum chunk count.");

        var chunks = new List<byte[]>(chunkCount);
        for (var i = 0; i < chunkCount; i++)
        {
            var offset = i * chunkPayloadSize;
            var len = Math.Min(chunkPayloadSize, payload.Length - offset);
            var packet = new byte[HeaderSize + len];

            packet[0] = Magic0;
            packet[1] = Magic1;
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(2, 4), frameId);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6, 2), (ushort)i);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8, 2), (ushort)chunkCount);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(10, 2), (ushort)Math.Clamp(width, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(12, 2), (ushort)Math.Clamp(height, 0, ushort.MaxValue));
            packet[14] = flags;
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(15, 8), timestampMs);

            payload.Slice(offset, len).CopyTo(packet.AsSpan(HeaderSize, len));
            chunks.Add(packet);
        }

        return chunks;
    }

    public static bool TryParseHeader(
        ReadOnlySpan<byte> packet,
        out uint frameId,
        out ushort chunkIndex,
        out ushort chunkCount,
        out int width,
        out int height,
        out byte flags,
        out long timestampMs)
    {
        if (packet.Length < HeaderSize || packet[0] != Magic0 || packet[1] != Magic1)
        {
            frameId = 0; chunkIndex = 0; chunkCount = 0; width = 0; height = 0; flags = 0; timestampMs = 0;
            return false;
        }

        frameId = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(2, 4));
        chunkIndex = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(6, 2));
        chunkCount = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(8, 2));
        width = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(10, 2));
        height = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(12, 2));
        flags = packet[14];
        timestampMs = BinaryPrimitives.ReadInt64LittleEndian(packet.Slice(15, 8));
        return chunkCount > 0 && chunkIndex < chunkCount;
    }
}

/// <summary>
/// Bounded frame reassembler that evicts old incomplete frames to keep memory flat during 60+ min sessions.
/// </summary>
public sealed class FrameReassembler
{
    private sealed class PartialFrame
    {
        public required byte[]?[] Chunks { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required byte Flags { get; init; }
        public required long TimestampMs { get; init; }
        public int ReceivedCount { get; set; }
        public long LastUpdateTicks { get; set; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<uint, PartialFrame> _pending = [];
    private readonly int _maxPendingFrames;

    public FrameReassembler(int maxPendingFrames = 4)
    {
        _maxPendingFrames = Math.Max(2, maxPendingFrames);
    }

    public ReassembledFrame? Push(ReadOnlySpan<byte> packet)
    {
        if (!FramePacketCodec.TryParseHeader(
                packet, out var frameId, out var idx, out var count,
                out var width, out var height, out var flags, out var ts))
        {
            return null;
        }

        var payload = packet[FramePacketCodec.HeaderSize..].ToArray();

        lock (_lock)
        {
            if (!_pending.TryGetValue(frameId, out var partial))
            {
                if (_pending.Count >= _maxPendingFrames)
                {
                    var oldestKey = _pending.OrderBy(kv => kv.Value.LastUpdateTicks).First().Key;
                    _pending.Remove(oldestKey);
                }

                partial = new PartialFrame
                {
                    Chunks = new byte[count][],
                    Width = width,
                    Height = height,
                    Flags = flags,
                    TimestampMs = ts,
                    LastUpdateTicks = Environment.TickCount64
                };
                _pending[frameId] = partial;
            }

            if (partial.Chunks.Length != count)
            {
                _pending.Remove(frameId);
                return null;
            }

            if (partial.Chunks[idx] is null)
            {
                partial.Chunks[idx] = payload;
                partial.ReceivedCount++;
                partial.LastUpdateTicks = Environment.TickCount64;
            }

            if (partial.ReceivedCount < count)
                return null;

            _pending.Remove(frameId);
            var totalLen = 0;
            for (var i = 0; i < count; i++)
                totalLen += partial.Chunks[i]!.Length;

            var assembled = new byte[totalLen];
            var pos = 0;
            for (var i = 0; i < count; i++)
            {
                var c = partial.Chunks[i]!;
                Buffer.BlockCopy(c, 0, assembled, pos, c.Length);
                pos += c.Length;
            }

            return new ReassembledFrame(frameId, partial.Width, partial.Height, partial.Flags, partial.TimestampMs, assembled);
        }
    }

    public void Reset()
    {
        lock (_lock)
            _pending.Clear();
    }
}
