using System.Collections;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FluentValidation;
using FluentValidation.Results;

namespace SnowyRiver.ComponentModel.NotifyPropertyChanged.FluentValidation;

public abstract class ValidatableNotifyPropertyChangedObject<T> : TrackedNotifyPropertyChangedObject, INotifyDataErrorInfo
    where T : ValidatableNotifyPropertyChangedObject<T>
{
    protected virtual IValidator<T>? Validator { get; set; }
    private readonly Dictionary<string, List<string>> _errors = new();
    private readonly Dictionary<string, long> _propertyValidationVersions = new();
    private long _validationVersion;
    private long _fullValidationVersion;
    private bool _lastNotifiedHasErrors;

    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public bool HasErrors => _errors.Count > 0;

    /// <summary>
    /// 动态更改验证器
    /// </summary>
    public virtual void ChangeValidator(IValidator<T>? newValidator)
    {
        InvalidateValidationRequests();
        Validator = newValidator;

        // 清除之前的错误
        ClearErrors();

        // 重新验证所有属性
        if (newValidator != null)
        {
            ValidateAllProperties();
        }
    }

    /// <summary>
    /// 异步动态更改验证器
    /// </summary>
    public virtual async Task ChangeValidatorAsync(IValidator<T>? newValidator)
    {
        InvalidateValidationRequests();
        Validator = newValidator;

        // 清除之前的错误
        ClearErrors();

        // 异步重新验证所有属性
        if (newValidator != null)
        {
            await ValidateAsync();
        }
    }

    /// <summary>
    /// 验证所有属性
    /// </summary>
    protected virtual void ValidateAllProperties()
    {
        if (Validator is not { } validator) return;

        var version = InvalidateValidationRequests();
        var validationResult = validator.Validate((T)this);
        ApplyFullValidationResult(validationResult, validator, version);
    }

    public virtual IEnumerable GetErrors(string? propertyName = null)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return _errors.Values.SelectMany(errors => errors);
        }

        return _errors.TryGetValue(propertyName, out var propertyErrors) 
            ? propertyErrors 
            : Enumerable.Empty<string>();
    }

    protected virtual void OnErrorsChanged(string propertyName)
    {
        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));

        var hasErrors = HasErrors;
        if (hasErrors == _lastNotifiedHasErrors) return;

        _lastNotifiedHasErrors = hasErrors;
        OnPropertyChanged(nameof(HasErrors));
    }

    protected virtual void SetErrors(string propertyName, IEnumerable<string>? errors)
    {
        var messages = errors?.ToList();
        if (messages is { Count: > 0 })
        {
            if (_errors.TryGetValue(propertyName, out var currentMessages)
                && currentMessages.SequenceEqual(messages, StringComparer.Ordinal)) return;

            _errors[propertyName] = messages;
        }
        else if (!_errors.Remove(propertyName))
        {
            return;
        }

        OnErrorsChanged(propertyName);
    }

    protected virtual void ClearErrors()
    {
        var propertyNames = _errors.Keys.ToList();
        _errors.Clear();
        foreach (var propertyName in propertyNames)
        {
            OnErrorsChanged(propertyName);
        }
    }

    protected virtual async Task ValidatePropertyAsync([CallerMemberName] string? propertyName = null)
    {
        if (Validator is not { } validator || propertyName is null) return;

        var version = BeginPropertyValidation(propertyName);
        var validationResult = await validator.ValidateAsync((T)this,
            options => options.IncludeProperties(propertyName));
        ApplyPropertyValidationResult(validationResult, validator, propertyName, version);
    }

    protected virtual void ValidateProperty([CallerMemberName] string? propertyName = null)
    {
        if (Validator is not { } validator || propertyName is null) return;

        var version = BeginPropertyValidation(propertyName);
        var validationResult = validator.Validate((T)this,
            options => options.IncludeProperties(propertyName));
        ApplyPropertyValidationResult(validationResult, validator, propertyName, version);
    }

    protected virtual async Task<bool> ValidateAsync()
    {
        if (Validator is not { } validator) return true;

        var version = InvalidateValidationRequests();
        var validationResult = await validator.ValidateAsync((T)this);
        ApplyFullValidationResult(validationResult, validator, version);
        return !HasErrors;
    }

    private void ApplyFullValidationResult(ValidationResult result, IValidator<T> validator, long version)
    {
        if (!IsCurrentFullValidation(validator, version)) return;

        var errorsByProperty = result.Errors.ToLookup(e => e.PropertyName, e => e.ErrorMessage);
        // Publish fresh errors before removing resolved ones to keep HasErrors consistent.
        var propertyNames = errorsByProperty.Select(group => group.Key).Concat(_errors.Keys).Distinct().ToArray();
        foreach (var propertyName in propertyNames)
        {
            if (!IsCurrentFullValidation(validator, version)) return;
            // Only property validations started after this full validation are in the dictionary.
            if (_propertyValidationVersions.ContainsKey(propertyName)) continue;

            SetErrors(propertyName, errorsByProperty[propertyName]);
        }
    }

    private void ApplyPropertyValidationResult(
        ValidationResult result, IValidator<T> validator, string propertyName, long version)
    {
        if (!_propertyValidationVersions.TryGetValue(propertyName, out var currentVersion)
            || version != currentVersion || !ReferenceEquals(validator, Validator)) return;

        var propertyErrors = result.Errors
            .Where(error => error.PropertyName == propertyName)
            .Select(error => error.ErrorMessage);
        SetErrors(propertyName, propertyErrors);
    }

    private long InvalidateValidationRequests()
    {
        _propertyValidationVersions.Clear();
        return _fullValidationVersion = ++_validationVersion;
    }

    private long BeginPropertyValidation(string propertyName)
    {
        var version = ++_validationVersion;
        _propertyValidationVersions[propertyName] = version;
        return version;
    }

    private bool IsCurrentFullValidation(IValidator<T> validator, long version)
        => version == _fullValidationVersion && ReferenceEquals(validator, Validator);

    protected override bool SetProperty<TValue>(ref TValue storage, TValue value, [CallerMemberName] string? propertyName = null)
    {
        var result = base.SetProperty(ref storage, value, propertyName);
        if (result)
        {
            ValidateProperty(propertyName);
        }

        return result;
    }

}
