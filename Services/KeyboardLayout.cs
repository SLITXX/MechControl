using System.Collections.Generic;

namespace MechControl.Services;

/// <summary>一张键帽在预览/画板里的视觉几何，单位为键位格。</summary>
public readonly record struct VisualKey(string Name, double X, double Y, double W, double H);

/// <summary>
/// 耀世 16 Ultra 的 102 键视觉布局。
/// 与 LightsService.KeyMap 的 LED 偏移解耦：这里只管 x/y/宽/高，
/// 波浪、涟漪等灯效仍然使用 KeyMap 的 Row/Column。
/// </summary>
public static class KeyboardLayout
{
    public const double TotalWidth = 20.0;
    public const double TotalHeight = 7.0;

    private static readonly List<VisualKey> Items = new();
    private static readonly Dictionary<string, VisualKey> ByName = new();

    static KeyboardLayout()
    {
        // 顶排：Esc / F1–F12 / FnLock / PrtSc / Del / Home / PgUp / PgDn / End
        Add("Esc", 0, 0, 1, 0.8);
        for (int i = 1; i <= 12; i++)
        {
            Add($"F{i}", i, 0, 1, 0.8);
        }

        Add("FnLockCam", 13, 0, 1, 0.8);
        Add("PrtSc", 14, 0, 1, 0.8);
        Add("Del", 15, 0, 1, 0.8);
        Add("Home", 16, 0, 1, 0.8);
        Add("PgUp", 17, 0, 1, 0.8);
        Add("PgDn", 18, 0, 1, 0.8);
        Add("End", 19, 0, 1, 0.8);

        // 数字排 + 退格 + 小键盘上排
        Add("Grave", 0, 1, 1);
        Add("1", 1, 1, 1);
        Add("2", 2, 1, 1);
        Add("3", 3, 1, 1);
        Add("4", 4, 1, 1);
        Add("5", 5, 1, 1);
        Add("6", 6, 1, 1);
        Add("7", 7, 1, 1);
        Add("8", 8, 1, 1);
        Add("9", 9, 1, 1);
        Add("0", 10, 1, 1);
        Add("Minus", 11, 1, 1);
        Add("Equals", 12, 1, 1);
        Add("Backspace", 13, 1, 2);
        Add("NumLock", 15.5, 1, 1);
        Add("NumpadDiv", 16.5, 1, 1);
        Add("NumpadMul", 17.5, 1, 1);
        Add("NumpadMinus", 18.5, 1, 1);

        // Tab 排 + 小键盘 7/8/9/+
        Add("Tab", 0, 2, 1.5);
        Add("Q", 1.5, 2, 1);
        Add("W", 2.5, 2, 1);
        Add("E", 3.5, 2, 1);
        Add("R", 4.5, 2, 1);
        Add("T", 5.5, 2, 1);
        Add("Y", 6.5, 2, 1);
        Add("U", 7.5, 2, 1);
        Add("I", 8.5, 2, 1);
        Add("O", 9.5, 2, 1);
        Add("P", 10.5, 2, 1);
        Add("BracketL", 11.5, 2, 1);
        Add("BracketR", 12.5, 2, 1);
        Add("Backslash", 13.5, 2, 1.5);
        Add("Numpad7", 15.5, 2, 1);
        Add("Numpad8", 16.5, 2, 1);
        Add("Numpad9", 17.5, 2, 1);
        Add("NumpadPlus", 18.5, 2, 1, 2);

        // Caps 排 + 小键盘 4/5/6
        Add("CapsLock", 0, 3, 1.75);
        Add("A", 1.75, 3, 1);
        Add("S", 2.75, 3, 1);
        Add("D", 3.75, 3, 1);
        Add("F", 4.75, 3, 1);
        Add("G", 5.75, 3, 1);
        Add("H", 6.75, 3, 1);
        Add("J", 7.75, 3, 1);
        Add("K", 8.75, 3, 1);
        Add("L", 9.75, 3, 1);
        Add("Semicolon", 10.75, 3, 1);
        Add("Quote", 11.75, 3, 1);
        Add("Enter", 12.75, 3, 2.25);
        Add("Numpad4", 15.5, 3, 1);
        Add("Numpad5", 16.5, 3, 1);
        Add("Numpad6", 17.5, 3, 1);

        // Shift 排 + 小键盘 1/2/3/Enter
        Add("ShiftL", 0, 4, 2.25);
        Add("ISO_Backslash", 2.25, 4, 0.75);
        Add("Z", 3.0, 4, 1);
        Add("X", 4.0, 4, 1);
        Add("C", 5.0, 4, 1);
        Add("V", 6.0, 4, 1);
        Add("B", 7.0, 4, 1);
        Add("N", 8.0, 4, 1);
        Add("M", 9.0, 4, 1);
        Add("Comma", 10.0, 4, 1);
        Add("Period", 11.0, 4, 1);
        Add("Slash", 12.0, 4, 1);
        Add("ShiftR", 13.0, 4, 2.0);
        Add("Numpad1", 15.5, 4, 1);
        Add("Numpad2", 16.5, 4, 1);
        Add("Numpad3", 17.5, 4, 1);
        Add("NumpadEnter", 18.5, 4, 1, 2);

        // 底排 + 方向键 + 小键盘 0/./Enter
        Add("CtrlL", 0, 5, 1.3);
        Add("Fn", 1.3, 5, 1);
        Add("Windows", 2.3, 5, 1);
        Add("AltL", 3.3, 5, 1);
        Add("Space", 4.3, 5, 6.0);
        Add("AltGr", 10.3, 5, 1);
        Add("CopilotKey", 11.3, 5, 1);
        Add("ArrowUp", 12.8, 5, 1);
        Add("Numpad0", 15.5, 5, 1.6);
        Add("NumpadDecimal", 17.1, 5, 0.9);

        // 方向键下排
        Add("ArrowLeft", 11.8, 6, 1);
        Add("ArrowDown", 12.8, 6, 1);
        Add("ArrowRight", 13.8, 6, 1);
    }

    private static void Add(string name, double x, double y, double w, double h = 1)
    {
        var key = new VisualKey(name, x, y, w, h);
        Items.Add(key);
        ByName[name] = key;
    }

    public static bool TryGet(string name, out VisualKey key) => ByName.TryGetValue(name, out key);

    public static VisualKey Get(string name) =>
        ByName.TryGetValue(name, out VisualKey key)
            ? key
            : new VisualKey(name, 0, 0, 1, 1);
}
