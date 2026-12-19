using System;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MC2CheckerGui_WinUI;

public partial class App : Application
{
    private Window? _window;
    public MainViewModel? ViewModel { get; private set; }

    public App()
    {
        InitializeComponent();

        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            ViewModel?.WriteFatalLogSync(e.Exception);
            if (_window?.Content?.XamlRoot is { } root)
            {
                var dlg = new ContentDialog
                {
                    XamlRoot = root,
                    Title = "Error",
                    Content = e.Exception.Message,
                    CloseButtonText = "OK",
                    RequestedTheme = ElementTheme.Dark
                };
                _ = dlg.ShowAsync();
            }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                ViewModel?.WriteFatalLogSync(ex);
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var mainWindow = new MainWindow();
        _window = mainWindow;
        ViewModel = mainWindow.ViewModel;

        var s = ViewModel.Settings;
        DarkWindowHelper.RestoreBoundsIfValid(
            mainWindow,
            s.WindowWidth,
            s.WindowHeight,
            s.WindowLeft,
            s.WindowTop,
            s.IsMaximized);

        mainWindow.Activate();
    }
}