using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Eslinga.Gui.UI;

public partial class FirstRunWizardWindow : Window
{
    public FirstRunWizardWindow()
    {
        InitializeComponent();
        Icon = TrayIconGenerator.CreateIcon(TrayEngineState.Stopped);
    }

    private FirstRunWizardViewModel? ViewModel => DataContext as FirstRunWizardViewModel;

    private async void OnBrowseRuntimeDirectoryClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        string? selected = await PickFolderAsync("Seleccionar carpeta base de runtime de Eslinga");
        if (!string.IsNullOrWhiteSpace(selected))
        {
            vm.RuntimeDirectory = selected;
        }
    }

    private async void OnBrowseSubPathClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not Button { Tag: string tag })
        {
            return;
        }

        string title = tag switch
        {
            "distro" => "Seleccionar carpeta para la distribución WSL",
            "downloads" => "Seleccionar carpeta de descargas",
            "logs" => "Seleccionar carpeta de logs",
            "backups" => "Seleccionar carpeta de backups",
            "certs" => "Seleccionar carpeta de certificados cliente (mTLS)",
            _ => "Seleccionar carpeta"
        };

        string? selected = await PickFolderAsync(title);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        switch (tag)
        {
            case "distro":
                vm.DistributionDirectory = selected;
                break;
            case "downloads":
                vm.DownloadsDirectory = selected;
                break;
            case "logs":
                vm.LogsDirectory = selected;
                break;
            case "backups":
                vm.BackupsDirectory = selected;
                break;
            case "certs":
                vm.ClientCertificatesDirectory = selected;
                break;
        }
    }

    private async void OnBrowseBackupVhdxClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || StorageProvider is not { } storage)
        {
            return;
        }

        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Seleccionar archivo de backup data.vhdx",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Disco virtual VHDX") { Patterns = ["*.vhdx"] },
                FilePickerFileTypes.All
            ]
        });

        string? selectedPath = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(selectedPath))
        {
            vm.BackupVhdxPath = selectedPath;
        }
    }

    private async void OnRecheckDepsClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.CheckDependenciesAsync();
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.Cancel();
    }

    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.PreviousStep();
    }

    private void OnNextClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.NextStep();
    }

    private async void OnInstallClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.RunInstallAsync();
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        if (StorageProvider is not { } storage)
        {
            return null;
        }

        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
