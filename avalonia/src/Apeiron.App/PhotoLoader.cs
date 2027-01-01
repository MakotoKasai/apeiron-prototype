using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Apeiron.App;

/// <summary>写真を読み取り専用で開き、向きの情報から回転の角度を求める。</summary>
internal static class PhotoLoader
{
    public static (Bitmap Bitmap, double Degrees) Load(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var data = new MemoryStream();
        file.CopyTo(data);
        return Decode(data.ToArray());
    }

    public static (Bitmap Bitmap, double Degrees) Decode(byte[] data)
    {
        using var codec = SKCodec.Create(new MemoryStream(data))
                          ?? throw new InvalidDataException("画像として読み取れません");
        // カメラの JPEG で使われる 4 方向だけを扱う（左右反転は対象外）
        var degrees = codec.EncodedOrigin switch
        {
            SKEncodedOrigin.RightTop => 90,
            SKEncodedOrigin.BottomRight => 180,
            SKEncodedOrigin.LeftBottom => 270,
            _ => 0,
        };
        return (new Bitmap(new MemoryStream(data)), degrees);
    }

    public static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException;
}
