using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ServerPanel.App.ViewModels;

namespace ServerPanel.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private async void AddManagedServiceClick(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select a local application executable",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Applications")
                {
                    Patterns = OperatingSystem.IsWindows() ? ["*.exe"] : ["*"],
                },
            ],
        });
        if (files.Count == 0)
            return;

        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            viewModel.LastAction = "The selected application does not have a local file path";
            return;
        }

        viewModel.AddManagedService(path);
    }
}
