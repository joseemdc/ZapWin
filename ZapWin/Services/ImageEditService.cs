using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ZapWin.Services;

public static class ImageEditService
{
    public static BitmapRotation StepsToBitmapRotation(int clockwiseQuarterTurns)
    {
        int norm = ((clockwiseQuarterTurns % 4) + 4) % 4;
        return norm switch
        {
            1 => BitmapRotation.Clockwise90Degrees,
            2 => BitmapRotation.Clockwise180Degrees,
            3 => BitmapRotation.Clockwise270Degrees,
            _ => BitmapRotation.None
        };
    }

    public static async Task<(SoftwareBitmap Bitmap, int Width, int Height)> DecodeRotatedBitmapAsync(
        string sourcePath,
        int clockwiseQuarterTurns)
    {
        await using var fs = File.OpenRead(sourcePath);
        using var ras = fs.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(ras);

        int norm = ((clockwiseQuarterTurns % 4) + 4) % 4;
        uint rotW = norm % 2 == 1 ? decoder.OrientedPixelHeight : decoder.OrientedPixelWidth;
        uint rotH = norm % 2 == 1 ? decoder.OrientedPixelWidth : decoder.OrientedPixelHeight;

        var transform = new BitmapTransform
        {
            Rotation = StepsToBitmapRotation(norm)
        };

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);

        var pixels = pixelData.DetachPixelData();
        var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, (int)rotW, (int)rotH, BitmapAlphaMode.Premultiplied);
        sb.CopyFromBuffer(pixels.AsBuffer());
        return (sb, (int)rotW, (int)rotH);
    }

    public static async Task<(string OutputPath, long FileSizeBytes)> RenderRotatedAndCroppedAsync(
        string sourcePath,
        int clockwiseQuarterTurns,
        double normX,
        double normY,
        double normW,
        double normH)
    {
        await using var fs = File.OpenRead(sourcePath);
        using var ras = fs.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(ras);

        int norm = ((clockwiseQuarterTurns % 4) + 4) % 4;
        int fullW = (int)(norm % 2 == 1 ? decoder.OrientedPixelHeight : decoder.OrientedPixelWidth);
        int fullH = (int)(norm % 2 == 1 ? decoder.OrientedPixelWidth : decoder.OrientedPixelHeight);

        var transform = new BitmapTransform
        {
            Rotation = StepsToBitmapRotation(norm)
        };

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);

        var srcPixels = pixelData.DetachPixelData();

        normX = Math.Clamp(normX, 0.0, 0.98);
        normY = Math.Clamp(normY, 0.0, 0.98);
        normW = Math.Clamp(normW, 0.02, 1.0 - normX);
        normH = Math.Clamp(normH, 0.02, 1.0 - normY);

        int cropX = Math.Clamp((int)Math.Round(normX * fullW), 0, Math.Max(0, fullW - 1));
        int cropY = Math.Clamp((int)Math.Round(normY * fullH), 0, Math.Max(0, fullH - 1));
        int cropW = Math.Clamp((int)Math.Round(normW * fullW), 1, fullW - cropX);
        int cropH = Math.Clamp((int)Math.Round(normH * fullH), 1, fullH - cropY);

        byte[] outPixels;
        if (cropX == 0 && cropY == 0 && cropW == fullW && cropH == fullH)
        {
            outPixels = srcPixels;
        }
        else
        {
            outPixels = new byte[cropW * cropH * 4];
            int srcStride = fullW * 4;
            int dstStride = cropW * 4;
            int srcByteOffsetX = cropX * 4;
            for (int row = 0; row < cropH; row++)
            {
                System.Buffer.BlockCopy(
                    srcPixels,
                    (cropY + row) * srcStride + srcByteOffsetX,
                    outPixels,
                    row * dstStride,
                    dstStride);
            }
        }

        bool isPng = sourcePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        var outDir = Path.Combine(Path.GetTempPath(), "ZapWinEdited");
        Directory.CreateDirectory(outDir);
        var ext = isPng ? ".png" : ".jpg";
        var outPath = Path.Combine(outDir, $"img_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}");

        await using (var outFs = File.Create(outPath))
        {
            using IRandomAccessStream outRas = outFs.AsRandomAccessStream();
            var encoderId = isPng ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId;
            BitmapEncoder encoder;
            if (!isPng)
            {
                var props = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(0.92f, Windows.Foundation.PropertyType.Single) }
                };
                encoder = await BitmapEncoder.CreateAsync(encoderId, outRas, props);
            }
            else
            {
                encoder = await BitmapEncoder.CreateAsync(encoderId, outRas);
            }

            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                (uint)cropW,
                (uint)cropH,
                96.0,
                96.0,
                outPixels);
            await encoder.FlushAsync();
        }

        var fi = new FileInfo(outPath);
        return (outPath, fi.Exists ? fi.Length : 0L);
    }
}
