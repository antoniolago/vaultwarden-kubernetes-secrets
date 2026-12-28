using System.Buffers.Binary;
using System.Text;

namespace VaultwardenK8sSync.Services.Crypto;

/// <summary>
/// Minimal CBOR codec for the Bitwarden V2 structures: COSE keys, COSE_Encrypt0 messages,
/// sealed data envelopes and the versioned cipher blob. Handles definite-length items only.
/// </summary>
internal static class Cbor
{
    private const int MaxDepth = 64;

    public sealed record Tagged(ulong Tag, object? Value);

    public static object? Decode(byte[] data)
    {
        var index = 0;
        var value = Read(data, ref index, 0);
        if (index != data.Length)
            throw new FormatException("Trailing bytes after CBOR item");
        return value;
    }

    private static object? Read(byte[] data, ref int index, int depth)
    {
        if (depth > MaxDepth)
            throw new FormatException("CBOR nesting depth exceeds limit");
        if (index >= data.Length)
            throw new FormatException("Unexpected end of CBOR data");

        var initial = data[index++];
        var major = (byte)(initial >> 5);
        var additional = initial & 0x1f;

        if (additional == 31)
            throw new FormatException("Indefinite-length CBOR items are not supported");

        var argument = ReadArgument(data, ref index, additional);

        switch (major)
        {
            case 0:
                return (long)argument;
            case 1:
                return -1L - (long)argument;
            case 2:
                return ReadBytes(data, ref index, argument);
            case 3:
                return Encoding.UTF8.GetString(ReadBytes(data, ref index, argument));
            case 4:
            {
                var count = ValidateCollectionLength(data, index, argument, 1);
                var list = new List<object?>(Math.Min(count, 1024));
                for (var i = 0; i < count; i++)
                    list.Add(Read(data, ref index, depth + 1));
                return list;
            }
            case 5:
            {
                var count = ValidateCollectionLength(data, index, argument, 2);
                var map = new Dictionary<object, object?>(Math.Min(count, 1024));
                for (var i = 0; i < count; i++)
                {
                    var key = Read(data, ref index, depth + 1) ?? throw new FormatException("CBOR map key is null");
                    map[key] = Read(data, ref index, depth + 1);
                }
                return map;
            }
            case 6:
                return new Tagged(argument, Read(data, ref index, depth + 1));
            case 7:
                return additional switch
                {
                    20 => false,
                    21 => true,
                    22 => null,
                    _ => throw new FormatException($"Unsupported CBOR simple value {additional}")
                };
            default:
                throw new FormatException($"Unsupported CBOR major type {major}");
        }
    }

    public static byte[] Encode(object? value)
    {
        using var stream = new MemoryStream();
        Write(stream, value);
        return stream.ToArray();
    }

    private static void Write(Stream stream, object? value)
    {
        switch (value)
        {
            case null:
                stream.WriteByte(0xf6);
                break;
            case bool boolean:
                stream.WriteByte(boolean ? (byte)0xf5 : (byte)0xf4);
                break;
            case byte[] bytes:
                WriteHead(stream, 2, (ulong)bytes.Length);
                stream.Write(bytes);
                break;
            case string text:
                var utf8 = Encoding.UTF8.GetBytes(text);
                WriteHead(stream, 3, (ulong)utf8.Length);
                stream.Write(utf8);
                break;
            case int or long or ulong:
            {
                var number = Convert.ToInt64(value);
                if (number >= 0)
                    WriteHead(stream, 0, (ulong)number);
                else
                    WriteHead(stream, 1, (ulong)(-1 - number));
                break;
            }
            case IList<object?> list:
                WriteHead(stream, 4, (ulong)list.Count);
                foreach (var item in list)
                    Write(stream, item);
                break;
            case IDictionary<object, object?> map:
                WriteHead(stream, 5, (ulong)map.Count);
                foreach (var (key, item) in map)
                {
                    Write(stream, key);
                    Write(stream, item);
                }
                break;
            default:
                throw new NotSupportedException($"Cannot encode {value.GetType().Name} as CBOR");
        }
    }

    private static ulong ReadArgument(byte[] data, ref int index, int additional)
    {
        if (additional < 24)
            return (ulong)additional;

        var size = additional switch
        {
            24 => 1,
            25 => 2,
            26 => 4,
            27 => 8,
            _ => throw new FormatException($"Unsupported CBOR additional information {additional}")
        };

        if (index + size > data.Length)
            throw new FormatException("Unexpected end of CBOR data");

        var span = data.AsSpan(index, size);
        index += size;
        return size switch
        {
            1 => span[0],
            2 => BinaryPrimitives.ReadUInt16BigEndian(span),
            4 => BinaryPrimitives.ReadUInt32BigEndian(span),
            _ => BinaryPrimitives.ReadUInt64BigEndian(span)
        };
    }

    /// <summary>Rejects counts that cannot fit the remaining input before allocating storage.</summary>
    private static int ValidateCollectionLength(byte[] data, int index, ulong count, int bytesPerEntry)
    {
        if (count > int.MaxValue || count > (ulong)(data.Length - index) / (ulong)bytesPerEntry)
            throw new FormatException("CBOR collection length exceeds input size");
        return (int)count;
    }

    private static byte[] ReadBytes(byte[] data, ref int index, ulong length)
    {
        if (length > (ulong)(data.Length - index))
            throw new FormatException("CBOR byte string exceeds input length");
        var result = data.AsSpan(index, (int)length).ToArray();
        index += (int)length;
        return result;
    }

    private static void WriteHead(Stream stream, int major, ulong argument)
    {
        if (argument < 24)
        {
            stream.WriteByte((byte)((major << 5) | (int)argument));
        }
        else if (argument <= byte.MaxValue)
        {
            stream.WriteByte((byte)((major << 5) | 24));
            stream.WriteByte((byte)argument);
        }
        else if (argument <= ushort.MaxValue)
        {
            stream.WriteByte((byte)((major << 5) | 25));
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)argument);
            stream.Write(buffer);
        }
        else if (argument <= uint.MaxValue)
        {
            stream.WriteByte((byte)((major << 5) | 26));
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)argument);
            stream.Write(buffer);
        }
        else
        {
            stream.WriteByte((byte)((major << 5) | 27));
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(buffer, argument);
            stream.Write(buffer);
        }
    }

    public static bool TryGetInt(Dictionary<object, object?> map, long key, out long value)
    {
        if (map.TryGetValue(key, out var raw) && raw is long number)
        {
            value = number;
            return true;
        }
        value = 0;
        return false;
    }

    public static bool TryGetInt(Dictionary<object, object?> map, string key, out long value)
    {
        if (map.TryGetValue(key, out var raw) && raw is long number)
        {
            value = number;
            return true;
        }
        value = 0;
        return false;
    }

    public static bool TryGetBytes(Dictionary<object, object?> map, long key, out byte[] value)
    {
        if (map.TryGetValue(key, out var raw) && raw is byte[] bytes)
        {
            value = bytes;
            return true;
        }
        value = Array.Empty<byte>();
        return false;
    }

    public static bool TryGetString(Dictionary<object, object?> map, string key, out string value)
    {
        if (map.TryGetValue(key, out var raw) && raw is string text)
        {
            value = text;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public static Dictionary<object, object?>? AsMap(object? value) => value as Dictionary<object, object?>;

    public static List<object?>? AsList(object? value) => value as List<object?>;

    public static byte[] EncodeEncrypt0Aad(byte[] protectedHeader) =>
        Encode(new object?[] { "Encrypt0", protectedHeader, Array.Empty<byte>() });
}
