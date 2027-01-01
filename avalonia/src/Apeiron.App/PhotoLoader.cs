using Apeiron.Core;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Apeiron.App;

/// <summary>画面に出せる画像と、正立させるための回転の角度。</summary>
internal sealed record DecodedPhoto(Bitmap Bitmap, double Degrees) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

/// <summary>JPEG を画像にし、向きの情報から回転の角度を求める。どのスレッドから呼んでもよい。</summary>
internal static class PhotoLoader
{
    /// <param name="width">縮小して読むときの幅（回転する前）。null ならそのままの大きさ。</param>
    public static DecodedPhoto Decode(PhotoJpeg jpeg, int? width = null)
    {
        using var codec = SKCodec.Create(new MemoryStream(jpeg.Data))
                          ?? throw new InvalidDataException("画像として読み取れません");
        // カメラの JPEG で使われる 4 方向だけを扱う（左右反転は対象外）
        var degrees = (jpeg.Orientation ?? (int)codec.EncodedOrigin) switch
        {
            6 => 90,
            3 => 180,
            8 => 270,
            _ => 0,
        };
        var stream = new MemoryStream(jpeg.Data);
        return new DecodedPhoto(width is { } w ? Bitmap.DecodeToWidth(stream, w) : new Bitmap(stream), degrees);
    }

    public static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException;
}
