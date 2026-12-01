using Avalonia.Controls;
using Avalonia.Interactivity;
using Eslinga.Gui.Localization;

namespace Eslinga.Gui.UI;

public enum ExitConfirmationChoice
{
    Cancel,
    CloseUiOnly,
    StopEngineAndExit
}

public sealed partial class ExitConfirmationDialog : Window
{
    private readonly TaskCompletionSource<ExitConfirmationChoice> _resultTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ExitConfirmationDialog()
    {
        InitializeComponent();
        Closed += (_, _) => _resultTcs.TrySetResult(ExitConfirmationChoice.Cancel);
    }

    public ExitConfirmationDialog(LocalizationService localization)
        : this()
    {
        DataContext = localization;
    }

    public Task<ExitConfirmationChoice> WaitForChoiceAsync() => _resultTcs.Task;

    private void OnCloseUiOnlyClick(object? sender, RoutedEventArgs e)
    {
        _resultTcs.TrySetResult(ExitConfirmationChoice.CloseUiOnly);
        Close(ExitConfirmationChoice.CloseUiOnly);
    }

    private void OnStopEngineAndExitClick(object? sender, RoutedEventArgs e)
    {
        _resultTcs.TrySetResult(ExitConfirmationChoice.StopEngineAndExit);
        Close(ExitConfirmationChoice.StopEngineAndExit);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _resultTcs.TrySetResult(ExitConfirmationChoice.Cancel);
        Close(ExitConfirmationChoice.Cancel);
    }
}
