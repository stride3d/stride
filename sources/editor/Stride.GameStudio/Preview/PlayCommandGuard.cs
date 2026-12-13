using Stride.Core.Presentation.Commands;

namespace Stride.GameStudio.Preview;

// All native Save menu, toolbar and keyboard bindings share the session's command.
internal sealed class PlayCommandGuard : IDisposable
{
    private readonly Dictionary<ICommandBase,bool> previous = new();

    internal void Disable(ICommandBase command)
    {
        previous.Add(command, command.IsEnabled);
        command.IsEnabled = false;
        command.CanExecuteChanged += KeepDisabled;
    }

    private void KeepDisabled(object? sender, EventArgs args)
    {
        if (sender is not ICommandBase { IsEnabled: true } command) return;
        previous[command] = true;
        command.IsEnabled = false;
    }

    public void Dispose()
    {
        foreach (var (command, enabled) in previous)
        {
            command.CanExecuteChanged -= KeepDisabled;
            command.IsEnabled = enabled;
        }
        previous.Clear();
    }
}
