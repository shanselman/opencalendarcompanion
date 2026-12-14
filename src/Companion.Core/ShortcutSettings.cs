using System.Security;

namespace Companion;

public sealed partial class PopupForm
{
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
            if (!shortcuts.TrySet(shortcut)) ShowShortcutError($"Couldn't register {shortcut}. It may already be in use. Choose another shortcut under System tray and app options.");
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or SecurityException)
        {
            ShowShortcutError(ex.Message);
        }
    }

    void ShowShortcutError(string message) =>
        MessageBox.Show(this, message, app.Name + " - Keyboard shortcut", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    public void ConfigureShortcut()
    {
        using var dialog = new Form
        {
            Text = app.Name + " - Keyboard shortcut",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(440, 235),
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false
        };
        var current = shortcuts.Current.Enabled ? shortcuts.Current : KeyboardShortcut.Default(app.Hotkey);
        var enabled = new CheckBox { Text = "Enable global keyboard shortcut", Checked = shortcuts.Current.Enabled, AutoSize = true, Location = new Point(16, 16) };
        var modifiers = new FlowLayoutPanel { Location = new Point(16, 50), Size = new Size(400, 30) };
        var boxes = new[] { ("Ctrl", 2u), ("Alt", 1u), ("Shift", 4u), ("Win", 8u) }
            .Select(m => (Box: new CheckBox { Text = m.Item1, Checked = (current.Modifiers & m.Item2) != 0, AutoSize = true }, Flag: m.Item2)).ToArray();
        modifiers.Controls.AddRange(boxes.Select(m => (Control)m.Box).ToArray());
        var label = new Label { Text = "Key:", AutoSize = true, Location = new Point(16, 93) };
        var keys = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(60, 88), Width = 120 };
        keys.Items.AddRange(Enum.GetValues<Keys>().Where(KeyboardShortcut.AllowedKey).Distinct().Cast<object>().ToArray());
        keys.SelectedItem = current.Key;
        var help = new Label { Text = "Ctrl+Alt (even with Shift) can interfere with AltGr typing.\nUse Win to avoid that. Shift alone isn't allowed.", AutoSize = true, Location = new Point(16, 130) };
        var save = new Button { Text = "Save", Location = new Point(250, 190), Width = 80 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(340, 190), Width = 80 };
        void UpdateEnabled()
        {
            modifiers.Enabled = keys.Enabled = enabled.Checked;
        }
        enabled.CheckedChanged += (_, _) => UpdateEnabled();
        UpdateEnabled();
        save.Click += (_, _) =>
        {
            var shortcut = enabled.Checked
                ? new KeyboardShortcut(boxes.Where(m => m.Box.Checked).Aggregate(0u, (flags, m) => flags | m.Flag), (Keys)keys.SelectedItem!)
                : KeyboardShortcut.Disabled;
            try
            {
                if (!shortcuts.TrySet(shortcut, value =>
                {
                    using var key = Settings;
                    key.SetValue("KeyboardShortcut", value.Serialize());
                }))
                {
                    MessageBox.Show(dialog, $"Couldn't register {shortcut}. It may already be in use. Your previous shortcut is unchanged.",
                        dialog.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or SecurityException)
            {
                MessageBox.Show(dialog, ex.Message, dialog.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        dialog.Controls.AddRange([enabled, modifiers, label, keys, help, save, cancel]);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        dialog.ShowDialog();
    }
}
