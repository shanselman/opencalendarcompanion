using System.Globalization;

namespace Companion;

internal sealed record KeyboardShortcut(uint Modifiers, Keys Key)
{
    internal static KeyboardShortcut Disabled => new(0, Keys.None);
    // Files adds Shift to avoid the Windows Feedback Hub shortcut.
    internal static KeyboardShortcut Default(Keys key) => new(key == Keys.F ? 13u : 9u, key); // Win + Alt [+ Shift]
    internal bool Enabled => Key != Keys.None;
    internal bool IsValid => this == Disabled ||
        (Modifiers != 0 && (Modifiers & ~15u) == 0 && (Modifiers & 11) != 0 && AllowedKey(Key));

    internal static bool AllowedKey(Keys key) =>
        key is >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 or >= Keys.F1 and <= Keys.F24;

    internal string Serialize() => $"{Modifiers}:{(int)Key}";

    internal static KeyboardShortcut Parse(string value)
    {
        var parts = value.Split(':');
        if (parts.Length == 2 &&
            uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var modifiers) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var key))
        {
            var shortcut = new KeyboardShortcut(modifiers, (Keys)key);
            if (shortcut.IsValid) return shortcut;
        }
        throw new FormatException("The saved keyboard shortcut is invalid. Choose a new shortcut under System tray and app options.");
    }

    public override string ToString()
    {
        if (!Enabled) return "Disabled";
        var parts = new List<string>();
        if ((Modifiers & 8) != 0) parts.Add("Win");
        if ((Modifiers & 2) != 0) parts.Add("Ctrl");
        if ((Modifiers & 1) != 0) parts.Add("Alt");
        if ((Modifiers & 4) != 0) parts.Add("Shift");
        parts.Add(Key is >= Keys.D0 and <= Keys.D9 ? ((int)Key - (int)Keys.D0).ToString(CultureInfo.InvariantCulture) : Key.ToString());
        return string.Join("+", parts);
    }
}

// Register a replacement before releasing the old shortcut, so conflicts never lose a working binding.
internal sealed class ShortcutRegistration(
    Func<int, KeyboardShortcut, bool> register, Action<int> unregister) : IDisposable
{
    internal KeyboardShortcut Current { get; private set; } = KeyboardShortcut.Disabled;
    internal int Id { get; private set; }

    internal bool TrySet(KeyboardShortcut next, Action<KeyboardShortcut>? save = null)
    {
        if (!next.IsValid) throw new ArgumentException("Choose a letter, digit, or function key with Ctrl, Alt, or Win.", nameof(next));
        if (next == Current) { save?.Invoke(next); return true; }
        var nextId = next.Enabled ? (Id == 1 ? 2 : 1) : 0;
        if (nextId != 0 && !register(nextId, next)) return false;
        try { save?.Invoke(next); }
        catch
        {
            if (nextId != 0) unregister(nextId);
            throw;
        }
        if (Id != 0) unregister(Id);
        (Current, Id) = (next, nextId);
        return true;
    }

    public void Dispose()
    {
        if (Id != 0) unregister(Id);
        Id = 0;
    }
}
