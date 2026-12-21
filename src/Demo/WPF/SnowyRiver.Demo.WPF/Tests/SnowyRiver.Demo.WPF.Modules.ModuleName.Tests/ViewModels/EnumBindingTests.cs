#nullable enable

using System.Collections.Generic;
using SnowyRiver.WPF.MarkupExtension;
using Xunit;

namespace SnowyRiver.Demo.WPF.ViewModels;

public sealed class EnumBindingTests
{
    [Fact]
    public void ChangingOnePublicEnumArrayDoesNotChangeTheNextBinding()
    {
        var first = Assert.IsType<object?[]>(new EnumValuesExtension(typeof(State)).ProvideValue(null!));
        first[0] = null;

        var next = Assert.IsType<object?[]>(new EnumValuesExtension(typeof(State)).ProvideValue(null!));
        var described = Assert.IsAssignableFrom<IReadOnlyList<EnumerationMember>>(
            new EnumerationDescriptionExtension(typeof(State)).ProvideValue(null!));
        Assert.Equal(State.Idle, next[0]);
        Assert.Equal(State.Idle, described[0].Value);
    }

    private enum State { Idle, Running }
}
