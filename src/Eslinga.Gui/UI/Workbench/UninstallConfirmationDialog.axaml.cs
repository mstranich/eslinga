using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Eslinga.Gui.Localization;

namespace Eslinga.Gui.UI.Workbench;

public sealed class UninstallConfirmationDialogViewModel : INotifyPropertyChanged
{
    private readonly SettingsViewModel _settingsVm;
    private bool _deleteDockerData;
    private bool _deleteBackups;
    private bool _removeConfiguration = true;
    private bool _isConfirmed;
    private bool _isRunning;
    private string? _errorMessage;

    public event PropertyChangedEventHandler? PropertyChanged;

    public UninstallConfirmationDialogViewModel(SettingsViewModel settingsVm)
    {
        _settingsVm = settingsVm ?? throw new ArgumentNullException(nameof(settingsVm));
    }

    public LocalizationService L => _settingsVm.L;

    public bool DeleteDockerData
    {
        get => _deleteDockerData;
        set { if (_deleteDockerData != value) { _deleteDockerData = value; OnPropertyChanged(); } }
    }

    public bool DeleteBackups
    {
        get => _deleteBackups;
        set { if (_deleteBackups != value) { _deleteBackups = value; OnPropertyChanged(); } }
    }

    public bool RemoveConfiguration
    {
        get => _removeConfiguration;
        set { if (_removeConfiguration != value) { _removeConfiguration = value; OnPropertyChanged(); } }
    }

    public bool IsConfirmed
    {
        get => _isConfirmed;
        set
        {
            if (_isConfirmed == value) return;
            _isConfirmed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanUninstall));
        }
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (_isRunning == value) return;
            _isRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(CanUninstall));
        }
    }

    public bool IsIdle => !_isRunning;
    public bool CanUninstall => _isConfirmed && !_isRunning;

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (_errorMessage == value) return;
            _errorMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public async Task<bool> ExecuteAsync()
    {
        if (!CanUninstall)
        {
            return false;
        }

        ErrorMessage = null;
        IsRunning = true;
        try
        {
            (bool succeeded, string? error) = await _settingsVm
                .UninstallEslingaAsync(_deleteDockerData, _deleteBackups, _removeConfiguration)
                .ConfigureAwait(true);

            if (!succeeded)
            {
                ErrorMessage = error ?? "Uninstallation failed.";
                return false;
            }

            return true;
        }
        finally
        {
            IsRunning = false;
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed partial class UninstallConfirmationDialog : Window
{
    private readonly UninstallConfirmationDialogViewModel? _vm;

    public UninstallConfirmationDialog()
    {
        InitializeComponent();
    }

    public UninstallConfirmationDialog(SettingsViewModel settingsVm)
        : this()
    {
        _vm = new UninstallConfirmationDialogViewModel(settingsVm);
        DataContext = _vm;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is { IsRunning: true })
        {
            return;
        }

        Close(false);
    }

    private async void OnConfirmUninstallClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null)
        {
            Close(false);
            return;
        }

        bool succeeded = await _vm.ExecuteAsync();
        if (succeeded)
        {
            Close(true);
        }
    }
}
