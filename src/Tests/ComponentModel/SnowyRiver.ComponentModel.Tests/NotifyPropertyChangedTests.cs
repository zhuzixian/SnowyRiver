using FluentValidation;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;
using SnowyRiver.ComponentModel.NotifyPropertyChanged.FluentValidation;
using System.Reflection;

namespace SnowyRiver.ComponentModel.Tests;

public sealed class NotifyPropertyChangedTests
{
    [Fact]
    public void UndoAndRedoRestoreActualValues()
    {
        var model = new TestModel { Name = "first" };
        model.Name = "second";
        model.Name = "second";

        Assert.Equal("first", model.GetPreviousValue(nameof(TestModel.Name)));
        model.Undo();
        Assert.Equal("first", model.Name);
        model.Undo();
        Assert.Null(model.Name);
        Assert.False(model.CanUndo);

        model.Redo();
        Assert.Equal("first", model.Name);
        model.Redo();
        Assert.Equal("second", model.Name);
        Assert.False(model.CanRedo);
        model.Undo();
        model.Name = "new edit";
        Assert.False(model.CanRedo);
    }

    [Fact]
    public void ChangesTriggeredByPropertyChangedAreUndoneInReverseOrder()
    {
        var model = new HistoryModel();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistoryModel.Value) && model.Value == 1)
                model.RelatedValue = 2;
        };

        model.Value = 1;
        model.Undo();

        Assert.Equal(1, model.Value);
        Assert.Equal(0, model.RelatedValue);

        model.Undo();

        Assert.Equal(0, model.Value);
        Assert.False(model.CanUndo);
    }

    [Fact]
    public void AnEditIsAlreadyRecordedWhenItsPropertyChangedHandlersRun()
    {
        var model = new HistoryModel { Value = 1 };
        model.Undo();
        TrackedNotifyPropertyChangedObject.PropertyChangeRecord? observed = null;
        var observedCanRedo = false;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(HistoryModel.Value)) return;

            observed = model.PeekUndoRecord();
            observedCanRedo = model.CanRedo;
            model.ClearHistory();
        };

        model.Value = 2;

        Assert.False(model.CanUndo);
        Assert.False(model.CanRedo);
        Assert.NotNull(observed);
        Assert.Equal(nameof(HistoryModel.Value), observed.PropertyName);
        Assert.Equal(0, observed.Value);
        Assert.False(observedCanRedo);
    }

    [Fact]
    public void ClearingHistoryDuringUndoKeepsBothStacksEmpty()
    {
        var model = new HistoryModel { Value = 1 };
        model.Value = 2;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistoryModel.Value))
            {
                model.ClearHistory();
            }
        };

        model.Undo();

        Assert.Equal(1, model.Value);
        Assert.False(model.CanUndo);
        Assert.False(model.CanRedo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARejectedReplayKeepsBothHistoryStacksAndCanBeRetried(bool redo)
    {
        var model = new HistoryModel { Value = 1 };
        model.Value = 2;
        model.Value = 3;
        model.Undo();
        var undoHistory = model.UndoHistory.ToArray();
        var redoHistory = model.RedoHistory.ToArray();
        var requestedValue = redo ? 3 : 1;
        model.RejectedValue = requestedValue;
        Action replay = redo ? model.Redo : model.Undo;

        var failure = Assert.Throws<TargetInvocationException>(replay);

        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(2, model.Value);
        Assert.Equal(undoHistory, model.UndoHistory.ToArray());
        Assert.Equal(redoHistory, model.RedoHistory.ToArray());

        model.RejectedValue = null;
        replay();
        Assert.Equal(requestedValue, model.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoIgnoresReentrantHistoryReplayFromPropertyChanged(bool nestedRedo)
    {
        var model = new HistoryModel { Value = 1 };
        model.Value = 2;
        model.Value = 3;
        model.Undo();
        var valueNotifications = 0;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(HistoryModel.Value) || ++valueNotifications != 1)
            {
                return;
            }

            if (nestedRedo)
            {
                model.Redo();
            }
            else
            {
                model.Undo();
            }
        };

        model.Undo();

        Assert.Equal(1, model.Value);
        Assert.Equal(1, valueNotifications);
        Assert.Equal(0, model.PeekUndoRecord()?.Value);
        Assert.Equal(2, model.PeekRedoRecord()?.Value);
    }

    [Fact]
    public void PropertyWithCallbackValidatesOncePerChange()
    {
        var model = new TestModel();
        var validations = 0;
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name).Must(_ =>
        {
            validations++;
            return true;
        });
        model.ChangeValidator(validator);
        validations = 0;

        model.Name = "changed";
        model.Name = "changed";

        Assert.Equal(1, model.NameChanges);
        Assert.Equal(1, validations);
    }

    [Fact]
    public void FullValidationClearsErrorsThatNoLongerApply()
    {
        var model = new TestModel();
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name).NotEmpty().When(x => x.NameRequired);
        model.ChangeValidator(validator);
        Assert.True(model.HasErrors);

        model.NameRequired = false;
        model.ValidateAll();

        Assert.False(model.HasErrors);
        Assert.Empty(model.GetErrors(nameof(TestModel.Name)));
    }

    [Fact]
    public async Task ValidationOnlyNotifiesWhenTheMessagesOrOverallStateChange()
    {
        var model = new TestModel { Name = "valid" };
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name).Equal("valid").WithMessage(value => $"Invalid name: {value.Name}");
        model.ChangeValidator(validator);
        var changedProperties = new List<string?>();
        var overallStates = new List<bool>();
        model.ErrorsChanged += (_, args) => changedProperties.Add(args.PropertyName);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.HasErrors)) overallStates.Add(model.HasErrors);
        };

        model.Name = "first";
        await model.ValidateNameAsync();
        model.ValidateAll();
        model.Name = "second";
        Assert.Equal("Invalid name: second", Assert.Single(model.GetErrors(nameof(model.Name)).Cast<string>()));
        model.Name = "valid";
        await model.ValidateNameAsync();

        Assert.Equal([nameof(model.Name), nameof(model.Name), nameof(model.Name)], changedProperties);
        Assert.Equal([true, false], overallStates);
    }

    [Fact]
    public void MovingAnErrorBetweenPropertiesKeepsTheOverallErrorState()
    {
        var model = new TestModel();
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name).NotEmpty().When(x => x.NameRequired);
        validator.RuleFor(x => x.NameRequired).Equal(true);
        model.ChangeValidator(validator);
        var errorStates = new List<bool>();
        var overallNotifications = 0;
        model.ErrorsChanged += (_, _) => errorStates.Add(model.HasErrors);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.HasErrors)) overallNotifications++;
        };

        model.NameRequired = false;
        model.ValidateAll();

        Assert.Empty(model.GetErrors(nameof(model.Name)));
        Assert.Single(model.GetErrors(nameof(model.NameRequired)));
        Assert.Equal([true, true], errorStates);
        Assert.Equal(0, overallNotifications);
    }

    [Fact]
    public void ClearingMultipleErrorsNotifiesTheOverallStateOnce()
    {
        var model = new TestModel { NameRequired = false };
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name).NotEmpty();
        validator.RuleFor(x => x.NameRequired).Equal(true);
        model.ChangeValidator(validator);
        var changedProperties = new List<string?>();
        var overallStates = new List<bool>();
        model.ErrorsChanged += (_, args) => changedProperties.Add(args.PropertyName);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.HasErrors)) overallStates.Add(model.HasErrors);
        };

        model.ChangeValidator(null);

        Assert.Equal([nameof(model.Name), nameof(model.NameRequired)], changedProperties.Order(StringComparer.Ordinal));
        Assert.Equal([false], overallStates);
    }

    [Fact]
    public async Task OldFullValidationCannotOverwriteTheReplacementValidator()
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TestModel();
        var oldValidator = new InlineValidator<TestModel>();
        oldValidator.RuleFor(x => x.Name).MustAsync((_, _) => pending.Task).WithMessage("old error");
        var replacement = new InlineValidator<TestModel>();
        replacement.RuleFor(x => x.Name).NotEmpty().WithMessage("current error");

        var oldValidation = model.ChangeValidatorAsync(oldValidator);
        model.ChangeValidator(replacement);
        pending.SetResult(false);
        await oldValidation;

        Assert.Equal(new[] { "current error" }, model.GetErrors(nameof(TestModel.Name)).Cast<string>());
    }

    [Fact]
    public async Task OldPropertyValidationCannotRestoreErrorsAfterTheValidatorIsRemoved()
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TestModel();
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name).MustAsync((_, _) => pending.Task).When(x => x.NameRequired);
        model.NameRequired = false;
        await model.ChangeValidatorAsync(validator);
        model.NameRequired = true;

        var oldValidation = model.ValidateNameAsync();
        model.ChangeValidator(null);
        pending.SetResult(false);
        await oldValidation;

        Assert.False(model.HasErrors);
        Assert.Empty(model.GetErrors(nameof(TestModel.Name)));
    }

    [Fact]
    public async Task ReapplyingTheSameValidatorDropsItsOlderResult()
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TestModel();
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name)
            .MustAsync((_, _) => model.NameRequired ? pending.Task : Task.FromResult(true));

        var oldValidation = model.ChangeValidatorAsync(validator);
        model.NameRequired = false;
        await model.ChangeValidatorAsync(validator);
        pending.SetResult(false);
        await oldValidation;

        Assert.False(model.HasErrors);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EarlierValidationCannotRestoreErrorsFromTheSameValidator(bool firstIsFullValidation, bool secondIsFullValidation)
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TestModel { NameRequired = false };
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name)
            .MustAsync((_, _) => model.NameRequired ? pending.Task : Task.FromResult(true));
        await model.ChangeValidatorAsync(validator);

        model.NameRequired = true;
        var earlier = firstIsFullValidation ? model.ValidateModelAsync() : model.ValidateNameAsync();
        model.NameRequired = false;
        await (secondIsFullValidation ? model.ValidateModelAsync() : model.ValidateNameAsync());
        pending.SetResult(false);
        await earlier;

        Assert.False(model.HasErrors);
        Assert.Empty(model.GetErrors(nameof(TestModel.Name)));
    }

    [Fact]
    public async Task FullValidationKeepsNewerResultsForIndividualProperties()
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TestModel();
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name)
            .MustAsync((_, _) => model.NameRequired ? pending.Task : Task.FromResult(true))
            .WithMessage("old name error");
        validator.RuleFor(x => x.NameRequired).Equal(true).WithMessage("other property error");

        var earlier = model.ChangeValidatorAsync(validator);
        model.NameRequired = false;
        await model.ValidateNameAsync();
        pending.SetResult(false);
        await earlier;

        Assert.Empty(model.GetErrors(nameof(TestModel.Name)));
        Assert.Equal("other property error", Assert.Single(model.GetErrors(nameof(TestModel.NameRequired)).Cast<string>()));
    }

    [Fact]
    public async Task ValidationOfAnotherPropertyDoesNotDiscardAnEarlierResult()
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TestModel { NameRequired = false };
        var validator = new InlineValidator<TestModel>();
        validator.RuleFor(x => x.Name)
            .MustAsync((_, _) => model.NameRequired ? pending.Task : Task.FromResult(true))
            .WithMessage("name error");
        validator.RuleFor(x => x.NameRequired).Equal(true).WithMessage("requirement error");
        await model.ChangeValidatorAsync(validator);

        model.NameRequired = true;
        var earlier = model.ValidateNameAsync();
        await model.ValidateNameRequiredAsync();
        pending.SetResult(false);
        await earlier;

        Assert.Equal("name error", Assert.Single(model.GetErrors(nameof(TestModel.Name)).Cast<string>()));
        Assert.Empty(model.GetErrors(nameof(TestModel.NameRequired)));
    }

    private sealed class HistoryModel : TrackedNotifyPropertyChangedObject
    {
        public int? RejectedValue { get; set; }

        [TrackHistory]
        public int Value
        {
            get;
            set
            {
                if (value == RejectedValue)
                {
                    throw new InvalidOperationException("The value is currently rejected.");
                }

                SetProperty(ref field, value);
            }
        }

        [TrackHistory]
        public int RelatedValue
        {
            get;
            set => SetProperty(ref field, value);
        }
    }

    private sealed class TestModel : ValidatableNotifyPropertyChangedObject<TestModel>
    {
        [TrackHistory]
        public string? Name
        {
            get;
            set => SetProperty(ref field, value, () => NameChanges++);
        }

        public int NameChanges { get; private set; }
        public bool NameRequired { get; set; } = true;

        public void ValidateAll() => ValidateAllProperties();
        public Task ValidateNameAsync() => ValidatePropertyAsync(nameof(Name));
        public Task ValidateNameRequiredAsync() => ValidatePropertyAsync(nameof(NameRequired));
        public Task<bool> ValidateModelAsync() => ValidateAsync();
    }
}
