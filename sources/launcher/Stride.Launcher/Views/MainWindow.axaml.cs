// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Stride.Core.Presentation.Avalonia.Windows;
using Stride.Launcher.Assets.Localization;
using Stride.Launcher.ViewModels;

namespace Stride.Launcher.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _subscribedVm;
    private long settingsClosedTime;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        if (OperatingSystem.IsMacOS())
            NativeMenu.SetMenu(this, CreateMacMenu());
    }

    /// <summary>
    /// The menus of macOS for this window: a Window menu, whose full screen item makes ⌃⌘F work.
    /// </summary>
    [SupportedOSPlatform("macos")]
    private NativeMenu CreateMacMenu()
    {
        var fullScreen = new NativeMenuItem(Strings.MenuEnterFullScreen) { Gesture = new KeyGesture(Key.F, KeyModifiers.Control | KeyModifiers.Meta) };
        fullScreen.Click += (_, _) => MacTitleBar.ToggleFullScreen(this);
        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty)
                fullScreen.Header = WindowState == WindowState.FullScreen ? Strings.MenuExitFullScreen : Strings.MenuEnterFullScreen;
        };
        var windowMenu = new NativeMenu { fullScreen };
        // As in native applications, no full screen while a dialog is open: the window would go to a Space of its own, without the
        // dialog. NeedsUpdate comes before the menu opens and before ⌃⌘F runs.
        windowMenu.NeedsUpdate += (_, _) => fullScreen.IsEnabled = !OwnedWindows.Any(owned => owned.IsVisible);
        return new NativeMenu { new NativeMenuItem(Strings.MenuWindow) { Menu = windowMenu } };
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
            _subscribedVm.CloseRequested -= OnCloseRequested;

        _subscribedVm = DataContext as MainViewModel;

        if (_subscribedVm is not null)
            _subscribedVm.CloseRequested += OnCloseRequested;
    }

    private void SettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        // The gear toggles the settings, and is checked while they're open. A click outside closes them too,
        // possibly on the press of this very click: then they stay closed.
        if (FlyoutBase.GetAttachedFlyout(SettingsAnchor) is not { } settings)
            return;
        if (settings.IsOpen)
        {
            settings.Hide();
        }
        else if (Environment.TickCount64 - settingsClosedTime >= 300)
        {
            // The anchor goes right under the gear, so that the settings open aligned with its right edge
            if (SettingsAnchor.Parent is Visual content
                && SettingsButton.TranslatePoint(new Point(SettingsButton.Bounds.Width, SettingsButton.Bounds.Height), content) is { } corner)
                SettingsAnchor.Margin = new Thickness(0, corner.Y, content.Bounds.Width - corner.X, 0);
            settings.Closed -= OnSettingsClosed;
            settings.Closed += OnSettingsClosed;
            settings.ShowAt(SettingsAnchor);
        }
        SettingsButton.IsChecked = settings.IsOpen;
    }

    private void OnSettingsClosed(object? sender, EventArgs e)
    {
        settingsClosedTime = Environment.TickCount64;
        SettingsButton.IsChecked = false;
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm)
            _ = OnClosingAsync(vm);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // When the cross-platform Game Studio port (xplat-editor) lands, the Win32
        // HWND hand-off below needs to be replaced with a cross-platform IPC token
        // (e.g. a named-pipe path) passed via a generalised CLI argument. See
        // docs/launcher/port-status.md Phase 1 for the rationale.
        if (OperatingSystem.IsWindows())
        {
            var platformHandle = TryGetPlatformHandle();
            if (platformHandle is not null)
            {
                MainViewModel.WindowHandle = platformHandle.Handle;
            }
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        // Avalonia's OnClosing is synchronous. Cancel the close unconditionally,
        // run the async confirmation, then exit explicitly if the user confirms.
        e.Cancel = true;
        _ = OnClosingAsync(vm);
    }

    private static async Task OnClosingAsync(MainViewModel vm)
    {
        if (await vm.TryCloseAsync())
        {
            // Matches master's exit code. ShutdownMode is OnExplicitShutdown so we
            // can't rely on the main window close to terminate the process.
            Environment.Exit(1);
        }
    }
}
