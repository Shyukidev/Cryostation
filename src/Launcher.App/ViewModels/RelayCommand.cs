using System.Windows.Input;

namespace Launcher.App.ViewModels;

/// <summary>A command that always runs a parameterless action.</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;

    public RelayCommand(Action execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _execute();
}

/// <summary>A command that runs only when its parameter is a <typeparamref name="T"/>.</summary>
public sealed class RelayCommand<T> : ICommand
    where T : class
{
    private readonly Action<T> _execute;

    public RelayCommand(Action<T> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => parameter is T;

    public void Execute(object? parameter)
    {
        if (parameter is T value)
        {
            _execute(value);
        }
    }
}
