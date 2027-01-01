using System.Buffers.Binary;

namespace Apeiron.Probe;

/// <summary>
/// 架空の画像を入れた、ARW と同じ並びのファイルを作る。実物と同じく、最初の目次に大きい画像、次の目次に
/// 小さい画像を置く。現像用のデータは入れないので、実際の RAW の代わりにはならない。
/// </summary>
public static class FakeArw
{
    public static byte[] Build(byte[] large, int orientation, byte[]? small = null, bool inSubDirectory = false)
    {
        small ??= [0xFF, 0xD8, 0xFF, 0xD9];
        const int first = 8, second = 100, sub = 200, images = 300;
        var data = new byte[images + large.Length + small.Length];
        "II*\0"u8.CopyTo(data);
        U32(data, 4, first);
        (ushort, ushort, int)[] jpeg = [(0x0201, 4, images), (0x0202, 4, large.Length)];
        Directory(data, first, second, [(0x0112, 3, orientation), .. inSubDirectory ? [(0x014A, 4, sub)] : jpeg]);
        Directory(data, second, 0, [(0x0201, 4, images + large.Length), (0x0202, 4, small.Length)]);
        if (inSubDirectory) Directory(data, sub, 0, jpeg);
        large.CopyTo(data, images);
        small.CopyTo(data, images + large.Length);
        return data;
    }

    private static void Directory(byte[] data, int at, int next, (ushort Tag, ushort Type, int Value)[] entries)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), (ushort)entries.Length);
        at += 2;
        foreach (var (tag, type, value) in entries)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at + 2), type);
            U32(data, at + 4, 1);
            U32(data, at + 8, value);
            at += 12;
        }
        U32(data, at, next);
    }

    private static void U32(byte[] data, int at, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), value);
}
