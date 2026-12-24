using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace MC2CheckerGui_WinUI.Views;

public enum TabCloseSaveChoice { Yes, No, NoToAll, Cancel }

public static class AppDialogs
{
    public static readonly SemaphoreSlim DialogLock = new(1, 1);

    public static async Task<ContentDialogResult> ShowDialogSerializedAsync(ContentDialog dialog)
    {
        DarkWindowHelper.ApplyLanguageFont(dialog);
        await DialogLock.WaitAsync();
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            DialogLock.Release();
        }
    }

    public static async Task ShowInfoDialogAsync(XamlRoot xamlRoot, string title, string message)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            RequestedTheme = ElementTheme.Dark
        };
        await ShowDialogSerializedAsync(dlg);
    }

    private static bool IsCtrlDown()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        return state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    }

    private static bool IsAltDown()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu);
        return state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    }

    public static async Task<bool> ShowConfirmDialogAsync(XamlRoot xamlRoot, string title, string message)
    {
        var (yes, no, _) = LocalizationService.Instance.GetDialogButtons();
        bool? shortcutChoice = null;
        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = message,
            PrimaryButtonText = yes,
            CloseButtonText = no,
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ElementTheme.Dark
        };
        dlg.PreviewKeyDown += (_, e) =>
        {
            if (IsCtrlDown()) return;
            if (e.Key == VirtualKey.Y)
            {
                shortcutChoice = true;
                e.Handled = true;
                dlg.Hide();
            }
            else if (e.Key == VirtualKey.N)
            {
                shortcutChoice = false;
                e.Handled = true;
                dlg.Hide();
            }
        };
        var res = await ShowDialogSerializedAsync(dlg);
        return shortcutChoice ?? (res == ContentDialogResult.Primary);
    }

    public static async Task<string?> ShowTextInputDialogAsync(XamlRoot xamlRoot, string title, string prompt)
    {
        var (_, _, cancel) = LocalizationService.Instance.GetDialogButtons();
        var tb = new TextBox { PlaceholderText = prompt };
        bool cancelledByShortcut = false;
        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap }, tb }
            },
            PrimaryButtonText = "OK",
            CloseButtonText = cancel,
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ElementTheme.Dark
        };
        dlg.PreviewKeyDown += (_, e) =>
        {
            if (IsAltDown() && !IsCtrlDown() && e.Key == VirtualKey.C)
            {
                cancelledByShortcut = true;
                e.Handled = true;
                dlg.Hide();
            }
        };
        var res = await ShowDialogSerializedAsync(dlg);
        return !cancelledByShortcut && res == ContentDialogResult.Primary ? tb.Text : null;
    }

    // §4.4 MC2 グループ追加ダイアログ (440x480)
    public static async Task<List<RouterProxyGroupItem>?> ShowRouterGroupPickerDialogAsync(
        XamlRoot xamlRoot,
        List<RouterProxyGroupItem> candidates)
    {
        var loc = LocalizationService.Instance;
        var filterBox = new TextBox { PlaceholderText = loc.Get("Label_Filter").TrimEnd(':', '：') };
        var stack = new StackPanel { Spacing = 4 };
        var checkItems = candidates.Select(g =>
        {
            var rowContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (g.HasDisplayIcon)
            {
                if (g.HasFlagImage && g.FlagImageSource is { } flagSource)
                {
                    rowContent.Children.Add(new Image
                    {
                        Source = flagSource,
                        Width = 18,
                        Height = 12,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                else
                {
                    rowContent.Children.Add(new TextBlock
                    {
                        Text = g.DisplayIcon,
                        FontSize = 13.5,
                        Width = 20,
                        TextAlignment = TextAlignment.Center,
                        IsColorFontEnabled = true,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
            }

            rowContent.Children.Add(new TextBlock
            {
                Text = g.DisplayTitle,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            rowContent.Children.Add(new TextBlock
            {
                Text = $"[{g.GroupType}]",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA0)),
                VerticalAlignment = VerticalAlignment.Center
            });

            return new CheckBox
            {
                Tag = g,
                Content = rowContent,
                FontSize = 12
            };
        }).ToList();

        foreach (var cb in checkItems) stack.Children.Add(cb);

        filterBox.TextChanged += (_, _) =>
        {
            string q = filterBox.Text.Trim();
            foreach (var cb in checkItems)
            {
                var g = (RouterProxyGroupItem)cb.Tag;
                bool visible = string.IsNullOrEmpty(q)
                    || g.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || g.GroupType.Contains(q, StringComparison.OrdinalIgnoreCase);
                cb.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        };

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = loc.Get("Dlg_AddRouterGroupTitle"),
            RequestedTheme = ElementTheme.Dark,
            PrimaryButtonText = loc.Get("Btn_Add"),
            CloseButtonText = loc.Get("Tg_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Width = 390,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = loc.Get("Dlg_AddRouterGroupPrompt"), TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                    filterBox,
                    new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(255, 0x25, 0x25, 0x26)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(8),
                        Child = new ScrollViewer { Height = 300, Content = stack }
                    }
                }
            }
        };

        var res = await ShowDialogSerializedAsync(dlg);
        if (res != ContentDialogResult.Primary) return null;

        return [.. checkItems
            .Where(cb => cb.IsChecked == true)
            .Select(cb => (RouterProxyGroupItem)cb.Tag)];
    }

    // §4.5 未保存タブ閉じる確認ダイアログ（単一 / 複数タブ対応）
    public static async Task<TabCloseSaveChoice> ShowSaveTabPromptAsync(
        XamlRoot xamlRoot,
        string tabTitle,
        bool allowNoToAll)
    {
        var loc = LocalizationService.Instance;
        var (yesLabel, noLabel, cancelLabel) = loc.GetDialogButtons();
        string noToAllLabel = loc.GetNoToAllButton();

        if (!allowNoToAll)
        {
            TabCloseSaveChoice? shortcutChoice = null;
            var dlg = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = loc.Get("Dlg_CloseTabSaveTitle"),
                Content = loc.Format("Dlg_CloseTabSavePromptFmt", tabTitle),
                PrimaryButtonText = yesLabel,
                SecondaryButtonText = noLabel,
                CloseButtonText = cancelLabel,
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = ElementTheme.Dark
            };
            dlg.PreviewKeyDown += (_, e) =>
            {
                if (IsCtrlDown()) return;
                if (e.Key == VirtualKey.Y)
                {
                    shortcutChoice = TabCloseSaveChoice.Yes;
                    e.Handled = true;
                    dlg.Hide();
                }
                else if (e.Key == VirtualKey.N)
                {
                    shortcutChoice = TabCloseSaveChoice.No;
                    e.Handled = true;
                    dlg.Hide();
                }
                else if (e.Key is VirtualKey.C or VirtualKey.Escape)
                {
                    shortcutChoice = TabCloseSaveChoice.Cancel;
                    e.Handled = true;
                    dlg.Hide();
                }
            };
            var res = await ShowDialogSerializedAsync(dlg);
            if (shortcutChoice.HasValue)
                return shortcutChoice.Value;
            return res switch
            {
                ContentDialogResult.Primary => TabCloseSaveChoice.Yes,
                ContentDialogResult.Secondary => TabCloseSaveChoice.No,
                _ => TabCloseSaveChoice.Cancel
            };
        }

        // 複数閉じ時は「すべていいえ(L)」を含む 4 ボタン構成
        TabCloseSaveChoice choice = TabCloseSaveChoice.Cancel;
        ContentDialog? multiDlg = null;

        var btnYes = new Button
        {
            Content = yesLabel,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
            Foreground = new SolidColorBrush(Colors.White),
            MinWidth = 84
        };
        var btnNo = new Button { Content = noLabel, MinWidth = 84 };
        var btnNoAll = new Button { Content = noToAllLabel, MinWidth = 104 };
        var btnCancel = new Button { Content = cancelLabel, MinWidth = 84 };

        btnYes.Click += (_, _) => { choice = TabCloseSaveChoice.Yes; multiDlg?.Hide(); };
        btnNo.Click += (_, _) => { choice = TabCloseSaveChoice.No; multiDlg?.Hide(); };
        btnNoAll.Click += (_, _) => { choice = TabCloseSaveChoice.NoToAll; multiDlg?.Hide(); };
        btnCancel.Click += (_, _) => { choice = TabCloseSaveChoice.Cancel; multiDlg?.Hide(); };

        multiDlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = loc.Get("Dlg_CloseTabSaveTitle"),
            RequestedTheme = ElementTheme.Dark,
            Content = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = loc.Format("Dlg_CloseTabSavePromptFmt", tabTitle), TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { btnYes, btnNo, btnNoAll, btnCancel }
                    }
                }
            }
        };
        multiDlg.Opened += (_, _) => btnYes.Focus(FocusState.Programmatic);
        multiDlg.PreviewKeyDown += (_, e) =>
        {
            if (IsCtrlDown()) return;
            if (e.Key == VirtualKey.Y)
            {
                choice = TabCloseSaveChoice.Yes;
                e.Handled = true;
                multiDlg.Hide();
            }
            else if (e.Key == VirtualKey.N)
            {
                choice = TabCloseSaveChoice.No;
                e.Handled = true;
                multiDlg.Hide();
            }
            else if (e.Key == VirtualKey.L)
            {
                choice = TabCloseSaveChoice.NoToAll;
                e.Handled = true;
                multiDlg.Hide();
            }
            else if (e.Key is VirtualKey.C or VirtualKey.Escape)
            {
                choice = TabCloseSaveChoice.Cancel;
                e.Handled = true;
                multiDlg.Hide();
            }
        };

        await ShowDialogSerializedAsync(multiDlg);
        return choice;
    }

    // §5.3 IPフィルタダイアログ (420x480, 1秒リアルタイム更新, 排他/複数選択)
    public static async Task<List<string>?> ShowIpFilterDialogAsync(XamlRoot xamlRoot, ConnectionsViewModel connVm)
    {
        var loc = LocalizationService.Instance;
        var checkedIps = new HashSet<string>(connVm.SelectedSourceIps, StringComparer.OrdinalIgnoreCase);
        var knownIps = new List<string>();
        string searchQuery = "";

        var searchBox = new TextBox { PlaceholderText = "IP..." };
        var listPanel = new StackPanel { Spacing = 4 };
        var scrollViewer = new ScrollViewer { Height = 290, Content = listPanel };

        var allCheckBox = new CheckBox
        {
            Content = loc.Get("Conn_IpAll"),
            IsChecked = checkedIps.Count == 0,
            FontWeight = FontWeights.SemiBold
        };

        bool suppressEvents = false;

        void ApplyRowHighlight(Border rowBorder, CheckBox cb, bool isChecked)
        {
            rowBorder.Background = isChecked
                ? new SolidColorBrush(Color.FromArgb(255, 0x1C, 0x33, 0x47))
                : new SolidColorBrush(Colors.Transparent);
            rowBorder.BorderBrush = isChecked
                ? new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3))
                : new SolidColorBrush(Colors.Transparent);
            cb.Foreground = isChecked
                ? new SolidColorBrush(Color.FromArgb(255, 0x66, 0xC2, 0xFF))
                : new SolidColorBrush(Color.FromArgb(255, 0xE6, 0xE6, 0xE6));
            cb.FontWeight = isChecked ? FontWeights.SemiBold : FontWeights.Normal;
        }

        var allRowBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 2, 6, 2),
            Child = allCheckBox
        };

        void RebuildRows()
        {
            double prevScroll = scrollViewer.VerticalOffset;
            suppressEvents = true;
            try
            {
                listPanel.Children.Clear();
                allCheckBox.IsChecked = checkedIps.Count == 0;
                ApplyRowHighlight(allRowBorder, allCheckBox, checkedIps.Count == 0);
                listPanel.Children.Add(allRowBorder);
                listPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
                    Margin = new Thickness(0, 2, 0, 2)
                });

                foreach (var ip in knownIps)
                {
                    if (!string.IsNullOrWhiteSpace(searchQuery) && !ip.Contains(searchQuery, StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool isChk = checkedIps.Contains(ip);
                    var cb = new CheckBox { Content = ip, IsChecked = isChk };
                    var rowBorder = new Border
                    {
                        CornerRadius = new CornerRadius(4),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(6, 2, 6, 2),
                        Child = cb
                    };
                    ApplyRowHighlight(rowBorder, cb, isChk);

                    string capturedIp = ip;
                    cb.Checked += (_, _) =>
                    {
                        if (suppressEvents) return;
                        checkedIps.Add(capturedIp);
                        suppressEvents = true;
                        allCheckBox.IsChecked = false;
                        ApplyRowHighlight(allRowBorder, allCheckBox, false);
                        ApplyRowHighlight(rowBorder, cb, true);
                        suppressEvents = false;
                    };
                    cb.Unchecked += (_, _) =>
                    {
                        if (suppressEvents) return;
                        checkedIps.Remove(capturedIp);
                        ApplyRowHighlight(rowBorder, cb, false);
                        if (checkedIps.Count == 0)
                        {
                            suppressEvents = true;
                            allCheckBox.IsChecked = true;
                            ApplyRowHighlight(allRowBorder, allCheckBox, true);
                            suppressEvents = false;
                        }
                    };

                    listPanel.Children.Add(rowBorder);
                }
            }
            finally
            {
                suppressEvents = false;
            }

            if (prevScroll > 0)
                scrollViewer.ChangeView(null, prevScroll, null, true);
        }

        allCheckBox.Checked += (_, _) =>
        {
            if (suppressEvents) return;
            checkedIps.Clear();
            RebuildRows();
        };
        allCheckBox.Unchecked += (_, _) =>
        {
            if (suppressEvents) return;
            if (checkedIps.Count == 0)
            {
                suppressEvents = true;
                allCheckBox.IsChecked = true;
                suppressEvents = false;
            }
        };

        void SyncLatestIps()
        {
            var latest = connVm.GetCurrentDistinctSourceIps();
            foreach (var ip in checkedIps)
            {
                if (!latest.Contains(ip, StringComparer.OrdinalIgnoreCase))
                    latest.Add(ip);
            }

            if (!latest.SequenceEqual(knownIps, StringComparer.OrdinalIgnoreCase))
            {
                knownIps = latest;
                RebuildRows();
            }
        }

        searchBox.TextChanged += (_, _) =>
        {
            searchQuery = searchBox.Text.Trim();
            RebuildRows();
        };

        SyncLatestIps();

        var timer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => SyncLatestIps();
        timer.Start();

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = loc.Get("Conn_IpDlg_Title"),
            RequestedTheme = ElementTheme.Dark,
            PrimaryButtonText = loc.Get("Conn_IpDlg_Confirm"),
            CloseButtonText = loc.Get("Tg_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Width = 370,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = loc.Get("Conn_IpDlg_Prompt"), TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                    searchBox,
                    new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(255, 0x25, 0x25, 0x26)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(8),
                        Child = scrollViewer
                    }
                }
            }
        };

        try
        {
            var result = await ShowDialogSerializedAsync(dlg);
            return result == ContentDialogResult.Primary ? [.. checkedIps] : null;
        }
        finally
        {
            timer.Stop();
        }
    }

    // §5.4 コネクション列カスタマイズダイアログ (2ペイン + D&D + +/-ボタン)
    public static async Task<List<string>?> ShowConnectionColumnsDialogAsync(
        XamlRoot xamlRoot,
        IReadOnlyList<string> currentActiveKeys,
        Action<List<string>>? onApply = null)
    {
        var loc = LocalizationService.Instance;
        var activeKeys = currentActiveKeys.ToList();
        var allKeys = ConnectionsViewModel.AllColumnDefs.Select(d => d.Key).ToList();

        var activeHeader = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 13 };
        var availHeader = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 13 };
        var dragOverlayCanvas = new Canvas { IsHitTestVisible = false };
        var activePanel = new StackPanel { Spacing = 6, MinHeight = 320, Background = new SolidColorBrush(Colors.Transparent) };
        var availPanel = new StackPanel { Spacing = 6, MinHeight = 320, Background = new SolidColorBrush(Colors.Transparent) };

        string? draggingKey = null;

        void RebuildPanes()
        {
            activeHeader.Text = $"{loc.Get("Conn_Dlg_Enabled")} ({activeKeys.Count})";
            availHeader.Text = $"{loc.Get("Conn_Dlg_Available")} ({allKeys.Count - activeKeys.Count})";

            activePanel.Children.Clear();
            availPanel.Children.Clear();

            Border CreatePillCard(string key, bool isEnabledPane)
            {
                var def = ConnectionsViewModel.AllColumnDefs.First(d => d.Key == key);
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var grip = new TextBlock
                {
                    Text = "=",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0x8A, 0x8A, 0x8A)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 8, 0)
                };
                var label = new TextBlock
                {
                    Text = loc.Get(def.LocKey),
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12
                };
                var actionBtn = new Button
                {
                    Content = isEnabledPane ? "×" : "+",
                    Padding = new Thickness(7, 1, 7, 1),
                    FontSize = 12,
                    IsEnabled = !isEnabledPane || activeKeys.Count > 1
                };
                actionBtn.Click += (_, _) =>
                {
                    if (isEnabledPane)
                    {
                        if (activeKeys.Count > 1)
                        {
                            activeKeys.Remove(key);
                            RebuildPanes();
                        }
                    }
                    else
                    {
                        if (!activeKeys.Contains(key))
                        {
                            activeKeys.Add(key);
                            RebuildPanes();
                        }
                    }
                };

                Grid.SetColumn(grip, 0);
                Grid.SetColumn(label, 1);
                Grid.SetColumn(actionBtn, 2);
                grid.Children.Add(grip);
                grid.Children.Add(label);
                grid.Children.Add(actionBtn);

                DragCursorHelper.SetArrowCursor(actionBtn);

                var normalBg = new SolidColorBrush(Color.FromArgb(255, 0x2D, 0x2D, 0x30));
                var normalBorder = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46));
                var draggingBg = new SolidColorBrush(Color.FromArgb(255, 0x2C, 0x2F, 0x38));
                var draggingBorder = new SolidColorBrush(Color.FromArgb(255, 0x37, 0x94, 0xFF));

                var pill = new Border
                {
                    CornerRadius = new CornerRadius(14),
                    Padding = new Thickness(8, 4, 6, 4),
                    Background = normalBg,
                    BorderBrush = normalBorder,
                    BorderThickness = new Thickness(1),
                    Tag = key,
                    CanDrag = !isEnabledPane,
                    AllowDrop = !isEnabledPane,
                    Child = grid
                };

                DragCursorHelper.AttachGrabCursor(pill);

                if (isEnabledPane)
                {
                    // アクティブ列ペイン: Pointer 追跡 + GPU Composition でゼロ遅延・60/120fps 並び替え
                    uint? dragPointerId = null;
                    int dragStartIdx = -1;
                    int dragTargetIdx = -1;
                    double dragStartY = 0;
                    double itemStride = 36;
                    bool isDraggingPill = false;

                    void AnimateOtherPills(int targetIdx)
                    {
                        int count = activePanel.Children.Count;
                        float stride = (float)itemStride;
                        for (int i = 0; i < count; i++)
                        {
                            if (i == dragStartIdx) continue;
                            if (activePanel.Children[i] is not UIElement elem) continue;
                            float targetY = 0f;
                            if (dragStartIdx < targetIdx && i > dragStartIdx && i <= targetIdx)
                                targetY = -stride;
                            else if (dragStartIdx > targetIdx && i >= targetIdx && i < dragStartIdx)
                                targetY = stride;

                            var v = ElementCompositionPreview.GetElementVisual(elem);
                            var c = v.Compositor;
                            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
                            var anim = c.CreateScalarKeyFrameAnimation();
                            anim.InsertKeyFrame(1.0f, targetY, ease);
                            anim.Duration = TimeSpan.FromMilliseconds(180);
                            v.StartAnimation("Translation.Y", anim);
                        }
                    }

                    void FinishPillDrag(Pointer? pointer)
                    {
                        if (pointer is not null) pill.ReleasePointerCapture(pointer);
                        bool wasDragging = isDraggingPill;
                        int startIdx = dragStartIdx;
                        int targetIdx = dragTargetIdx;
                        float stride = (float)itemStride;

                        dragPointerId = null;
                        dragStartIdx = -1;
                        dragTargetIdx = -1;
                        isDraggingPill = false;

                        if (!wasDragging) return;

                        var v = ElementCompositionPreview.GetElementVisual(pill);
                        var c = v.Compositor;
                        var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
                        float finalY = (targetIdx - startIdx) * stride;
                        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);

                        var settleAnim = c.CreateScalarKeyFrameAnimation();
                        settleAnim.InsertKeyFrame(1.0f, finalY, ease);
                        settleAnim.Duration = TimeSpan.FromMilliseconds(150);
                        v.StartAnimation("Translation.Y", settleAnim);

                        var scaleAnim = c.CreateVector3KeyFrameAnimation();
                        scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);
                        scaleAnim.Duration = TimeSpan.FromMilliseconds(150);
                        v.StartAnimation("Scale", scaleAnim);

                        batch.Completed += (_, _) =>
                        {
                            pill.DispatcherQueue.TryEnqueue(() =>
                            {
                                pill.Background = normalBg;
                                pill.BorderBrush = normalBorder;
                                if (startIdx >= 0 && targetIdx >= 0 && startIdx != targetIdx
                                    && startIdx < activeKeys.Count && targetIdx < activeKeys.Count)
                                {
                                    string moved = activeKeys[startIdx];
                                    activeKeys.RemoveAt(startIdx);
                                    activeKeys.Insert(targetIdx, moved);
                                }
                                RebuildPanes();
                            });
                        };
                        batch.End();
                    }

                    pill.PointerPressed += (_, e) =>
                    {
                        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
                        if (e.OriginalSource is DependencyObject src)
                        {
                            var cur = src;
                            while (cur is not null)
                            {
                                if (cur is Button) return;
                                cur = VisualTreeHelper.GetParent(cur);
                            }
                        }
                        dragStartIdx = activeKeys.IndexOf(key);
                        if (dragStartIdx < 0) return;

                        dragPointerId = e.Pointer.PointerId;
                        dragTargetIdx = dragStartIdx;
                        dragStartY = e.GetCurrentPoint(activePanel).Position.Y;
                        itemStride = (pill.ActualHeight > 10 ? pill.ActualHeight : 30) + activePanel.Spacing;
                        isDraggingPill = false;
                        pill.CapturePointer(e.Pointer);
                        e.Handled = true;
                    };

                    pill.PointerMoved += (_, e) =>
                    {
                        if (dragPointerId != e.Pointer.PointerId) return;
                        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
                        {
                            FinishPillDrag(e.Pointer);
                            return;
                        }

                        double deltaY = e.GetCurrentPoint(activePanel).Position.Y - dragStartY;
                        if (!isDraggingPill)
                        {
                            if (Math.Abs(deltaY) < 4) return;
                            isDraggingPill = true;
                            for (int i = 0; i < activePanel.Children.Count; i++)
                            {
                                var el = activePanel.Children[i];
                                ElementCompositionPreview.SetIsTranslationEnabled(el, true);
                                ElementCompositionPreview.GetElementVisual(el).Properties.InsertVector3("Translation", Vector3.Zero);
                                Canvas.SetZIndex(el, i == dragStartIdx ? 100 : 0);
                            }
                            pill.Background = draggingBg;
                            pill.BorderBrush = draggingBorder;
                            var pv = ElementCompositionPreview.GetElementVisual(pill);
                            pv.CenterPoint = new Vector3((float)pill.ActualWidth / 2f, (float)pill.ActualHeight / 2f, 0f);
                            var pc = pv.Compositor;
                            var ease = pc.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
                            var scaleAnim = pc.CreateVector3KeyFrameAnimation();
                            scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.02f, 1.02f, 1.0f), ease);
                            scaleAnim.Duration = TimeSpan.FromMilliseconds(150);
                            pv.StartAnimation("Scale", scaleAnim);
                        }

                        int count = activePanel.Children.Count;
                        float clamped = (float)Math.Clamp(deltaY, -dragStartIdx * itemStride - 6, (count - 1 - dragStartIdx) * itemStride + 6);
                        var dragV = ElementCompositionPreview.GetElementVisual(pill);
                        dragV.StopAnimation("Translation.Y");
                        dragV.Properties.InsertVector3("Translation", new Vector3(0f, clamped, 0f));

                        int newTarget = Math.Clamp(dragStartIdx + (int)Math.Round(deltaY / itemStride), 0, count - 1);
                        if (newTarget != dragTargetIdx)
                        {
                            dragTargetIdx = newTarget;
                            AnimateOtherPills(newTarget);
                        }
                        e.Handled = true;
                    };

                    pill.PointerReleased += (_, e) =>
                    {
                        if (dragPointerId == e.Pointer.PointerId)
                        {
                            FinishPillDrag(e.Pointer);
                            e.Handled = true;
                        }
                    };

                    pill.PointerCaptureLost += (_, e) =>
                    {
                        if (dragPointerId == e.Pointer.PointerId)
                            FinishPillDrag(null);
                    };
                }
                else
                {
                    // 利用可能列ペイン: オーバーレイ Canvas 上のフローティングカードで ScrollViewer クリップを回避
                    uint? dragPointerId = null;
                    double dragStartX = 0;
                    double dragStartY = 0;
                    double ghostBaseX = 0;
                    double ghostBaseY = 0;
                    Border? floatingGhost = null;
                    bool isDraggingAvail = false;
                    int insertPreviewIdx = -1;

                    void AnimateActiveGap(int insertIdx)
                    {
                        float stride = (float)((pill.ActualHeight > 10 ? pill.ActualHeight : 30) + activePanel.Spacing);
                        for (int i = 0; i < activePanel.Children.Count; i++)
                        {
                            if (activePanel.Children[i] is not UIElement el) continue;
                            ElementCompositionPreview.SetIsTranslationEnabled(el, true);
                            float targetY = (insertIdx >= 0 && i >= insertIdx) ? stride : 0f;
                            var v = ElementCompositionPreview.GetElementVisual(el);
                            var c = v.Compositor;
                            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
                            var anim = c.CreateScalarKeyFrameAnimation();
                            anim.InsertKeyFrame(1.0f, targetY, ease);
                            anim.Duration = TimeSpan.FromMilliseconds(180);
                            v.StartAnimation("Translation.Y", anim);
                        }
                    }

                    void ResetAvailVisual()
                    {
                        pill.Opacity = 1.0;
                        if (floatingGhost is not null)
                        {
                            dragOverlayCanvas.Children.Remove(floatingGhost);
                            floatingGhost = null;
                        }
                        AnimateActiveGap(-1);
                    }

                    pill.PointerPressed += (_, e) =>
                    {
                        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
                        if (e.OriginalSource is DependencyObject src)
                        {
                            var cur = src;
                            while (cur is not null)
                            {
                                if (cur is Button) return;
                                cur = VisualTreeHelper.GetParent(cur);
                            }
                        }

                        dragPointerId = e.Pointer.PointerId;
                        var pos = e.GetCurrentPoint(dragOverlayCanvas).Position;
                        dragStartX = pos.X;
                        dragStartY = pos.Y;
                        isDraggingAvail = false;
                        insertPreviewIdx = -1;
                        pill.CapturePointer(e.Pointer);
                        e.Handled = true;
                    };

                    pill.PointerMoved += (_, e) =>
                    {
                        if (dragPointerId != e.Pointer.PointerId) return;
                        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
                        {
                            pill.ReleasePointerCapture(e.Pointer);
                            dragPointerId = null;
                            isDraggingAvail = false;
                            ResetAvailVisual();
                            return;
                        }

                        var pos = e.GetCurrentPoint(dragOverlayCanvas).Position;
                        double dx = pos.X - dragStartX;
                        double dy = pos.Y - dragStartY;

                        if (!isDraggingAvail)
                        {
                            if (Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return;
                            isDraggingAvail = true;
                            pill.Opacity = 0.25;

                            var origin = pill.TransformToVisual(dragOverlayCanvas).TransformPoint(new Windows.Foundation.Point(0, 0));
                            ghostBaseX = origin.X;
                            ghostBaseY = origin.Y;

                            floatingGhost = new Border
                            {
                                Width = pill.ActualWidth,
                                Height = pill.ActualHeight,
                                CornerRadius = new CornerRadius(14),
                                Padding = new Thickness(12, 4, 12, 4),
                                Background = draggingBg,
                                BorderBrush = draggingBorder,
                                BorderThickness = new Thickness(1),
                                Child = new TextBlock
                                {
                                    Text = label.Text,
                                    FontSize = 12,
                                    VerticalAlignment = VerticalAlignment.Center
                                }
                            };
                            Canvas.SetLeft(floatingGhost, ghostBaseX);
                            Canvas.SetTop(floatingGhost, ghostBaseY);
                            dragOverlayCanvas.Children.Add(floatingGhost);
                            ElementCompositionPreview.SetIsTranslationEnabled(floatingGhost, true);

                            var gv = ElementCompositionPreview.GetElementVisual(floatingGhost);
                            gv.CenterPoint = new Vector3((float)pill.ActualWidth / 2f, (float)pill.ActualHeight / 2f, 0f);
                            var gc = gv.Compositor;
                            var ease = gc.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
                            var scaleAnim = gc.CreateVector3KeyFrameAnimation();
                            scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.02f, 1.02f, 1.0f), ease);
                            scaleAnim.Duration = TimeSpan.FromMilliseconds(150);
                            gv.StartAnimation("Scale", scaleAnim);
                        }

                        if (floatingGhost is not null)
                        {
                            var dragV = ElementCompositionPreview.GetElementVisual(floatingGhost);
                            dragV.Properties.InsertVector3("Translation", new Vector3((float)dx, (float)dy, 0f));
                        }

                        // 左ペイン（アクティブ）上に入ったら挿入位置の隙間をリアルタイムに開ける
                        var ptInActive = e.GetCurrentPoint(activePanel).Position;
                        double stride = (pill.ActualHeight > 10 ? pill.ActualHeight : 30) + activePanel.Spacing;
                        int newInsert = -1;
                        if (ptInActive.X <= activePanel.ActualWidth + 16 && ptInActive.X >= -24)
                        {
                            newInsert = Math.Clamp((int)Math.Round(ptInActive.Y / stride), 0, activeKeys.Count);
                        }

                        if (newInsert != insertPreviewIdx)
                        {
                            insertPreviewIdx = newInsert;
                            AnimateActiveGap(newInsert);
                        }

                        e.Handled = true;
                    };

                    void CompleteAvailDrag(Pointer? pointer)
                    {
                        if (pointer is not null) pill.ReleasePointerCapture(pointer);
                        bool wasDragging = isDraggingAvail;
                        int targetInsert = insertPreviewIdx;
                        dragPointerId = null;
                        isDraggingAvail = false;
                        insertPreviewIdx = -1;

                        ResetAvailVisual();

                        if (wasDragging && targetInsert >= 0 && !activeKeys.Contains(key))
                        {
                            activeKeys.Insert(Math.Clamp(targetInsert, 0, activeKeys.Count), key);
                            RebuildPanes();
                        }
                    }

                    pill.PointerReleased += (_, e) =>
                    {
                        if (dragPointerId == e.Pointer.PointerId)
                        {
                            CompleteAvailDrag(e.Pointer);
                            e.Handled = true;
                        }
                    };

                    pill.PointerCaptureLost += (_, e) =>
                    {
                        if (dragPointerId == e.Pointer.PointerId)
                            CompleteAvailDrag(null);
                    };
                }

                return pill;
            }

            foreach (var k in activeKeys)
                activePanel.Children.Add(CreatePillCard(k, isEnabledPane: true));

            foreach (var k in allKeys.Where(k => !activeKeys.Contains(k)))
                availPanel.Children.Add(CreatePillCard(k, isEnabledPane: false));
        }

        activePanel.ChildrenTransitions =
        [
            new RepositionThemeTransition()
        ];
        availPanel.ChildrenTransitions =
        [
            new RepositionThemeTransition()
        ];

        activePanel.AllowDrop = true;
        activePanel.DragOver += (_, e) => e.AcceptedOperation = DataPackageOperation.Move;
        activePanel.Drop += (_, _) =>
        {
            if (!string.IsNullOrEmpty(draggingKey) && !activeKeys.Contains(draggingKey))
            {
                activeKeys.Add(draggingKey);
                draggingKey = null;
                RebuildPanes();
            }
        };

        availPanel.AllowDrop = true;
        availPanel.DragOver += (_, e) => e.AcceptedOperation = DataPackageOperation.Move;
        availPanel.Drop += (_, _) =>
        {
            if (!string.IsNullOrEmpty(draggingKey) && activeKeys.Count > 1 && activeKeys.Remove(draggingKey))
            {
                draggingKey = null;
                RebuildPanes();
            }
        };

        RebuildPanes();

        var columnsGrid = new Grid { ColumnSpacing = 12 };
        columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftBox = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                activeHeader,
                new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x25, 0x25, 0x26)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6),
                    Child = new ScrollViewer { Height = 350, Content = activePanel }
                }
            }
        };

        var rightBox = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                availHeader,
                new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x25, 0x25, 0x26)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6),
                    Child = new ScrollViewer { Height = 350, Content = availPanel }
                }
            }
        };

        Grid.SetColumn(leftBox, 0);
        Grid.SetColumn(rightBox, 1);
        columnsGrid.Children.Add(leftBox);
        columnsGrid.Children.Add(rightBox);

        bool saved = false;
        ContentDialog? dlg = null;

        var btnApply = new Button { Content = loc.Get("Conn_Dlg_Apply"), MinWidth = 84 };
        var btnSave = new Button
        {
            Content = loc.Get("Conn_Dlg_Save"),
            Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
            Foreground = new SolidColorBrush(Colors.White),
            MinWidth = 84
        };
        btnSave.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Color.FromArgb(255, 0x11, 0x77, 0xBB));
        btnSave.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Color.FromArgb(255, 0x09, 0x4B, 0x78));
        btnSave.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(Colors.White);
        btnSave.Resources["ButtonForegroundPressed"] = new SolidColorBrush(Colors.White);

        var btnReset = new Button { Content = loc.Get("Conn_Dlg_Reset"), MinWidth = 96 };
        var btnCancel = new Button { Content = loc.Get("Tg_BtnCancel"), MinWidth = 88 };

        btnApply.Click += (_, _) => onApply?.Invoke([.. activeKeys]);
        btnSave.Click += (_, _) => { saved = true; dlg?.Hide(); };
        btnReset.Click += (_, _) =>
        {
            activeKeys.Clear();
            activeKeys.AddRange(AppSettings.DefaultConnectionColumns);
            RebuildPanes();
        };
        btnCancel.Click += (_, _) => { saved = false; dlg?.Hide(); };

        var buttonBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { btnApply, btnSave, btnReset, btnCancel }
        };

        var columnsHost = new Grid();
        columnsHost.Children.Add(columnsGrid);
        columnsHost.Children.Add(dragOverlayCanvas);

        dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = loc.Get("Conn_Dlg_Title"),
            RequestedTheme = ElementTheme.Dark,
            Content = new StackPanel
            {
                Width = 490,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = loc.Get("Conn_Dlg_CustomCols"), FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = loc.Get("Conn_Dlg_Hint"), Foreground = new SolidColorBrush(Color.FromArgb(255, 0x8A, 0x8A, 0x8A)), FontSize = 12, TextWrapping = TextWrapping.Wrap },
                    columnsHost,
                    buttonBar
                }
            }
        };

        dlg.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Escape)
            {
                saved = false;
                dlg.Hide();
            }
        };

        await ShowDialogSerializedAsync(dlg);
        return saved ? activeKeys : null;
    }

    // §3.4.5 Telegram 初期設定ダイアログ
    public static async Task<TelegramConfig?> ShowTelegramSetupDialogAsync(XamlRoot xamlRoot)
    {
        var loc = LocalizationService.Instance;
        var apiIdBox = new TextBox { PlaceholderText = loc.Get("Tg_ApiIdHint") };
        var apiHashBox = new TextBox { PlaceholderText = loc.Get("Tg_ApiHashHint") };
        var phoneBox = new TextBox { PlaceholderText = loc.Get("Tg_PhoneHint") };
        var errText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF4, 0x47, 0x47)),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = loc.Get("Tg_SetupTitle"),
            RequestedTheme = ElementTheme.Dark,
            PrimaryButtonText = loc.Get("Tg_BtnSaveStart"),
            CloseButtonText = loc.Get("Tg_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Width = 400,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = loc.Get("Tg_ApiIdLabel") }, apiIdBox,
                    new TextBlock { Text = loc.Get("Tg_ApiHashLabel") }, apiHashBox,
                    new TextBlock { Text = loc.Get("Tg_PhoneLabel") }, phoneBox,
                    errText
                }
            }
        };

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(apiIdBox.Text)
                || string.IsNullOrWhiteSpace(apiHashBox.Text)
                || string.IsNullOrWhiteSpace(phoneBox.Text))
            {
                errText.Text = loc.Get("Tg_FillAllFields");
                errText.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };

        var res = await ShowDialogSerializedAsync(dlg);
        if (res != ContentDialogResult.Primary) return null;

        return new TelegramConfig
        {
            ApiId = apiIdBox.Text.Trim(),
            ApiHash = apiHashBox.Text.Trim(),
            Phone = phoneBox.Text.Trim()
        };
    }

    // SSH 接続認証情報の初回設定ダイアログ
    public static async Task<SshConfig?> ShowSshSetupDialogAsync(XamlRoot xamlRoot, SshConfig? initial = null)
    {
        var loc = LocalizationService.Instance;
        var userBox = new TextBox
        {
            PlaceholderText = loc.Get("Ssh_UserHint"),
            Text = initial?.Username ?? ""
        };
        var passBox = new PasswordBox
        {
            PlaceholderText = loc.Get("Ssh_PasswordHint"),
            Password = initial?.Password ?? ""
        };
        var errText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF4, 0x47, 0x47)),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = loc.Get("Ssh_SetupTitle"),
            RequestedTheme = ElementTheme.Dark,
            PrimaryButtonText = loc.Get("Ssh_BtnSave"),
            CloseButtonText = loc.Get("Tg_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Width = 400,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = loc.Get("Ssh_SetupPrompt"), TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                    new TextBlock { Text = loc.Get("Ssh_UserLabel") }, userBox,
                    new TextBlock { Text = loc.Get("Ssh_PasswordLabel") }, passBox,
                    errText
                }
            }
        };

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(userBox.Text) || string.IsNullOrEmpty(passBox.Password))
            {
                errText.Text = loc.Get("Ssh_FillAllFields");
                errText.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };

        var res = await ShowDialogSerializedAsync(dlg);
        if (res != ContentDialogResult.Primary) return null;

        return new SshConfig
        {
            Username = userBox.Text.Trim(),
            Password = passBox.Password
        };
    }

    // §3.6 YouTube Cookie WebView2 ログイン + cookies.txt インポートウィンドウ
    public static Task<bool> ShowYouTubeCookieLoginWindowAsync(Window ownerWindow)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerWindow.DispatcherQueue.TryEnqueue(() =>
        {
            var loc = LocalizationService.Instance;

            var win = new Window { Title = loc.Get("YtCookie_WinTitle") };
        var root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x1E, 0x1E)),
            Padding = new Thickness(12)
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var guideText = new TextBlock
        {
            Text = loc.Get("YtCookie_Guide"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 6)
        };

        var statusText = new TextBlock
        {
            Text = loc.Get("YtCookie_StatusLoading"),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9C, 0xDC, 0xFE)),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 6)
        };

        var webView = new WebView2();
        var btnSignIn = new Button { Content = loc.Get("YtCookie_BtnSignIn") };
        var btnOpenBrowser = new Button { Content = loc.Get("YtCookie_BtnOpenBrowser") };
        var btnImportFile = new Button { Content = loc.Get("YtCookie_BtnImportFile") };
        var btnCancel = new Button { Content = loc.Get("Tg_BtnCancel") };
        var btnSave = new Button
        {
            Content = loc.Get("YtCookie_BtnSave"),
            Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
            Foreground = new SolidColorBrush(Colors.White)
        };

        var bottomBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { btnSignIn, btnOpenBrowser, btnImportFile, btnCancel, btnSave }
        };

        Grid.SetRow(guideText, 0);
        Grid.SetRow(statusText, 1);
        Grid.SetRow(webView, 2);
        Grid.SetRow(bottomBar, 3);
        root.Children.Add(guideText);
        root.Children.Add(statusText);
        root.Children.Add(webView);
        root.Children.Add(bottomBar);

        win.Content = root;
        DarkWindowHelper.InitializeDarkWindow(win, root, 1020, 720, ownerWindow);

        var pollTimer = win.DispatcherQueue.CreateTimer();
        pollTimer.Interval = TimeSpan.FromMilliseconds(1500);

        async Task<List<(string Domain, string Path, bool Secure, long ExpiresUnix, string Name, string Value)>> ExtractCookiesAsync()
        {
            var result = new List<(string, string, bool, long, string, string)>();
            if (webView.CoreWebView2 is null) return result;
            var list = await webView.CoreWebView2.CookieManager.GetCookiesAsync("https://www.youtube.com");
            foreach (var c in list)
            {
                long exp = c.Expires > 0 ? (long)c.Expires : 0L;
                result.Add((c.Domain, c.Path, c.IsSecure, exp, c.Name, c.Value));
            }
            return result;
        }

        pollTimer.Tick += async (_, _) =>
        {
            try
            {
                var raw = await ExtractCookiesAsync();
                bool hasLogin = raw.Any(c =>
                    !string.IsNullOrEmpty(c.Value)
                    && c.Name is "LOGIN_INFO" or "SID" or "__Secure-1PSID" or "__Secure-3PSID");
                if (hasLogin)
                {
                    statusText.Text = loc.Get("YtCookie_StatusLoggedIn");
                    statusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0x4E, 0xC9, 0xB0));
                }
            }
            catch { }
        };

        btnSignIn.Click += (_, _) =>
        {
            webView.Source = new Uri("https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F");
        };

        btnOpenBrowser.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://www.youtube.com/") { UseShellExecute = true });
                statusText.Text = loc.Get("YtCookie_StatusBrowserOpened");
            }
            catch { }
        };

        btnImportFile.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".txt");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(win));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var parsed = YouTubeSpeedService.LoadNetscapeCookies(file.Path);
            if (parsed.Count == 0)
            {
                statusText.Text = loc.Get("YtCookie_ImportInvalid");
                return;
            }

            var tuples = parsed.Select(c => (
                c.Domain,
                c.Path,
                c.Secure,
                c.Expires > DateTime.MinValue ? new DateTimeOffset(c.Expires).ToUnixTimeSeconds() : 0L,
                c.Name,
                c.Value));
            if (YouTubeSpeedService.SaveNetscapeCookies(tuples))
            {
                tcs.TrySetResult(true);
                win.Close();
            }
        };

        btnSave.Click += async (_, _) =>
        {
            var raw = await ExtractCookiesAsync();
            if (YouTubeSpeedService.SaveNetscapeCookies(raw))
            {
                tcs.TrySetResult(true);
                win.Close();
            }
            else
            {
                statusText.Text = loc.Get("YtCookie_SaveFailed");
            }
        };

        btnCancel.Click += (_, _) =>
        {
            tcs.TrySetResult(false);
            win.Close();
        };

        win.Closed += (_, _) =>
        {
            pollTimer.Stop();
            tcs.TrySetResult(false);
        };

        root.Loaded += async (_, _) =>
        {
            try
            {
                var env = await CreateYouTubeWebViewEnvironmentAsync();
                await webView.EnsureCoreWebView2Async(env);
                webView.CoreWebView2.Navigate("https://www.youtube.com/");
                statusText.Text = loc.Get("YtCookie_StatusWaitingLogin");
                pollTimer.Start();
            }
            catch (Exception ex)
            {
                statusText.Text = $"{loc.Get("YtCookie_InitFailed")}: {ex.Message}";
            }
        };

        win.Activate();
        });
        return tcs.Task;
    }

    private static readonly Lock YouTubeEnvLock = new();
    private static Task<CoreWebView2Environment>? _cachedYouTubeWebViewEnvTask;
    private static string? _cachedYouTubeWebViewProxyHost;
    private static string? _initialYouTubeWebViewProxyHost;

    internal static Task<CoreWebView2Environment> CreateYouTubeWebViewEnvironmentAsync()
    {
        string proxyHost = LocalMihomoService.ActiveProxyHost;
        lock (YouTubeEnvLock)
        {
            if (_cachedYouTubeWebViewEnvTask is { IsFaulted: false, IsCanceled: false }
                && string.Equals(_cachedYouTubeWebViewProxyHost, proxyHost, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedYouTubeWebViewEnvTask;
            }

            // 初回起動時のプロキシホストでは既存のログイン済みプロファイルをそのまま維持し、
            // 同一プロセス内でホスト切替が発生した場合のみ別フォルダを使用して --proxy-server 変更を確実に反映する
            _initialYouTubeWebViewProxyHost ??= proxyHost;
            string profileDir = string.Equals(_initialYouTubeWebViewProxyHost, proxyHost, StringComparison.OrdinalIgnoreCase)
                ? AppPaths.YouTubeWebViewProfileDir
                : Path.Combine(AppPaths.ToolsDir, $"yt_webview_profile_{proxyHost.Replace('.', '_').Replace(':', '_')}");
            Directory.CreateDirectory(profileDir);

            var opts = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    $"--proxy-server=\"http://{proxyHost}:{LocalMihomoService.SerialMixedPort}\" --autoplay-policy=no-user-gesture-required --disable-quic"
            };
            _cachedYouTubeWebViewProxyHost = proxyHost;
            _cachedYouTubeWebViewEnvTask = CoreWebView2Environment
                .CreateWithOptionsAsync(null, profileDir, opts)
                .AsTask();
            return _cachedYouTubeWebViewEnvTask;
        }
    }

    internal static readonly SemaphoreSlim YouTubeWebViewLock = new(1, 1);

    /// <summary>1 測定セッション中ずっと再利用する YouTube 用不可視 WebView2 セッションを生成する</summary>
    public static IYouTubeWebViewSession CreateYouTubeWebViewSession(Window ownerWindow)
        => new YouTubeWebViewSession(ownerWindow);

    // §3.6 不可視 WebView2 によるサイレント更新 → 失敗時のみログインウィンドウ表示
    public static async Task<bool> RefreshYouTubeCookiesWithSilentFallbackAsync(Window ownerWindow)
    {
        if (Directory.Exists(AppPaths.YouTubeWebViewProfileDir))
        {
            bool silentOk = await TrySilentRefreshYouTubeCookiesAsync(ownerWindow);
            if (silentOk) return true;
        }
        return await ShowYouTubeCookieLoginWindowAsync(ownerWindow);
    }

    public static async Task<bool> TrySilentRefreshYouTubeCookiesAsync(Window ownerWindow)
    {
        if (!Directory.Exists(AppPaths.YouTubeWebViewProfileDir))
            return false;

        await YouTubeWebViewLock.WaitAsync();
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ownerWindow.DispatcherQueue.TryEnqueue(async () =>
            {
                Window? hiddenWin = null;
                try
                {
                    var webView = new WebView2();
                    hiddenWin = new Window { Title = "YouTube Cookie Refresh", Content = webView };

                    var appWin = DarkWindowHelper.GetAppWindow(hiddenWin);
                    if (appWin is not null)
                    {
                        appWin.IsShownInSwitchers = false;
                        appWin.MoveAndResize(new RectInt32(-32000, -32000, 1, 1));
                        if (appWin.Presenter is OverlappedPresenter p)
                            p.IsResizable = false;
                    }

                    var loadedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    webView.Loaded += (_, _) => loadedTcs.TrySetResult(true);
                    hiddenWin.Activate();
                    await Task.WhenAny(loadedTcs.Task, Task.Delay(3000));

                    var env = await CreateYouTubeWebViewEnvironmentAsync();
                    await webView.EnsureCoreWebView2Async(env);

                    var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnNavCompleted(object? _, CoreWebView2NavigationCompletedEventArgs args) => navTcs.TrySetResult(args.IsSuccess);
                    webView.CoreWebView2.NavigationCompleted += OnNavCompleted;
                    try
                    {
                        webView.CoreWebView2.Navigate("https://www.youtube.com/");
                        await Task.WhenAny(navTcs.Task, Task.Delay(15000));
                    }
                    finally
                    {
                        webView.CoreWebView2.NavigationCompleted -= OnNavCompleted;
                    }

                    // YouTube 側の Cookie ローテーション応答完了を待機
                    await Task.Delay(1200);

                    if (webView.CoreWebView2 is not null)
                    {
                        var list = await webView.CoreWebView2.CookieManager.GetCookiesAsync("https://www.youtube.com");
                        var raw = new List<(string Domain, string Path, bool Secure, long ExpiresUnix, string Name, string Value)>();
                        foreach (var c in list)
                        {
                            long exp = c.Expires > 0 ? (long)c.Expires : 0L;
                            raw.Add((c.Domain, c.Path, c.IsSecure, exp, c.Name, c.Value));
                        }

                        bool hasLogin = raw.Any(c =>
                            !string.IsNullOrEmpty(c.Value)
                            && c.Name is "LOGIN_INFO" or "SID" or "__Secure-1PSID" or "__Secure-3PSID");

                        if (hasLogin && YouTubeSpeedService.SaveNetscapeCookies(raw))
                        {
                            tcs.TrySetResult(true);
                            return;
                        }
                    }
                    tcs.TrySetResult(false);
                }
                catch
                {
                    tcs.TrySetResult(false);
                }
                finally
                {
                    try { hiddenWin?.Close(); } catch { }
                }
            });

            return await tcs.Task;
        }
        finally
        {
            YouTubeWebViewLock.Release();
        }
    }
}