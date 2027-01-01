using System.Buffers.Binary;

namespace Apeiron.Core;

/// <summary>取り出した JPEG のバイト列（加工なし）と、RAW に書かれた向き（TIFF の Orientation）。</summary>
public sealed record EmbeddedJpeg(byte[] Data, int Orientation);

/// <summary>
/// ソニーの RAW（.arw）から、1616×1080 の埋め込み JPEG を取り出す。ARW は TIFF と同じ目次（IFD）を
/// 持つので、目次と JPEG の部分だけを読む。RAW の現像はせず、ファイルには書き込まない。
/// </summary>
public static class ArwPreview
{
    public const int Width = 1616, Height = 1080;

    private const int MaxDirectories = 16;
    private const int MaxJpegBytes = 32 * 1024 * 1024;
    private const ushort OrientationTag = 0x0112, SubDirectories = 0x014A, JpegStart = 0x0201, JpegLength = 0x0202;

    /// <exception cref="InvalidDataException">ARW として読めないか、決めた大きさの画像がない。</exception>
    public static EmbeddedJpeg Extract(Stream file)
    {
        var header = Read(file, 0, 8);
        var little = header[0] == 'I' && header[1] == 'I';
        if (!little && !(header[0] == 'M' && header[1] == 'M') || U16(header, 2, little) != 42)
            throw new InvalidDataException("RAW として読み取れません");

        var orientation = 1;
        var pending = new Queue<uint>([U32(header, 4, little)]);
        var seen = new HashSet<uint> { 0 };
        while (pending.TryDequeue(out var offset) && seen.Count <= MaxDirectories)
        {
            if (!seen.Add(offset)) continue;
            var first = seen.Count == 2;
            var count = U16(Read(file, offset, 2), 0, little);
            var body = Read(file, offset + 2L, count * 12 + 4);
            uint start = 0, length = 0;
            for (var at = 0; at < count * 12; at += 12)
            {
                var (type, values) = (U16(body, at + 2, little), U32(body, at + 4, little));
                var value = type == 3 ? U16(body, at + 8, little) : U32(body, at + 8, little);
                switch (U16(body, at, little))
                {
                    case OrientationTag when first: orientation = (int)value; break;
                    case JpegStart: start = value; break;
                    case JpegLength: length = value; break;
                    case SubDirectories when values == 1: pending.Enqueue(value); break;
                    case SubDirectories when values is > 1 and <= MaxDirectories:
                        var list = Read(file, value, (int)values * 4);
                        for (var i = 0; i < list.Length; i += 4) pending.Enqueue(U32(list, i, little));
                        break;
                }
            }
            pending.Enqueue(U32(body, count * 12, little)); // 次の目次。なければ 0
            if (start == 0 || length is 0 or > MaxJpegBytes) continue;
            var jpeg = Read(file, start, (int)length);
            if (SizeOf(jpeg) == (Width, Height)) return new EmbeddedJpeg(jpeg, orientation);
        }
        // 別の大きさの画像では代用しない
        throw new InvalidDataException($"{Width}×{Height} の埋め込み画像がありません");
    }

    /// <summary>JPEG の大きさ。JPEG として読めなければ null。</summary>
    internal static (int Width, int Height)? SizeOf(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return null;
        for (var at = 2; at + 9 <= jpeg.Length;)
        {
            if (jpeg[at] != 0xFF) return null;
            var marker = jpeg[at + 1];
            if (marker == 0xFF) { at++; continue; } // 詰め物
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return (BinaryPrimitives.ReadUInt16BigEndian(jpeg[(at + 7)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(at + 5)..]));
            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg[(at + 2)..]);
        }
        return null;
    }

    private static byte[] Read(Stream file, long offset, int length)
    {
        if (offset + length > file.Length) throw new InvalidDataException("RAW が途中で切れています");
        var data = new byte[length];
        file.Position = offset;
        file.ReadExactly(data);
        return data;
    }

    private static ushort U16(byte[] data, int at, bool little) => little
        ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at))
        : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));

    private static uint U32(byte[] data, int at, bool little) => little
        ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at))
        : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
}
