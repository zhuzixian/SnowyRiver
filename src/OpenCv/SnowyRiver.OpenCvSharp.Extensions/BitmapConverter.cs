using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SnowyRiver.OpenCvSharp.Extensions;
public static class BitmapConverter
{
    public static Mat ToMat(this Bitmap src)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new NotSupportedException("Non-Windows OS are not supported");
        if (src is null)
            throw new ArgumentNullException(nameof(src));

        if (src.PixelFormat == PixelFormat.Format48bppRgb)
        {
            var w = src.Width;
            var h = src.Height;
            var dst = new Mat(h, w, MatType.CV_16UC3);
            try
            {
                ToMat(src, dst);
                return dst;
            }
            catch
            {
                dst.Dispose();
                throw;
            }
        }

        return global::OpenCvSharp.Extensions.BitmapConverter.ToMat(src);
    }

#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    public static unsafe void ToMat(this Bitmap src, Mat dst)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new NotSupportedException("Non-Windows OS are not supported");
        if (src is null)
            throw new ArgumentNullException(nameof(src));
        if (dst is null)
            throw new ArgumentNullException(nameof(dst));
        if (dst.IsDisposed)
            throw new ArgumentException("The specified dst is disposed.", nameof(dst));
        if (dst.Dims != 2)
            throw new NotSupportedException("Mat dims != 2");
        if (src.Width != dst.Width || src.Height != dst.Height)
            throw new ArgumentException("src.Size != dst.Size");

        if (src.PixelFormat == PixelFormat.Format48bppRgb)
        {
            if (dst.Type() != MatType.CV_16UC3 && dst.Type() != MatType.CV_16SC3)
                throw new ArgumentException("A 48-bit RGB bitmap requires a 16-bit, three-channel Mat.", nameof(dst));

            var rect = new Rectangle(0, 0, src.Width, src.Height);
            var data = src.LockBits(rect, ImageLockMode.ReadOnly, src.PixelFormat);
            try
            {
                CopyRows(data.Scan0, data.Stride, dst.Data, dst.Step(), src.Width * 6L, src.Height);
            }
            finally
            {
                src.UnlockBits(data);
            }
        }
        else
        {
            global::OpenCvSharp.Extensions.BitmapConverter.ToMat(src, dst);
        }
    }

#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    public static Bitmap ToBitmap(this Mat src)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new NotSupportedException("Non-Windows OS are not supported");
        if (src is null)
            throw new ArgumentNullException(nameof(src));

        if (src.Type() == MatType.CV_16UC3)
        {
            return ToBitmap(src, PixelFormat.Format48bppRgb);
        }

        return global::OpenCvSharp.Extensions.BitmapConverter.ToBitmap(src);
    }

    /// <summary>
    /// Converts Mat to System.Drawing.Bitmap
    /// </summary>
    /// <param name="src">Mat</param>
    /// <param name="pf">Pixel Depth</param>
    /// <returns></returns>
#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    public static Bitmap ToBitmap(this Mat src, PixelFormat pf)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new NotSupportedException("Non-Windows OS are not supported");
        if (src is null)
            throw new ArgumentNullException(nameof(src));
        src.ThrowIfDisposed();

        var bitmap = new Bitmap(src.Width, src.Height, pf);
        try
        {
            ToBitmap(src, bitmap);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Converts Mat to System.Drawing.Bitmap
    /// </summary>
    /// <param name="src">Mat</param>
    /// <param name="dst">Mat</param>
    /// <remarks>Author: shimat, Gummo (ROI support)</remarks>
#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    public static unsafe void ToBitmap(this Mat src, Bitmap dst)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new NotSupportedException("Non-Windows OS are not supported");
        if (src is null)
            throw new ArgumentNullException(nameof(src));
        if (dst is null)
            throw new ArgumentNullException(nameof(dst));
        if (src.IsDisposed)
            throw new ArgumentException("The image is disposed.", nameof(src));
        if (src.Width != dst.Width || src.Height != dst.Height)
            throw new ArgumentException("The bitmap dimensions must match the Mat.", nameof(dst));

        if (src.Type() == MatType.CV_16UC3)
        {
            if (dst.PixelFormat != PixelFormat.Format48bppRgb)
                throw new ArgumentException("A CV_16UC3 Mat requires a 48-bit RGB bitmap.", nameof(dst));

            var rect = new Rectangle(0, 0, src.Width, src.Height);
            var data = dst.LockBits(rect, ImageLockMode.WriteOnly, dst.PixelFormat);
            try
            {
                CopyRows(src.Data, src.Step(), data.Scan0, data.Stride, src.Width * 6L, src.Height);
            }
            finally
            {
                dst.UnlockBits(data);
            }
        }
        else
        {
            global::OpenCvSharp.Extensions.BitmapConverter.ToBitmap(src, dst);
        }
    }

    private static unsafe void CopyRows(IntPtr source, long sourceStride, IntPtr destination,
        long destinationStride, long rowBytes, int height)
    {
        if (source == IntPtr.Zero || destination == IntPtr.Zero ||
            Math.Abs(sourceStride) < rowBytes || Math.Abs(destinationStride) < rowBytes)
            throw new ArgumentException("The image buffers cannot hold a full pixel row.");

        var sourceRow = (byte*)source;
        var destinationRow = (byte*)destination;
        for (var row = 0; row < height; row++)
        {
            Buffer.MemoryCopy(sourceRow, destinationRow, rowBytes, rowBytes);
            sourceRow += sourceStride;
            destinationRow += destinationStride;
        }
    }
}
