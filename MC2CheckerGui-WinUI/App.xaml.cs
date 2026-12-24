using System;
using System.Threading;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.ViewModels;
using MC2CheckerGui_WinUI.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MC2CheckerGui_WinUI;

public partial class App : Application
{
    private Window? _window;
    public MainViewModel? ViewModel { get; private set; }

    public App()
    {
        // 高並列プローブ時の ThreadPool 枯渇による計測遅延を防止
        ThreadPool.GetMinThreads(out int minWorker, out int minIo);
        int targetMin = Math.Max(64, Environment.ProcessorCount * 4);
        if (minWorker < targetMin || minIo < targetMin)
            ThreadPool.SetMinThreads(Math.Max(minWorker, targetMin), Math.Max(minIo, targetMin));

        InitializeComponent();

        UnhandledException += async (_, e) =>
        {
            e.Handled = true;
            ViewModel?.WriteFatalLogSync(e.Exception);
            if (_window?.Content?.XamlRoot is not { } root) return;
            try
            {
                await AppDialogs.ShowInfoDialogAsync(root, "Error", e.Exception.Message);
            }
            catch
            {
                // 未処理例外ダイアログ表示中の二次クラッシュを防止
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