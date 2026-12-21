using OpenCvSharp;
using SkiaSharp;

namespace SnowyRiver.OpenCvSharp.SkiaSharp;

public static class MatExtensions
{
    public static unsafe SKBitmap ToSkBitmap(this Mat mat)
    {
        ArgumentNullException.ThrowIfNull(mat);
        if (mat.Empty())
            throw new ArgumentException("Mat is empty", nameof(mat));
        if (mat.Dims != 2)
            throw new ArgumentException("Mat must be a two-dimensional image.", nameof(mat));

        var type = mat.Type();
        var colorType = type == MatType.CV_8UC1 ? SKColorType.Gray8
            : type == MatType.CV_8UC3 ? SKColorType.Rgb888x
            : type == MatType.CV_8UC4 ? SKColorType.Bgra8888
            : throw new NotSupportedException($"Unsupported Mat type: {type}. Expected CV_8UC1, CV_8UC3 or CV_8UC4.");
        var alphaType = colorType == SKColorType.Bgra8888 ? SKAlphaType.Unpremul : SKAlphaType.Opaque;
        using var convertedMat = type == MatType.CV_8UC3 ? mat.CvtColor(ColorConversionCodes.BGR2RGBA) : null;
        var source = convertedMat ?? mat;
        var width = source.Width;
        var height = source.Height;
        var rowBytes = checked((int)(width * (long)source.ElemSize()));

        var bitmap = new SKBitmap(width, height, colorType, alphaType);
        try
        {
            var pixels = bitmap.GetPixelSpan();
            var destinationStride = bitmap.RowBytes;
            if (source.Step() < rowBytes || destinationStride < rowBytes || pixels.IsEmpty)
                throw new InvalidOperationException("The image buffers cannot hold a full pixel row.");

            for (var row = 0; row < height; row++)
            {
                var sourceRow = new ReadOnlySpan<byte>(source.Ptr(row).ToPointer(), rowBytes);
                sourceRow.CopyTo(pixels.Slice(checked(row * destinationStride), rowBytes));
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }
}
