using System.Collections;
using System.ComponentModel;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Observable base class implementing <see cref="INotifyDataErrorInfo"/> so WPF controls
/// expose validation state and error text natively to UI Automation and <c>Validation.ErrorTemplate</c>.
/// </summary>
public abstract class ValidatableObservableObject : ObservableObject, INotifyDataErrorInfo
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

    public bool HasErrors => _errors.Count > 0;

    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public IEnumerable GetErrors(string? propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
            return _errors.Values.SelectMany(static list => list).ToList();

        return _errors.TryGetValue(propertyName, out var list)
            ? list
            : Array.Empty<string>();
    }

    protected void SetError(string propertyName, string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
            SetErrors(propertyName, null);
        else
            SetErrors(propertyName, [errorMessage]);
    }

    protected void SetErrors(string propertyName, IEnumerable<string>? errors)
    {
        if (string.IsNullOrEmpty(propertyName))
            throw new ArgumentException("Property name must not be empty.", nameof(propertyName));

        var normalized = errors?
            .Where(static e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];

        var hadErrors = HasErrors;
        var existed = _errors.TryGetValue(propertyName, out var existing);

        if (normalized.Count == 0)
        {
            if (!existed)
                return;

            _errors.Remove(propertyName);
        }
        else
        {
            if (existed && existing!.SequenceEqual(normalized, StringComparer.Ordinal))
                return;

            _errors[propertyName] = normalized;
        }

        OnErrorsChanged(propertyName);
        if (hadErrors != HasErrors)
            OnPropertyChanged(nameof(HasErrors));
    }

    protected void ClearErrors(string? propertyName = null)
    {
        if (!string.IsNullOrEmpty(propertyName))
        {
            SetErrors(propertyName, null);
            return;
        }

        if (_errors.Count == 0)
            return;

        var keys = _errors.Keys.ToList();
        _errors.Clear();
        foreach (var key in keys)
            OnErrorsChanged(key);
        OnPropertyChanged(nameof(HasErrors));
    }

    protected virtual void OnErrorsChanged(string propertyName)
        => ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));
}
