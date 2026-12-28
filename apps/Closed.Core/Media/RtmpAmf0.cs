using System.Buffers.Binary;
using System.Text;

namespace Closed.Core.Media;

/// <summary>RTMP コマンド／メタデータ用の最小 AMF0 エンコーダ・デコーダ。</summary>
public static class RtmpAmf0
{
    private const int MaxValues = 64;
    private const int MaxEntries = 128;

    public static List<object?> Decode(ReadOnlySpan<byte> data)
    {
        var list = new List<object?>();
        var offset = 0;
        while (offset < data.Length)
        {
            if (list.Count >= MaxValues)
            {
                throw new InvalidDataException("AMF0 値数が上限を超過しました。");
            }
            list.Add(ReadValue(data, ref offset, depth: 0));
        }
        return list;
    }

    public static byte[] Encode(params object?[] values)
    {
        using var ms = new MemoryStream();
        foreach (var value in values)
        {
            WriteValue(ms, value);
        }
        return ms.ToArray();
    }

    private static object? ReadValue(ReadOnlySpan<byte> data, ref int offset, int depth)
    {
        if (depth > 8 || offset >= data.Length)
        {
            throw new InvalidDataException("AMF0 データが不正または深すぎます。");
        }

        var marker = data[offset++];
        return marker switch
        {
            0x00 => ReadNumber(data, ref offset),
            0x01 => ReadBoolean(data, ref offset),
            0x02 => ReadShortString(data, ref offset),
            0x03 => ReadObject(data, ref offset, depth + 1),
            0x05 => null, // Null
            0x06 => null, // Undefined
            0x08 => ReadEcmaArray(data, ref offset, depth + 1),
            0x0A => ReadStrictArray(data, ref offset, depth + 1),
            0x0C => ReadLongString(data, ref offset),
            _ => throw new InvalidDataException($"未対応の AMF0 マーカーです: 0x{marker:X2}"),
        };
    }

    private static double ReadNumber(ReadOnlySpan<byte> data, ref int offset)
    {
        if (data.Length - offset < 8) throw new InvalidDataException("AMF0 Number が途中で終了しています。");
        var v = BinaryPrimitives.ReadDoubleBigEndian(data.Slice(offset, 8));
        offset += 8;
        return v;
    }

    private static bool ReadBoolean(ReadOnlySpan<byte> data, ref int offset)
    {
        if (data.Length - offset < 1) throw new InvalidDataException("AMF0 Boolean が途中で終了しています。");
        return data[offset++] != 0;
    }

    private static string ReadShortString(ReadOnlySpan<byte> data, ref int offset)
    {
        if (data.Length - offset < 2) throw new InvalidDataException("AMF0 String 長が不足しています。");
        var len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
        offset += 2;
        if (data.Length - offset < len) throw new InvalidDataException("AMF0 String 本体が不足しています。");
        var s = Encoding.UTF8.GetString(data.Slice(offset, len));
        offset += len;
        return s;
    }

    private static string ReadLongString(ReadOnlySpan<byte> data, ref int offset)
    {
        if (data.Length - offset < 4) throw new InvalidDataException("AMF0 LongString 長が不足しています。");
        var len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        if (len > (uint)(data.Length - offset)) throw new InvalidDataException("AMF0 LongString 本体が不足しています。");
        var s = Encoding.UTF8.GetString(data.Slice(offset, (int)len));
        offset += (int)len;
        return s;
    }

    private static Dictionary<string, object?> ReadObject(ReadOnlySpan<byte> data, ref int offset, int depth)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (true)
        {
            if (dict.Count >= MaxEntries) throw new InvalidDataException("AMF0 Object 項目数が上限を超過しました。");
            var key = ReadShortString(data, ref offset);
            if (key.Length == 0 && offset < data.Length && data[offset] == 0x09)
            {
                offset++;
                return dict;
            }
            dict[key] = ReadValue(data, ref offset, depth);
        }
    }

    private static Dictionary<string, object?> ReadEcmaArray(ReadOnlySpan<byte> data, ref int offset, int depth)
    {
        if (data.Length - offset < 4) throw new InvalidDataException("AMF0 EcmaArray 長が不足しています。");
        offset += 4;
        return ReadObject(data, ref offset, depth);
    }

    private static List<object?> ReadStrictArray(ReadOnlySpan<byte> data, ref int offset, int depth)
    {
        if (data.Length - offset < 4) throw new InvalidDataException("AMF0 StrictArray 長が不足しています。");
        var count = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        if (count > MaxEntries) throw new InvalidDataException("AMF0 StrictArray 要素数が上限を超過しました。");
        var list = new List<object?>((int)count);
        for (uint i = 0; i < count; i++)
        {
            list.Add(ReadValue(data, ref offset, depth));
        }
        return list;
    }

    private static void WriteValue(Stream ms, object? value)
    {
        Span<byte> buf = stackalloc byte[8];
        switch (value)
        {
            case null:
                ms.WriteByte(0x05);
                break;
            case bool b:
                ms.WriteByte(0x01);
                ms.WriteByte(b ? (byte)1 : (byte)0);
                break;
            case double d:
                ms.WriteByte(0x00);
                BinaryPrimitives.WriteDoubleBigEndian(buf, d);
                ms.Write(buf);
                break;
            case int i:
                WriteValue(ms, (double)i);
                break;
            case uint u:
                WriteValue(ms, (double)u);
                break;
            case string s:
                ms.WriteByte(0x02);
                WriteShortStringBody(ms, s);
                break;
            case IDictionary<string, object?> dict:
                ms.WriteByte(0x03);
                foreach (var (k, v) in dict)
                {
                    WriteShortStringBody(ms, k);
                    WriteValue(ms, v);
                }
                ms.Write([0x00, 0x00, 0x09]);
                break;
            case IReadOnlyList<string> strList:
                ms.WriteByte(0x0A);
                BinaryPrimitives.WriteUInt32BigEndian(buf[..4], (uint)strList.Count);
                ms.Write(buf[..4]);
                foreach (var item in strList)
                {
                    WriteValue(ms, item);
                }
                break;
            default:
                throw new NotSupportedException($"未対応の AMF0 型です: {value.GetType().Name}");
        }
    }

    private static void WriteShortStringBody(Stream ms, string s)
    {
        var utf8 = Encoding.UTF8.GetBytes(s);
        if (utf8.Length > ushort.MaxValue)
        {
            throw new InvalidDataException("AMF0 String が長すぎます。");
        }
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)utf8.Length);
        ms.Write(len);
        ms.Write(utf8);
    }
}
