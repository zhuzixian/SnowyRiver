using System.Globalization;
using SnowyRiver.WPF.Controls.Injector.Converters;
using Xunit;

namespace SnowyRiver.Demo.WPF.ViewModels;

public sealed class InjectorPistonPositionTests
{
    [Theory]
    [InlineData(100, 20, 10, 20, 0, 0)]
    [InlineData(100, 20, 10, 20, 10, 0)]
    [InlineData(100, 20, 10, 20, 15, 40)]
    [InlineData(100, 20, 10, 20, 20, 80)]
    [InlineData(100, 20, 10, 20, 30, 80)]
    [InlineData(100, 20, 10, 10, 10, 0)]
    [InlineData(15, 20, 10, 20, 15, 0)]
    public void PistonPositionFollowsTheUsableTravel(double height, double piston, double minimum, double maximum,
        double value, double expected)
    {
        var converter = new InjectionPumpPistonPositionConverter();
        var actual = converter.Convert([height, piston, minimum, maximum, value], typeof(double), null!,
            CultureInfo.InvariantCulture);
        Assert.Equal(expected, Assert.IsType<double>(actual));
    }
}
