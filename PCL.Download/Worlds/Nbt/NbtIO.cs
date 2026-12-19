using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace PCL.Download.Worlds.Nbt;

/// <summary>NBT 二进制读写（大端）、gzip / zlib 包装。</summary>
public static class NbtIO
{
    public const byte TagEnd = 0;
    public const byte TagByte = 1;
    public const byte TagShort = 2;
    public const byte TagInt = 3;
    public const byte TagLong = 4;
    public const byte TagFloat = 5;
    public const byte TagDouble = 6;
    public const byte TagByteArray = 7;
    public const byte TagString = 8;
    public const byte TagList = 9;
    public const byte TagCompound = 10;
    public const byte TagIntArray = 11;
    public const byte TagLongArray = 12;

    public static NbtCompound Read(Stream stream)
    {
        var reader = new BigEndianReader(stream);
        var type = reader.ReadByte();
        if (type != TagCompound)
            throw new InvalidDataException($"NBT 根标签不是 TAG_Compound（实际 {type}）");
        reader.ReadString();
        return (NbtCompound)ReadPayload(reader, type);
    }

    public static void Write(Stream stream, NbtCompound root, string name = "")
    {
        var writer = new BigEndianWriter(stream);
        writer.WriteByte(TagCompound);
        writer.WriteString(name);
        WritePayload(writer, root);
    }

    public static NbtCompound ReadFile(string path, bool gzip)
    {
        using var file = File.OpenRead(path);
        if (!gzip) return Read(file);
        using var gzipStream = new GZipStream(file, CompressionMode.Decompress);
        return Read(gzipStream);
    }

    public static void WriteFile(string path, NbtCompound root, bool gzip)
    {
        using var file = File.Create(path);
        if (!gzip)
        {
            Write(file, root);
            return;
        }
        using var gzipStream = new GZipStream(file, CompressionLevel.Optimal);
        Write(gzipStream, root);
    }

    public static NbtCompound ReadZlib(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray(), writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        return Read(zlib);
    }

    public static byte[] WriteZlib(NbtCompound root)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            Write(zlib, root);
        return output.ToArray();
    }

    private static NbtTag ReadPayload(BigEndianReader reader, byte type) => type switch
    {
        TagByte => new NbtByte((sbyte)reader.ReadByte()),
        TagShort => new NbtShort(reader.ReadInt16()),
        TagInt => new NbtInt(reader.ReadInt32()),
        TagLong => new NbtLong(reader.ReadInt64()),
        TagFloat => new NbtFloat(BitConverter.Int32BitsToSingle(reader.ReadInt32())),
        TagDouble => new NbtDouble(BitConverter.Int64BitsToDouble(reader.ReadInt64())),
        TagByteArray => new NbtByteArray(reader.ReadBytes(reader.ReadInt32())),
        TagString => new NbtString(reader.ReadString()),
        TagIntArray => ReadIntArray(reader),
        TagLongArray => ReadLongArray(reader),
        TagList => ReadList(reader),
        TagCompound => ReadCompound(reader),
        _ => throw new InvalidDataException($"未知 NBT 标签类型 {type}")
    };

    private static NbtTag ReadIntArray(BigEndianReader reader)
    {
        var length = reader.ReadInt32();
        var values = new int[length];
        for (var i = 0; i < length; i++) values[i] = reader.ReadInt32();
        return new NbtIntArray(values);
    }

    private static NbtTag ReadLongArray(BigEndianReader reader)
    {
        var length = reader.ReadInt32();
        var values = new long[length];
        for (var i = 0; i < length; i++) values[i] = reader.ReadInt64();
        return new NbtLongArray(values);
    }

    private static NbtTag ReadList(BigEndianReader reader)
    {
        var elementType = reader.ReadByte();
        var length = reader.ReadInt32();
        var list = new NbtList(elementType);
        for (var i = 0; i < length; i++) list.Items.Add(ReadPayload(reader, elementType));
        return list;
    }

    private static NbtTag ReadCompound(BigEndianReader reader)
    {
        var compound = new NbtCompound();
        while (true)
        {
            var type = reader.ReadByte();
            if (type == TagEnd) return compound;
            var name = reader.ReadString();
            compound.Set(name, ReadPayload(reader, type));
        }
    }

    private static void WritePayload(BigEndianWriter writer, NbtTag tag)
    {
        switch (tag)
        {
            case NbtByte value: writer.WriteByte((byte)value.Value); break;
            case NbtShort value: writer.WriteInt16(value.Value); break;
            case NbtInt value: writer.WriteInt32(value.Value); break;
            case NbtLong value: writer.WriteInt64(value.Value); break;
            case NbtFloat value: writer.WriteInt32(BitConverter.SingleToInt32Bits(value.Value)); break;
            case NbtDouble value: writer.WriteInt64(BitConverter.DoubleToInt64Bits(value.Value)); break;
            case NbtByteArray value:
                writer.WriteInt32(value.Value.Length);
                writer.WriteBytes(value.Value);
                break;
            case NbtString value: writer.WriteString(value.Value); break;
            case NbtIntArray value:
                writer.WriteInt32(value.Value.Length);
                foreach (var item in value.Value) writer.WriteInt32(item);
                break;
            case NbtLongArray value:
                writer.WriteInt32(value.Value.Length);
                foreach (var item in value.Value) writer.WriteInt64(item);
                break;
            case NbtList value:
                writer.WriteByte(value.ElementType);
                writer.WriteInt32(value.Items.Count);
                foreach (var item in value.Items) WritePayload(writer, item);
                break;
            case NbtCompound value:
                foreach (var child in value.Children)
                {
                    writer.WriteByte(child.Value.TagId);
                    writer.WriteString(child.Key);
                    WritePayload(writer, child.Value);
                }
                writer.WriteByte(TagEnd);
                break;
            default:
                throw new InvalidDataException($"无法写入 NBT 标签 {tag.GetType().Name}");
        }
    }

    /// <summary>Java <c>DataOutputStream.writeUTF</c> 的 UTF-8 变体（modified UTF-8）。</summary>
    internal static class ModifiedUtf8
    {
        public static string Decode(ReadOnlySpan<byte> bytes)
        {
            var chars = new List<char>(bytes.Length);
            var index = 0;
            while (index < bytes.Length)
            {
                int b = bytes[index++];
                if (b < 0x80)
                {
                    chars.Add((char)b);
                }
                else if ((b & 0xE0) == 0xC0)
                {
                    if (index >= bytes.Length) break;
                    var b2 = bytes[index++];
                    chars.Add((char)(((b & 0x1F) << 6) | (b2 & 0x3F)));
                }
                else if ((b & 0xF0) == 0xE0)
                {
                    if (index + 1 >= bytes.Length) break;
                    var b2 = bytes[index++];
                    var b3 = bytes[index++];
                    chars.Add((char)(((b & 0x0F) << 12) | ((b2 & 0x3F) << 6) | (b3 & 0x3F)));
                }
                else
                {
                    // 非法起始字节：按 UTF-8 标准兜底
                    chars.Add('\uFFFD');
                }
            }
            return new string([.. chars]);
        }

        public static byte[] Encode(string text)
        {
            var bytes = new List<byte>(text.Length);
            foreach (var ch in text)
            {
                if (ch is >= '\u0001' and <= '\u007F')
                {
                    bytes.Add((byte)ch);
                }
                else if (ch <= '\u07FF')
                {
                    bytes.Add((byte)(0xC0 | (ch >> 6)));
                    bytes.Add((byte)(0x80 | (ch & 0x3F)));
                }
                else
                {
                    bytes.Add((byte)(0xE0 | (ch >> 12)));
                    bytes.Add((byte)(0x80 | ((ch >> 6) & 0x3F)));
                    bytes.Add((byte)(0x80 | (ch & 0x3F)));
                }
            }
            return [.. bytes];
        }
    }

    private sealed class BigEndianReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[8];

        public byte ReadByte()
        {
            var one = _buffer.AsSpan(0, 1);
            stream.ReadExactly(one);
            return one[0];
        }

        public short ReadInt16() => BinaryPrimitives.ReadInt16BigEndian(Read(2));
        public int ReadInt32() => BinaryPrimitives.ReadInt32BigEndian(Read(4));
        public long ReadInt64() => BinaryPrimitives.ReadInt64BigEndian(Read(8));

        public byte[] ReadBytes(int count)
        {
            if (count < 0) throw new InvalidDataException($"NBT 长度非法：{count}");
            var bytes = new byte[count];
            stream.ReadExactly(bytes);
            return bytes;
        }

        public string ReadString()
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(Read(2));
            var bytes = new byte[length];
            stream.ReadExactly(bytes);
            return ModifiedUtf8.Decode(bytes);
        }

        private ReadOnlySpan<byte> Read(int count)
        {
            if (count is < 0 or > 8) throw new InvalidDataException($"NBT 固定长度读取越界：{count}");
            var span = _buffer.AsSpan(0, count);
            stream.ReadExactly(span);
            return span;
        }
    }

    private sealed class BigEndianWriter(Stream stream)
    {
        public void WriteByte(byte value) => stream.WriteByte(value);
        public void WriteBytes(ReadOnlySpan<byte> bytes) => stream.Write(bytes);

        public void WriteInt16(short value)
        {
            Span<byte> span = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(span, value);
            stream.Write(span);
        }

        public void WriteInt32(int value)
        {
            Span<byte> span = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(span, value);
            stream.Write(span);
        }

        public void WriteInt64(long value)
        {
            Span<byte> span = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(span, value);
            stream.Write(span);
        }

        public void WriteString(string value)
        {
            var bytes = ModifiedUtf8.Encode(value);
            if (bytes.Length > ushort.MaxValue)
                throw new InvalidDataException($"NBT 字符串过长（{bytes.Length} 字节），无法写回");
            WriteInt16((short)bytes.Length);
            stream.Write(bytes);
        }
    }
}
