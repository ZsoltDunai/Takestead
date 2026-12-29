namespace SteadyRec.Core;

/// <summary>The values are those of Windows' RegisterHotKey.</summary>
[Flags]
public enum KeyModifiers { None = 0, Alt = 1, Ctrl = 2, Shift = 4, Win = 8 }

/// <summary>A key combination that works in every program. <paramref name="Key"/> is a Windows virtual key code.</summary>
public sealed record Shortcut(KeyModifiers Modifiers, int Key)
{
    private static readonly Dictionary<string, int> Codes = Names();

    private static Dictionary<string, int> Names()
    {
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i <= 24; i++) names[$"F{i}"] = 0x6F + i;
        for (char c = 'A'; c <= 'Z'; c++) names[c.ToString()] = c;
        for (char c = '0'; c <= '9'; c++) names[c.ToString()] = c;
        for (int i = 0; i <= 9; i++) names[$"Num {i}"] = 0x60 + i;
        (string, int)[] others = [("Space", 0x20), ("Page Up", 0x21), ("Page Down", 0x22), ("End", 0x23), ("Home", 0x24), ("Left", 0x25), ("Up", 0x26),
            ("Right", 0x27), ("Down", 0x28), ("Insert", 0x2D), ("Delete", 0x2E), ("Pause", 0x13)];
        foreach (var (name, code) in others) names[name] = code;
        return names;
    }

    private bool IsFunctionKey => Key is >= 0x70 and <= 0x87 or 0x13;

    /// <summary>Why this cannot be used, or null. A global shortcut takes the keys away from all other programs.</summary>
    public string? Problem
    {
        get
        {
            if (!Codes.ContainsValue(Key)) return "This key cannot be used. Try a letter, a digit or F1 to F24.";
            if (IsFunctionKey) return null;
            if (Modifiers == (KeyModifiers.Ctrl | KeyModifiers.Alt)) return "Ctrl+Alt is the same as AltGr, which types characters like @. Add Shift, or use Ctrl+Shift.";
            return int.PopCount((int)Modifiers) >= 2 ? null : "Use at least two of Ctrl, Shift, Alt and Win with this key, so that it does not get in the way of other programs.";
        }
    }

    public override string ToString()
    {
        var parts = new List<string>();
        foreach (var m in new[] { KeyModifiers.Win, KeyModifiers.Ctrl, KeyModifiers.Alt, KeyModifiers.Shift }) if (Modifiers.HasFlag(m)) parts.Add(m.ToString());
        parts.Add(Codes.FirstOrDefault(c => c.Value == Key).Key ?? "?");
        return string.Join("+", parts);
    }

    /// <summary>Null when the text is not a usable combination.</summary>
    public static Shortcut? Parse(string? text)
    {
        var modifiers = KeyModifiers.None;
        var parts = (text ?? "").Split('+', StringSplitOptions.TrimEntries);
        foreach (string part in parts[..^1])
        {
            if (!Enum.TryParse(part, ignoreCase: true, out KeyModifiers m) || !Enum.IsDefined(m)) return null;
            modifiers |= m;
        }
        return Codes.TryGetValue(parts[^1], out int key) && new Shortcut(modifiers, key) is { Problem: null } shortcut ? shortcut : null;
    }
}
