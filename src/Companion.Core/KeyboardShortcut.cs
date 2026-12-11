using System.Globalization;
using Windows.System;

namespace Companion;

internal sealed record KeyboardShortcut(uint Modifiers, VirtualKey Key)
{
    internal static KeyboardShortcut Disabled => new(0, VirtualKey.None);
    // Files adds Shift to avoid the Windows Feedback Hub shortcut.
    internal static KeyboardShortcut Default(VirtualKey key) => new(key == VirtualKey.F ? 13u : 9u, key); // Win + Alt [+ Shift]
    internal bool Enabled => Key != VirtualKey.None;
    internal bool IsValid => this == Disabled ||
        (Modifiers != 0 && (Modifiers & ~15u) == 0 && (Modifiers & 11) != 0 && AllowedKey(Key));

    internal static bool AllowedKey(VirtualKey key) =>
        key is >= VirtualKey.A and <= VirtualKey.Z
            or >= VirtualKey.Number0 and <= VirtualKey.Number9
            or >= VirtualKey.F1 and <= VirtualKey.F24;

    internal static string KeyLabel(VirtualKey key) =>
        key is >= VirtualKey.Number0 and <= VirtualKey.Number9
            ? ((int)key - (int)VirtualKey.Number0).ToString(CultureInfo.InvariantCulture)
            : key.ToString();

    internal string Serialize() => $"{Modifiers}:{(int)Key}";

    internal static KeyboardShortcut Parse(string value)
    {
        var parts = value.Split(':');
        if (parts.Length == 2 &&
            uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var modifiers) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var key))
        {
            var shortcut = new KeyboardShortcut(modifiers, (VirtualKey)key);
            if (shortcut.IsValid) return shortcut;
        }
        throw new FormatException("The saved keyboard shortcut is invalid. Choose a new shortcut from the tray menu.");
    }

    public override string ToString()
    {
        if (!Enabled) return "Disabled";
        var parts = new List<string>();
        if ((Modifiers & 8) != 0) parts.Add("Win");
        if ((Modifiers & 2) != 0) parts.Add("Ctrl");
        if ((Modifiers & 1) != 0) parts.Add("Alt");
        if ((Modifiers & 4) != 0) parts.Add("Shift");
        parts.Add(KeyLabel(Key));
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
