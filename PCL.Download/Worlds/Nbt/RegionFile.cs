using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace PCL.Download.Worlds.Nbt;

/// <summary>
/// Anvil 区域文件（<c>r.x.z.mca</c>）读写。只做「整文件重写」：读取时保留每个区块的原始压缩负载，
/// 保存时按扇区重新排布，未修改的区块不再解压重压，避免放大文件与改变字节。
/// </summary>
public sealed class RegionFile : IDisposable
{
    public const int SectorSize = 4096;
    private const int ChunkCount = 32 * 32;
    private const int HeaderSize = SectorSize * 2;
    private const byte CompressionGzip = 1;
    private const byte CompressionZlib = 2;
    private const byte CompressionNone = 3;
    private const byte CompressionLz4 = 4;

    private readonly string _path;
    private readonly string _directory;
    private readonly int[] _offsets = new int[ChunkCount];
    private readonly byte[] _sectorCounts = new byte[ChunkCount];
    private readonly int[] _timestamps = new int[ChunkCount];
    private readonly Dictionary<int, byte[]> _payloads = [];
    private readonly HashSet<int> _dirty = [];
    private bool _disposed;

    private RegionFile(string path)
    {
        _path = path;
        _directory = Path.GetDirectoryName(path) ?? ".";
    }

    public static RegionFile Open(string path)
    {
        var region = new RegionFile(path);
        region.Load();
        return region;
    }

    private void Load()
    {
        using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        // 空文件是合法的：MC 会为尚未写入任何区块的区域（常见于 entities / poi）留下 0 字节文件。
        // 把它当成「没有任何区块」处理，而不是当成损坏，否则每个存档都会刷出一堆假警告。
        if (stream.Length == 0) return;
        if (stream.Length < HeaderSize) throw new InvalidDataException($"区域文件过短：{_path}");

        var header = new byte[HeaderSize];
        stream.ReadExactly(header);

        for (var i = 0; i < ChunkCount; i++)
        {
            var entry = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(i * 4, 4));
            _offsets[i] = entry >> 8;
            _sectorCounts[i] = (byte)(entry & 0xFF);
            _timestamps[i] = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(SectorSize + i * 4, 4));
        }

        for (var i = 0; i < ChunkCount; i++)
        {
            if (_offsets[i] == 0 || _sectorCounts[i] == 0) continue;

            stream.Seek((long)_offsets[i] * SectorSize, SeekOrigin.Begin);
            var lengthBuffer = new byte[4];
            stream.ReadExactly(lengthBuffer);
            var length = BinaryPrimitives.ReadInt32BigEndian(lengthBuffer);
            if (length <= 0) continue;

            var type = (byte)stream.ReadByte();

            // 1.20.2+ 外部区块：header 指向的扇区里只有一个长度=1 的占位，真正数据在 c.x.z.mcc
            if (length == 1 && type == CompressionZlib)
            {
                var mcc = Path.Combine(_directory, $"c.{i % 32}.{i / 32}.mcc");
                if (File.Exists(mcc))
                {
                    var data = File.ReadAllBytes(mcc);
                    var payload = new byte[data.Length + 1];
                    payload[0] = CompressionZlib;
                    data.CopyTo(payload, 1);
                    _payloads[i] = payload;
                }
                continue;
            }

            var buffer = new byte[length - 1];
            stream.ReadExactly(buffer);
            var raw = new byte[length];
            raw[0] = type;
            buffer.CopyTo(raw, 1);
            _payloads[i] = raw;
        }
    }

    private static int Index(int x, int z) => (x & 31) + ((z & 31) << 5);

    public bool HasChunk(int x, int z) => _payloads.ContainsKey(Index(x, z));

    public IEnumerable<(int X, int Z)> EnumerateChunks()
    {
        for (var i = 0; i < ChunkCount; i++)
        {
            if (!_payloads.ContainsKey(i)) continue;
            yield return (i % 32, i / 32);
        }
    }

    /// <summary>读取并解析区块；解压失败或格式不支持（LZ4）时返回 null。</summary>
    public NbtCompound? ReadChunk(int x, int z)
    {
        var index = Index(x, z);
        if (!_payloads.TryGetValue(index, out var payload) || payload.Length <= 1) return null;
        try
        {
            return payload[0] switch
            {
                CompressionNone => ParseRaw(payload.AsSpan(1)),
                CompressionZlib => NbtIO.ReadZlib(payload.AsSpan(1)),
                CompressionGzip => ParseGzip(payload.AsSpan(1)),
                CompressionLz4 => null,
                _ => null
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static NbtCompound ParseRaw(ReadOnlySpan<byte> data)
    {
        using var stream = new MemoryStream(data.ToArray(), writable: false);
        return NbtIO.Read(stream);
    }

    private static NbtCompound ParseGzip(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray(), writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        return NbtIO.Read(gzip);
    }

    /// <summary>标记区块为待写（zlib 压缩）。保存时统一重写整个区域文件。</summary>
    public void SetChunk(int x, int z, NbtCompound chunk)
    {
        var index = Index(x, z);
        var compressed = NbtIO.WriteZlib(chunk);
        var payload = new byte[compressed.Length + 1];
        payload[0] = CompressionZlib;
        compressed.CopyTo(payload, 1);
        _payloads[index] = payload;
        _dirty.Add(index);
    }

    public void Save()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_dirty.Count == 0) return;

        var temp = _path + ".tmp";
        var offsets = new int[ChunkCount];
        var counts = new byte[ChunkCount];
        var nextSector = 2;

        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(new byte[HeaderSize]);
            Span<byte> lengthBuffer = stackalloc byte[4];

            for (var i = 0; i < ChunkCount; i++)
            {
                if (!_payloads.TryGetValue(i, out var payload) || payload.Length <= 1) continue;

                var total = 4 + payload.Length;
                var sectors = (total + SectorSize - 1) / SectorSize;
                if (sectors > 255)
                    throw new InvalidDataException($"区块 {i % 32},{i / 32} 压缩后超过 1MB，无法写入区域文件");

                offsets[i] = nextSector;
                counts[i] = (byte)sectors;

                BinaryPrimitives.WriteInt32BigEndian(lengthBuffer, payload.Length);
                stream.Write(lengthBuffer);
                stream.Write(payload);
                var padding = sectors * SectorSize - total;
                if (padding > 0) stream.Write(new byte[padding]);

                nextSector += sectors;
            }

            var header = new byte[HeaderSize];
            for (var i = 0; i < ChunkCount; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(i * 4, 4), (offsets[i] << 8) | counts[i]);
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(SectorSize + i * 4, 4), _timestamps[i]);
            }
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(header);
        }

        File.Move(temp, _path, overwrite: true);

        // 已内联的区块不再需要外部 mcc，删掉避免游戏读到旧数据
        foreach (var index in _dirty)
        {
            var mcc = Path.Combine(_directory, $"c.{index % 32}.{index / 32}.mcc");
            if (File.Exists(mcc)) File.Delete(mcc);
        }
        _dirty.Clear();
        for (var i = 0; i < ChunkCount; i++)
        {
            if (!_payloads.ContainsKey(i)) continue;
            _offsets[i] = offsets[i];
            _sectorCounts[i] = counts[i];
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _payloads.Clear();
    }
}
