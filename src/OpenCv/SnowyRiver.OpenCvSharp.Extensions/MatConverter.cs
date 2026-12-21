using OpenCvSharp;

namespace SnowyRiver.OpenCvSharp.Extensions;

public static class MatConverter
{
    /// <summary>Converts an image, mapping the full range when switching between 8-bit and 16-bit unsigned pixels.</summary>
    public static Mat ConvertTo(this Mat sourceImage, MatType targetType)
        => ConvertTo(sourceImage, targetType, scaleToFullRange: true);

    /// <summary>Converts the depth and channel count of an image and returns an independent Mat.</summary>
    /// <param name="sourceImage">The source image.</param>
    /// <param name="targetType">The output type, including channel count.</param>
    /// <param name="scaleToFullRange">
    /// Maps the unsigned 8-bit and 16-bit ranges onto one another. When false, values are converted
    /// without scaling and are subject to the target type's rounding and saturation.
    /// </param>
    /// <remarks>Channel conversion supports grayscale, BGR and BGRA with an unsigned 8-bit, unsigned 16-bit or 32-bit floating-point output depth.</remarks>
    public static Mat ConvertTo(this Mat sourceImage, MatType targetType, bool scaleToFullRange)
    {
        ArgumentNullException.ThrowIfNull(sourceImage);

        var sourceType = sourceImage.Type();
        if (sourceType == targetType) return sourceImage.Clone();
        if (sourceImage.Empty())
            return sourceImage.Dims == 0
                ? new Mat(0, 0, targetType)
                : new Mat(Enumerable.Range(0, sourceImage.Dims).Select(sourceImage.Size), targetType);

        var scale = scaleToFullRange ? (sourceType.Depth, targetType.Depth) switch
        {
            (MatType.CV_8U, MatType.CV_16U) => ushort.MaxValue / (double)byte.MaxValue,
            (MatType.CV_16U, MatType.CV_8U) => byte.MaxValue / (double)ushort.MaxValue,
            _ => 1d
        } : 1d;

        var result = new Mat();
        try
        {
            if (sourceType.Channels == targetType.Channels)
            {
                sourceImage.ConvertTo(result, targetType, scale);
            }
            else
            {
                var conversion = GetChannelConversion(sourceType.Channels, targetType);
                using var convertedDepth = sourceType.Depth == targetType.Depth ? null : new Mat();
                if (convertedDepth is not null)
                    sourceImage.ConvertTo(convertedDepth, targetType.Depth, scale);

                Cv2.CvtColor(convertedDepth ?? sourceImage, result, conversion);
            }

            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static ColorConversionCodes GetChannelConversion(int sourceChannels, MatType targetType)
    {
        if (targetType.Depth is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_32F))
            throw new NotSupportedException("Changing the number of channels requires an 8U, 16U or 32F output depth.");

        return (sourceChannels, targetType.Channels) switch
        {
            (1, 3) => ColorConversionCodes.GRAY2BGR,
            (1, 4) => ColorConversionCodes.GRAY2BGRA,
            (3, 1) => ColorConversionCodes.BGR2GRAY,
            (3, 4) => ColorConversionCodes.BGR2BGRA,
            (4, 1) => ColorConversionCodes.BGRA2GRAY,
            (4, 3) => ColorConversionCodes.BGRA2BGR,
            _ => throw new NotSupportedException("Channel conversion supports grayscale, BGR and BGRA images.")
        };
    }
}
