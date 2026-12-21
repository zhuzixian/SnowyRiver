using System.Diagnostics;
using OpenCvSharp;

namespace SnowyRiver.OpenCvSharp.Extensions.Tests;

public sealed class MatConverterTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(128, 32896)]
    [InlineData(255, 65535)]
    public void EightBitGrayRoundTripsThroughTheFullSixteenBitRange(int value, int expected)
    {
        using var source = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(value));
        using var expanded = MatConverter.ConvertTo(source, MatType.CV_16UC1);
        using var narrowed = MatConverter.ConvertTo(expanded, MatType.CV_8UC1);

        Assert.Equal(MatType.CV_16UC1, expanded.Type());
        Assert.Equal((ushort)expected, expanded.At<ushort>(0, 0));
        Assert.Equal((byte)value, narrowed.At<byte>(0, 0));
    }

    [Fact]
    public void GrayToBgraChangesBothDepthAndChannelCount()
    {
        using var source = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(128));
        using var converted = MatConverter.ConvertTo(source, MatType.CV_16UC4);

        Assert.Equal(MatType.CV_16UC4, converted.Type());
        var pixel = converted.At<Vec4w>(0, 0);
        Assert.Equal(new Vec4w(32896, 32896, 32896, ushort.MaxValue), pixel);
        Assert.Equal(MatType.CV_8UC1, source.Type());
    }

    [Fact]
    public void BgraToBgrKeepsTheColorChannelsInOrder()
    {
        using var source = new Mat(1, 1, MatType.CV_8UC4, new Scalar(3, 37, 101, 222));
        using var result = MatConverter.ConvertTo(source, MatType.CV_8UC3);

        Assert.Equal(MatType.CV_8UC3, result.Type());
        Assert.Equal(new Vec3b(3, 37, 101), result.At<Vec3b>(0, 0));
    }

    [Fact]
    public void FloatGrayToBgraUsesAnOpaqueAlpha()
    {
        using var source = new Mat(1, 1, MatType.CV_32FC1, Scalar.All(0.5));
        using var result = MatConverter.ConvertTo(source, MatType.CV_32FC4);

        Assert.Equal(MatType.CV_32FC4, result.Type());
        Assert.Equal(new Vec4f(0.5f, 0.5f, 0.5f, 1f), result.At<Vec4f>(0, 0));
    }

    [Fact]
    public void DisablingRangeScalingKeepsTheSampleValue()
    {
        using var source = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(128));
        using var result = MatConverter.ConvertTo(source, MatType.CV_16UC1, scaleToFullRange: false);

        Assert.Equal((ushort)128, result.At<ushort>(0, 0));
    }

    [Fact]
    public void UnsupportedChannelCountFailsWithoutChangingTheSource()
    {
        using var source = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(42));

        Assert.Throws<NotSupportedException>(() =>
        {
            using var result = MatConverter.ConvertTo(source, MatType.CV_8UC2);
        });
        Assert.Equal(MatType.CV_8UC1, source.Type());
        Assert.Equal((byte)42, source.At<byte>(0, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyMatrixKeepsItsShapeAndUsesTheRequestedType(bool changeType)
    {
        using var source = new Mat(0, 5, MatType.CV_8UC1);
        var targetType = changeType ? MatType.CV_16UC3 : MatType.CV_8UC1;
        using var result = MatConverter.ConvertTo(source, targetType);

        Assert.True(result.Empty());
        Assert.Equal(0, result.Rows);
        Assert.Equal(5, result.Cols);
        Assert.Equal(targetType, result.Type());
    }

    [Fact]
    public void SameTypeReturnsAnIndependentMatrix()
    {
        using var source = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(25));
        using var result = MatConverter.ConvertTo(source, MatType.CV_8UC1);
        result.Set(0, 0, (byte)51);

        Assert.Equal((byte)25, source.At<byte>(0, 0));
        Assert.Equal((byte)51, result.At<byte>(0, 0));

        using var process = Process.GetCurrentProcess();
        var nativeModule = Assert.Single(process.Modules.Cast<ProcessModule>(),
            module => string.Equals(module.ModuleName, "OpenCvSharpExtern.dll", StringComparison.OrdinalIgnoreCase));
        var testDirectory = Path.GetDirectoryName(typeof(MatConverterTests).Assembly.Location)!;
        Assert.StartsWith(testDirectory + Path.DirectorySeparatorChar, nativeModule.FileName, StringComparison.OrdinalIgnoreCase);
    }
}
