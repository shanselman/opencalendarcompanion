using System.Security;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Companion;

public sealed partial class PopupWindow
{
    Window? shortcutWindow;

    public string ShortcutLabel => shortcuts.Current.ToString();

    void LoadShortcut()
    {
        try
        {
            using var key = Settings;
            var value = key.GetValue("KeyboardShortcut");
            var shortcut = value == null ? KeyboardShortcut.Default(app.Hotkey) :
                value is string text ? KeyboardShortcut.Parse(text) :
                throw new FormatException("The saved keyboard shortcut is invalid.");
            if (!shortcuts.TrySet(shortcut)) ShowShortcutError($"Couldn't register {shortcut}. It may already be in use. Choose another shortcut from the tray menu.");
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or SecurityException)
        {
            ShowShortcutError(ex.Message);
        }
    }

    void ShowShortcutError(string message) =>
        NativeDialog.Show(message, app.Name + " - Keyboard shortcut", warning: true);

    public void ConfigureShortcut()
    {
        if (shortcutWindow != null)
        {
            shortcutWindow.Activate();
            return;
        }

        var current = shortcuts.Current.Enabled ? shortcuts.Current : KeyboardShortcut.Default(app.Hotkey);
        var enabled = new CheckBox
        {
            Content = "Enable global keyboard shortcut",
            IsChecked = shortcuts.Current.Enabled,
        };
        var modifiers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        var boxes = new[] { ("Ctrl", 2u), ("Alt", 1u), ("Shift", 4u), ("Win", 8u) }
            .Select(m => (Box: new CheckBox { Content = m.Item1, IsChecked = (current.Modifiers & m.Item2) != 0, MinWidth = 0 }, Flag: m.Item2))
            .ToArray();
        foreach (var (box, _) in boxes) modifiers.Children.Add(box);

        var allowedKeys = Enum.GetValues<VirtualKey>().Where(KeyboardShortcut.AllowedKey).Distinct().ToArray();
        var keys = new ComboBox
        {
            Width = 140,
            ItemsSource = allowedKeys.Select(k => new KeyOption(k, KeyboardShortcut.KeyLabel(k))).ToArray(),
            DisplayMemberPath = nameof(KeyOption.Label),
            SelectedIndex = Math.Max(0, Array.IndexOf(allowedKeys, current.Key)),
        };
        var keyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        keyRow.Children.Add(new TextBlock { Text = "Key:", VerticalAlignment = VerticalAlignment.Center });
        keyRow.Children.Add(keys);

        var help = new TextBlock
        {
            Text = "Ctrl+Alt (even with Shift) can interfere with AltGr typing.\nUse Win to avoid that. Shift alone isn't allowed.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78,
            FontSize = 12,
        };

        var save = new Button { Content = "Save", MinWidth = 88 };
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent) && accent is Style accentStyle)
            save.Style = accentStyle;
        var cancel = new Button { Content = "Cancel", MinWidth = 88 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);

        var layout = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(20),
            RequestedTheme = root.RequestedTheme,
        };
        layout.Children.Add(enabled);
        layout.Children.Add(modifiers);
        layout.Children.Add(keyRow);
        layout.Children.Add(help);
        layout.Children.Add(buttons);

        void UpdateEnabled()
        {
            var on = enabled.IsChecked == true;
            foreach (var (box, _) in boxes) box.IsEnabled = on;
            keys.IsEnabled = on;
        }
        enabled.Checked += (_, _) => UpdateEnabled();
        enabled.Unchecked += (_, _) => UpdateEnabled();
        UpdateEnabled();

        var dialog = new Window
        {
            Title = app.Name + " - Keyboard shortcut",
            Content = layout,
            SystemBackdrop = Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported() ? new MicaBackdrop() : null,
        };
        var dialogHwnd = WindowNative.GetWindowHandle(dialog);
        dialog.AppWindow.SetIcon(AppIcon.GetIconId());
        dialog.AppWindow.IsShownInSwitchers = false;
        if (dialog.AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
        }

        var scale = Win32.GetWindowDpi(dialogHwnd) / 96.0;
        var width = (int)Math.Round(460 * scale);
        var height = (int)Math.Round(275 * scale);
        var wa = DisplayMonitor.FromPoint(Win32.CursorPosition()).WorkingArea;
        dialog.AppWindow.MoveAndResize(new RectInt32(wa.Left + (wa.Width - width) / 2, wa.Top + (wa.Height - height) / 2, width, height));

        save.Click += (_, _) =>
        {
            var selectedKey = (keys.SelectedItem as KeyOption)?.Key ?? current.Key;
            var shortcut = enabled.IsChecked == true
                ? new KeyboardShortcut(boxes.Where(m => m.Box.IsChecked == true).Aggregate(0u, (flags, m) => flags | m.Flag), selectedKey)
                : KeyboardShortcut.Disabled;
            try
            {
                if (!shortcuts.TrySet(shortcut, value =>
                {
                    using var key = Settings;
                    key.SetValue("KeyboardShortcut", value.Serialize());
                }))
                {
                    NativeDialog.Show($"Couldn't register {shortcut}. It may already be in use. Your previous shortcut is unchanged.",
                        dialog.Title, warning: true, owner: dialogHwnd);
                    return;
                }
                dialog.Close();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or SecurityException)
            {
                NativeDialog.Show(ex.Message, dialog.Title, warning: true, owner: dialogHwnd);
            }
        };
        cancel.Click += (_, _) => dialog.Close();
        layout.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) dialog.Close(); };
        dialog.Closed += (_, _) => { if (ReferenceEquals(shortcutWindow, dialog)) shortcutWindow = null; };

        shortcutWindow = dialog;
        dialog.Activate();
    }

    sealed record KeyOption(VirtualKey Key, string Label);
}
