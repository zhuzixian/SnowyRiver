using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SnowyRiver.Accounts.Modules.Manager.Controls;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;
using SnowyRiver.WPF.MaterialDesignInPrism.Controls;

namespace SnowyRiver.Accounts.Tests;

public sealed class EditorControlTests
{
    [Fact]
    public Task FilteringKeepsTheCheckedItemsAndPublishesOneReset()
        => WpfTestThread.RunAsync(VerifyFiltering, TestContext.Current.CancellationToken);

    [Fact]
    public Task AutomaticFilteringKeepsTheExistingRowsWhenTheMatchesAreUnchanged()
        => WpfTestThread.RunAsync(() =>
        {
            var match = new EntityModel { Name = "Beta", IsSelected = true };
            var hidden = new EntityModel { Name = "Alpha" };
            var source = new ObservableCollection<EntityModel> { match, hidden };
            var input = new ListInput { ItemsSource = source, SearchText = "beta" };
            UpdateLayout(input);

            var items = Assert.IsType<ItemsControl>(input.FindName("FilteredItems"));
            var checkBox = GetCheckBox(items, match);
            var notifications = new List<NotifyCollectionChangedAction>();
            input.SearchResult.CollectionChanged += (_, args) => notifications.Add(args.Action);

            input.SearchText = "BETA";
            source.Add(new EntityModel { Name = "Gamma" });
            source.Remove(hidden);
            UpdateLayout(input);

            Assert.Empty(notifications);
            Assert.Same(match, Assert.Single(input.SearchResult));
            Assert.Same(checkBox, GetCheckBox(items, match));
            Assert.True(checkBox.IsChecked);

            input.RefreshSearchResult();
            Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(notifications));
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task FilteringPublishesReorderingAndReplacementRows()
        => WpfTestThread.RunAsync(() =>
        {
            var first = new EntityModel { Id = Guid.NewGuid(), Name = "Beta" };
            var second = new EntityModel { Id = Guid.NewGuid(), Name = "Beta 2" };
            var source = new ObservableCollection<EntityModel> { first, second };
            var input = new ListInput { ItemsSource = source, SearchText = "beta" };
            var notifications = new List<NotifyCollectionChangedAction>();
            input.SearchResult.CollectionChanged += (_, args) => notifications.Add(args.Action);

            source.Move(0, 1);

            Assert.Collection(input.SearchResult, item => Assert.Same(second, item), item => Assert.Same(first, item));
            Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(notifications));
            notifications.Clear();

            var replacement = new EntityModel { Id = first.Id, Name = first.Name, IsSelected = true };
            source[1] = replacement;

            Assert.Collection(input.SearchResult, item => Assert.Same(second, item), item => Assert.Same(replacement, item));
            Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(notifications));
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task RenamingRowsUpdatesTheActiveFilter()
        => WpfTestThread.RunAsync(() =>
        {
            var hidden = new EntityModel { Name = "Alpha", IsSelected = true };
            var visible = new EntityModel { Name = "Beta" };
            var source = new ObservableCollection<EntityModel> { hidden, visible };
            var input = new ListInput { ItemsSource = source, SearchText = "beta" };
            var notifications = new List<NotifyCollectionChangedAction>();
            input.SearchResult.CollectionChanged += (_, args) => notifications.Add(args.Action);

            hidden.Name = "Beta Lead";

            Assert.Collection(input.SearchResult, item => Assert.Same(hidden, item), item => Assert.Same(visible, item));
            Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(notifications));
            notifications.Clear();

            hidden.Name = "Beta Manager";
            Assert.Empty(notifications);

            visible.Name = "Gamma";
            Assert.Same(hidden, Assert.Single(input.SearchResult));
            Assert.True(hidden.IsSelected);
            Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(notifications));
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task NameTrackingFollowsDuplicateRowsAndSourceResets()
        => WpfTestThread.RunAsync(() =>
        {
            var shared = new EntityModel { Name = "Alpha" };
            var source = new ObservableCollectionEx<EntityModel> { shared, shared };
            var input = new ListInput { ItemsSource = source, SearchText = "beta" };

            source.RemoveAt(0);
            shared.Name = "Beta";
            Assert.Same(shared, Assert.Single(input.SearchResult));

            var replacement = new EntityModel { Name = "Gamma" };
            source.Reset([replacement]);
            Assert.Empty(input.SearchResult);

            replacement.Name = "Beta 2";
            Assert.Same(replacement, Assert.Single(input.SearchResult));
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task NameTrackingStopsForDetachedSourcesAndInactiveFilters()
        => WpfTestThread.RunAsync(() =>
        {
            var former = new EntityModel { Name = "Alpha" };
            var current = new EntityModel { Name = "Beta" };
            var enumerations = 0;
            IEnumerable<EntityModel> CurrentSource()
            {
                enumerations++;
                yield return current;
            }
            var input = new ListInput { ItemsSource = new[] { former }, SearchText = "beta" };
            input.ItemsSource = CurrentSource();
            var before = enumerations;

            former.Name = "Beta 2";
            Assert.Equal(before, enumerations);
            Assert.Same(current, Assert.Single(input.SearchResult));

            input.SearchText = null;
            before = enumerations;
            current.Name = "Gamma";
            Assert.Equal(before, enumerations);
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task BackgroundNameChangesRefreshOnTheControlDispatcher()
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            var row = new EntityModel { Name = "Alpha" };
            var input = new ListInput { ItemsSource = new[] { row }, SearchText = "beta" };

            await Task.Run(() => row.Name = "Beta", token);
            await input.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);

            Assert.Same(row, Assert.Single(input.SearchResult));
        }, token);
    }

    [Fact]
    public Task LongListsScrollWithVirtualizedCheckboxes()
        => WpfTestThread.RunAsync(VerifyLongList, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "legacy.code")]
    [InlineData(true, "legacy.code")]
    public Task PermissionCodeEditorSupportsConfiguredAndFreeFormCodes(bool hasPresets, string? originalCode)
        => WpfTestThread.RunAsync(() => VerifyPermissionCodeEditor(hasPresets, originalCode), TestContext.Current.CancellationToken);

    private static void VerifyFiltering()
    {
        var alpha = new EntityModel { Name = "Alpha", IsSelected = true };
        var beta = new EntityModel { Name = "Beta" };
        var unnamed = new EntityModel { Name = null! };
        var source = new ObservableCollection<EntityModel> { alpha, beta, unnamed };
        var input = new ListInput { ItemsSource = source };
        UpdateLayout(input);

        var items = Assert.IsType<ItemsControl>(input.FindName("FilteredItems"));
        Assert.True(GetCheckBox(items, alpha).IsChecked);
        var notifications = new List<NotifyCollectionChangedAction>();
        input.SearchResult.CollectionChanged += (_, args) => notifications.Add(args.Action);

        var searchBox = Assert.IsType<TextBox>(Assert.IsType<Grid>(input.Content).Children[1]);
        searchBox.SetCurrentValue(TextBox.TextProperty, "bETA");
        UpdateLayout(input);

        Assert.Same(beta, Assert.Single(input.SearchResult));
        Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(notifications));
        Assert.True(alpha.IsSelected);
        GetCheckBox(items, beta).SetCurrentValue(CheckBox.IsCheckedProperty, true);
        Assert.True(beta.IsSelected);

        var extra = new EntityModel { Name = "Beta 2" };
        source.Add(extra);
        Assert.Collection(input.SearchResult, item => Assert.Same(beta, item), item => Assert.Same(extra, item));

        input.SearchText = string.Empty;
        UpdateLayout(input);
        Assert.Equal(4, input.SearchResult.Count);
        Assert.True(GetCheckBox(items, alpha).IsChecked);
        Assert.True(GetCheckBox(items, beta).IsChecked);

        input.ItemsSource = null;
        Assert.Empty(input.SearchResult);
    }

    private static void VerifyLongList()
    {
        var source = Enumerable.Range(1, 1_000)
            .Select(index => new EntityModel { Name = $"Role {index}", IsSelected = index == 1 }).ToArray();
        var input = new ListInput { ItemsSource = source, HeaderHeight = 64 };
        UpdateLayout(input, height: 220);

        var items = Assert.IsType<ItemsControl>(input.FindName("FilteredItems"));
        var scroll = Assert.IsType<ScrollViewer>(items.Template.FindName("ItemsScrollViewer", items));
        Assert.True(scroll.ScrollableHeight > 0);
        Assert.True(GetCheckBox(items, source[0]).IsChecked);
        Assert.Null(items.ItemContainerGenerator.ContainerFromItem(source[^1]));

        scroll.ScrollToEnd();
        UpdateLayout(input, height: 220);
        Assert.Null(items.ItemContainerGenerator.ContainerFromItem(source[0]));
        GetCheckBox(items, source[^1]).SetCurrentValue(CheckBox.IsCheckedProperty, true);
        Assert.True(source[^1].IsSelected);

        scroll.ScrollToHome();
        UpdateLayout(input, height: 220);
        Assert.True(GetCheckBox(items, source[0]).IsChecked);
        Assert.True(source[^1].IsSelected);
    }

    private static void VerifyPermissionCodeEditor(bool hasPresets, string? originalCode)
    {
        var model = new Permission { Code = originalCode };
        // Use WPF's compiled component loader when this test runs without an Application instance.
        var resourceUri = new Uri("/SnowyRiver.Accounts.Modules.Manager;component/Styles/PermissionCodeEditor.xaml", UriKind.Relative);
        var resources = Assert.IsType<ResourceDictionary>(Application.LoadComponent(resourceUri));
        var input = new ContentControl
        {
            DataContext = new { Model = model, AvailablePermissionCodes = hasPresets ? new[] { "WRITE", "legacy.code" } : null },
            Style = Assert.IsType<Style>(resources["SnowyRiver.Accounts.PermissionCodeEditor"]),
        };
        UpdateLayout(input);

        var presenter = Assert.IsType<ContentPresenter>(VisualTreeHelper.GetChild(input, 0));
        var editor = VisualTreeHelper.GetChild(presenter, 0);
        Assert.Equal(originalCode, model.Code);
        if (hasPresets)
        {
            var comboBox = Assert.IsType<ComboBox>(Assert.IsType<ComboBoxFieldEditor>(editor).InnerComboBox);
            Assert.False(comboBox.IsEditable);
            Assert.Equal(originalCode, comboBox.SelectedValue);
            comboBox.SetCurrentValue(ComboBox.SelectedItemProperty, "WRITE");
            Assert.Equal("WRITE", model.Code);
        }
        else
        {
            var textBox = Assert.IsType<TextBox>(Assert.IsType<TextFieldEditor>(editor).InnerTextBox);
            Assert.Equal(originalCode ?? string.Empty, textBox.Text);
            textBox.SetCurrentValue(TextBox.TextProperty, "custom.code");
            Assert.Equal("custom.code", model.Code);
        }
    }

    private static void UpdateLayout(FrameworkElement input, double height = 400)
    {
        var size = new Size(400, height);
        input.Measure(size);
        input.Arrange(new Rect(size));
        input.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        input.UpdateLayout();
    }

    private static CheckBox GetCheckBox(ItemsControl items, EntityModel model)
    {
        var presenter = Assert.IsType<ContentPresenter>(items.ItemContainerGenerator.ContainerFromItem(model));
        return Assert.IsType<CheckBox>(VisualTreeHelper.GetChild(presenter, 0));
    }
}
