using System;
using Godot;

namespace SpireAdvisor;

/// <summary>
/// Hotkeys are stored as Godot <see cref="Key"/> names. Mouse buttons (wheel click and the two side buttons) ride
/// along as pseudo keys in a range Godot does not use, so every place that holds a <see cref="Key"/> keeps working.
/// Left and right buttons are deliberately not offered: the game needs them.
/// </summary>
public static class InputKeys
{
    private const long MouseBase = 0x7E000000;

    public static readonly Key MouseMiddle = (Key)(MouseBase + (long)MouseButton.Middle);
    public static readonly Key Mouse4 = (Key)(MouseBase + (long)MouseButton.Xbutton1);
    public static readonly Key Mouse5 = (Key)(MouseBase + (long)MouseButton.Xbutton2);

    public static bool IsMouse(Key key) => key == MouseMiddle || key == Mouse4 || key == Mouse5;

    public static bool IsDown(Key key)
    {
        if (key == Key.None)
        {
            return false;
        }
        return IsMouse(key) ? Input.IsMouseButtonPressed((MouseButton)((long)key - MouseBase)) : Input.IsKeyPressed(key);
    }

    public static string Name(Key key) =>
        key == MouseMiddle ? "MouseMiddle" : key == Mouse4 ? "Mouse4" : key == Mouse5 ? "Mouse5" : key.ToString();

    public static Key Parse(string? name, Key fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }
        string n = name.Trim();
        if (n.Equals("MouseMiddle", StringComparison.OrdinalIgnoreCase)) return MouseMiddle;
        if (n.Equals("Mouse4", StringComparison.OrdinalIgnoreCase)) return Mouse4;
        if (n.Equals("Mouse5", StringComparison.OrdinalIgnoreCase)) return Mouse5;
        return Enum.TryParse(n, true, out Key k) ? k : fallback;
    }
}
