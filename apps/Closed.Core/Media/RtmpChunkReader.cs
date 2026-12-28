using System.Buffers.Binary;

namespace Closed.Core.Media;

/// <summary>RTMP チャンクリーダーが復号した 1 メッセージ。</summary>
public readonly record struct RtmpMessage(byte Type, uint StreamId, uint Timestamp, byte[] Payload);

/// <summary>有界 RTMP チャンクストリームリーダー。</summary>
public sealed class RtmpChunkReader(Stream stream, Action<uint>? onAckNeeded = null)
{
    private const uint MaxChunkSize = 64 * 1024;
    private const int MaxChunkStreams = 64;
    public int MaxMessageBytes { get; set; } = 4 * 1024 * 1024;

    private sealed class ChunkState
    {
        public uint Timestamp;
        public uint TimestampDelta;
        public uint MessageLength;
        public byte MessageType;
        public uint MessageStreamId;
        public bool HasExtendedTimestamp;
        public MemoryStream? Buffer;
    }

    private readonly Dictionary<uint, ChunkState> _states = [];
    private readonly byte[] _byteBuf = new byte[1];
    private readonly byte[] _hdrBuf = new byte[11];
    private uint _chunkSize = 128;
    private ulong _bytesRead;
    private ulong _lastAcked;
    public uint AcknowledgementWindow { get; set; }

    public void SetChunkSize(uint size)
    {
        if (size == 0 || size > MaxChunkSize)
        {
            throw new InvalidDataException($"不正な RTMP チャンクサイズです: {size}");
        }
        _chunkSize = size;
    }

    public void Abort(uint chunkStreamId)
    {
        if (_states.TryGetValue(chunkStreamId, out var st))
        {
            st.Buffer = null;
        }
    }

    public async Task<RtmpMessage> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var first = await ReadByteAsync(ct).ConfigureAwait(false);
            var fmt = (first >> 6) & 0x03;
            uint csid = (uint)(first & 0x3F);
            if (csid == 0)
            {
                csid = (uint)(await ReadByteAsync(ct).ConfigureAwait(false) + 64);
            }
            else if (csid == 1)
            {
                await ReadExactAsync(_hdrBuf.AsMemory(0, 2), ct).ConfigureAwait(false);
                csid = (uint)(_hdrBuf[1] * 256 + _hdrBuf[0] + 64);
            }

            if (!_states.TryGetValue(csid, out var st))
            {
                if (_states.Count >= MaxChunkStreams)
                {
                    throw new InvalidDataException("RTMP チャンクストリーム数が上限を超過しました。");
                }
                st = new ChunkState();
                _states[csid] = st;
            }

            var isNewMessage = st.Buffer is null;
            switch (fmt)
            {
                case 0:
                    await ReadExactAsync(_hdrBuf.AsMemory(0, 11), ct).ConfigureAwait(false);
                    var ts0 = ReadUInt24(_hdrBuf.AsSpan(0, 3));
                    st.MessageLength = ReadUInt24(_hdrBuf.AsSpan(3, 3));
                    st.MessageType = _hdrBuf[6];
                    st.MessageStreamId = BinaryPrimitives.ReadUInt32LittleEndian(_hdrBuf.AsSpan(7, 4));
                    st.HasExtendedTimestamp = ts0 == 0xFFFFFF;
                    st.Timestamp = st.HasExtendedTimestamp
                        ? await ReadUInt32BeAsync(ct).ConfigureAwait(false)
                        : ts0;
                    st.TimestampDelta = 0;
                    break;
                case 1:
                    await ReadExactAsync(_hdrBuf.AsMemory(0, 7), ct).ConfigureAwait(false);
                    var d1 = ReadUInt24(_hdrBuf.AsSpan(0, 3));
                    st.MessageLength = ReadUInt24(_hdrBuf.AsSpan(3, 3));
                    st.MessageType = _hdrBuf[6];
                    st.HasExtendedTimestamp = d1 == 0xFFFFFF;
                    st.TimestampDelta = st.HasExtendedTimestamp
                        ? await ReadUInt32BeAsync(ct).ConfigureAwait(false)
                        : d1;
                    st.Timestamp = unchecked(st.Timestamp + st.TimestampDelta);
                    break;
                case 2:
                    await ReadExactAsync(_hdrBuf.AsMemory(0, 3), ct).ConfigureAwait(false);
                    var d2 = ReadUInt24(_hdrBuf.AsSpan(0, 3));
                    st.HasExtendedTimestamp = d2 == 0xFFFFFF;
                    st.TimestampDelta = st.HasExtendedTimestamp
                        ? await ReadUInt32BeAsync(ct).ConfigureAwait(false)
                        : d2;
                    st.Timestamp = unchecked(st.Timestamp + st.TimestampDelta);
                    break;
                case 3:
                    if (st.HasExtendedTimestamp)
                    {
                        var ext = await ReadUInt32BeAsync(ct).ConfigureAwait(false);
                        if (isNewMessage)
                        {
                            st.TimestampDelta = ext;
                            st.Timestamp = unchecked(st.Timestamp + ext);
                        }
                    }
                    else if (isNewMessage)
                    {
                        st.Timestamp = unchecked(st.Timestamp + st.TimestampDelta);
                    }
                    break;
            }

            if (st.MessageLength > MaxMessageBytes)
            {
                throw new InvalidDataException($"RTMP メッセージサイズが上限超過です: {st.MessageLength}");
            }

            st.Buffer ??= new MemoryStream((int)Math.Min(st.MessageLength, 65536));
            var remaining = (int)st.MessageLength - (int)st.Buffer.Length;
            var toRead = (int)Math.Min((uint)remaining, _chunkSize);
            if (toRead > 0)
            {
                var buf = new byte[toRead];
                await ReadExactAsync(buf, ct).ConfigureAwait(false);
                st.Buffer.Write(buf, 0, buf.Length);
            }

            if (st.Buffer.Length >= st.MessageLength)
            {
                var payload = st.Buffer.ToArray();
                st.Buffer = null;
                return new RtmpMessage(st.MessageType, st.MessageStreamId, st.Timestamp, payload);
            }
        }
    }

    private async ValueTask<byte> ReadByteAsync(CancellationToken ct)
    {
        await ReadExactAsync(_byteBuf.AsMemory(0, 1), ct).ConfigureAwait(false);
        return _byteBuf[0];
    }

    private async ValueTask<uint> ReadUInt32BeAsync(CancellationToken ct)
    {
        await ReadExactAsync(_hdrBuf.AsMemory(0, 4), ct).ConfigureAwait(false);
        return BinaryPrimitives.ReadUInt32BigEndian(_hdrBuf.AsSpan(0, 4));
    }

    private async ValueTask ReadExactAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.Slice(offset), ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("RTMP 接続が切断されました。");
            }
            offset += read;
            _bytesRead += (ulong)read;
            if (AcknowledgementWindow > 0 && _bytesRead - _lastAcked >= AcknowledgementWindow)
            {
                _lastAcked = _bytesRead;
                onAckNeeded?.Invoke((uint)(_bytesRead & 0xFFFFFFFF));
            }
        }
    }

    private static uint ReadUInt24(ReadOnlySpan<byte> s) =>
        ((uint)s[0] << 16) | ((uint)s[1] << 8) | s[2];
}
