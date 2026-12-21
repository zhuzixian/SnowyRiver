using SnowyRiver.Demo.WPF.ViewModels;
using Xunit;

namespace SnowyRiver.Demo.WPF.Modules.ModuleName.Tests.ViewModels;

public class MainWindowViewModelFixture
{
    [Fact]
    public void TitleHasDefaultValue()
    {
        var viewModel = new MainWindowViewModel();

        Assert.Equal("Prism Application", viewModel.Title);
    }

    [Fact]
    public void SettingTitleRaisesPropertyChanged()
    {
        var viewModel = new MainWindowViewModel();

        Assert.PropertyChanged(viewModel, nameof(viewModel.Title), () => viewModel.Title = "Changed");
    }
}
