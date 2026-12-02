using System.IO;
using System.Text.Json;
using System.Windows.Input;

namespace BadCut.App.Services;

public sealed class EditorCommand
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Category { get; init; }
    public required Action Execute { get; init; }
    public Func<bool>? CanExecute { get; init; }
    public Shortcut? Gesture { get; set; }
    /// <summary>Additional built-in keys for the same command (not shown in menus, not overridable).</summary>
    public List<Shortcut> AliasGestures { get; } = [];
    public string GestureText => Gesture?.ToString() ?? "";
}

/// <summary>A key + modifiers. Unlike WPF's KeyGesture it allows plain letter keys (Vegas uses "S" to split).</summary>
public sealed record Shortcut(Key Key, ModifierKeys Modifiers)
{
    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        parts.Add(Key switch
        {
            Key.OemPlus => "+", Key.OemMinus => "-", Key.Oem5 => "\\", Key.OemComma => ",", Key.OemPeriod => ".",
            Key.D0 or Key.D1 or Key.D2 or Key.D3 or Key.D4 or Key.D5 or Key.D6 or Key.D7 or Key.D8 or Key.D9 => Key.ToString()[1..],
            _ => Key.ToString(),
        });
        return string.Join("+", parts);
    }
}

/// <summary>
/// Every action lives here once: menus, toolbar, command palette and keyboard all route through it.
/// Default shortcuts are Vegas-inspired; users override them in %APPDATA%\BadCUT\keybindings.json
/// ({ "edit.split": "S", "file.export": "Ctrl+M" }).
/// </summary>
public sealed class CommandRegistry
{
    private readonly Dictionary<string, EditorCommand> _commands = [];

    public IEnumerable<EditorCommand> All => _commands.Values.OrderBy(c => c.Category).ThenBy(c => c.Title);

    public EditorCommand Add(string id, string title, string category, string? gesture, Action execute, Func<bool>? canExecute = null)
    {
        var cmd = new EditorCommand { Id = id, Title = title, Category = category, Execute = execute, CanExecute = canExecute, Gesture = Parse(gesture) };
        _commands[id] = cmd;
        return cmd;
    }

    public EditorCommand this[string id] => _commands[id];

    public bool Run(string id)
    {
        if (!_commands.TryGetValue(id, out var c) || !(c.CanExecute?.Invoke() ?? true)) return false;
        c.Execute();
        return true;
    }

    public static string KeybindingsPath => Path.Combine(AppSettings.Folder, "keybindings.json");

    public List<string> LoadOverrides()
    {
        var problems = new List<string>();
        if (!File.Exists(KeybindingsPath)) return problems;
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(KeybindingsPath)) ?? [];
            foreach (var (id, g) in map)
            {
                if (!_commands.TryGetValue(id, out var c)) { problems.Add($"Unknown command '{id}'"); continue; }
                var gesture = Parse(g);
                if (gesture == null && !string.IsNullOrWhiteSpace(g)) { problems.Add($"Bad shortcut '{g}' for {id}"); continue; }
                c.Gesture = gesture;
            }
        }
        catch (Exception ex)
        {
            problems.Add("keybindings.json: " + ex.Message);
        }
        return problems;
    }

    public void WriteTemplate()
    {
        Directory.CreateDirectory(AppSettings.Folder);
        var map = All.ToDictionary(c => c.Id, c => c.Gesture?.ToString() ?? "");
        File.WriteAllText(KeybindingsPath, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Finds the command for a key press. Returns null if none.</summary>
    public EditorCommand? Match(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        foreach (var c in _commands.Values)
            if (c.Gesture != null && c.Gesture.Key == key && c.Gesture.Modifiers == mods) return c;
        foreach (var c in _commands.Values)
            if (c.AliasGestures.Any(g => g.Key == key && g.Modifiers == mods)) return c;
        return null;
    }

    public static Shortcut? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try
        {
            var parts = s.Split('+', StringSplitOptions.TrimEntries);
            // "Ctrl++" style: an empty last part means the plus key itself.
            string keyText = parts[^1].Length == 0 ? "OemPlus" : parts[^1];
            var mods = ModifierKeys.None;
            foreach (var m in parts[..^1])
                mods |= m.ToLowerInvariant() switch { "ctrl" => ModifierKeys.Control, "shift" => ModifierKeys.Shift, "alt" => ModifierKeys.Alt, "" => ModifierKeys.None, _ => throw new FormatException() };
            keyText = keyText switch { "\\" => "Oem5", "-" => "OemMinus", "," => "OemComma", "." => "OemPeriod", _ => keyText };
            var key = (Key)new KeyConverter().ConvertFromInvariantString(keyText)!;
            return new Shortcut(key, mods);
        }
        catch
        {
            return null;
        }
    }
}
