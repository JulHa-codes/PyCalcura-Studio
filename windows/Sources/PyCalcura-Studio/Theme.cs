using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace PyCalcuraStudio;

/// Palette of the "Calcura Studio" look in code (editor styles, drawing). Theme.xaml holds the same colours as
/// brushes for XAML. Each colour has a light and a dark variant; `Dark` follows the theme of the main window.
public static class Theme
{
    public static bool Dark { get; set; }

    public readonly record struct Pair(uint Light, uint Dark, byte LightAlpha = 255, byte DarkAlpha = 255)
    {
        public Color Color => Dark_ ? Theme.Rgb(Dark, DarkAlpha) : Theme.Rgb(Light, LightAlpha);
        private static bool Dark_ => Theme.Dark;
        public SolidColorBrush Brush => new(Color);
        /// Scintilla colour (0xBBGGRR).
        public int Bgr => Theme.Bgr(Dark_ ? Dark : Light);
    }

    public static Color Rgb(uint hex, byte alpha = 255) =>
        Color.FromArgb(alpha, (byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);

    public static int Bgr(uint hex) => (int)(((hex & 0xFF) << 16) | (hex & 0xFF00) | ((hex >> 16) & 0xFF));

    public static readonly Pair Accent = new(0x0B8A7E, 0x3FD2BE);
    public static readonly Pair AccentSoft = new(0x0B8A7E, 0x3FD2BE, 31, 41);
    public static readonly Pair Amber = new(0xD97A06, 0xFFB547);
    public static readonly Pair Danger = new(0xD63B4B, 0xFF6B78);
    public static readonly Pair Success = new(0x1E9E5A, 0x52D48A);
    public static readonly Pair Canvas = new(0xE9EDF1, 0x16191D);
    public static readonly Pair Card = new(0xFFFFFF, 0x22262B);
    public static readonly Pair Console = new(0xF3F6F8, 0x111417);
    public static readonly Pair Gutter = new(0xF6F8FA, 0x1E2226);
    public static readonly Pair GutterText = new(0x8B96A3, 0x5E6873);
    public static readonly Pair Muted = new(0x5B6672, 0x9AA5B1);
    public static readonly Pair Text = new(0x1B1F23, 0xE6EAEE);
    public static readonly Pair Selection = new(0xCDEBE7, 0x1F4A45);
    public static readonly Pair ErrorText = new(0xC62828, 0xFF6B78);

    public static readonly Pair Keyword = new(0xB0328F, 0xF27AD0);
    public static readonly Pair String = new(0x2D8A4E, 0x8FD99E);
    public static readonly Pair Number = new(0xC0610B, 0xF5B26B);
    public static readonly Pair Comment = new(0x8A96A3, 0x6C7884);

    // Block diagram editor.
    public static readonly Pair ModelBackground = new(0xF4F6F9, 0x171A1E);
    public static readonly Pair ModelGrid = new(0x9AA7B5, 0x5A6573, 115, 115);
    public static readonly Pair BlockFill = new(0xFFFFFF, 0x262B31);
    public static readonly Pair BlockStroke = new(0x3A4450, 0xC7D0DA, 140, 115);
    public static readonly Pair Wire = new(0x3E4A57, 0xAEB9C5);
    public static readonly Pair CardBorder = new(0x000000, 0xFFFFFF, 18, 20);

    /// Colour of a block library category (the accent band of blocks and the library chips).
    public static Pair Category(string name)
    {
        var key = name.ToLowerInvariant();
        (string Key, uint Light, uint Dark)[] table =
        [
            ("generator", 0x1E9E5A, 0x52D48A), ("source", 0x1E9E5A, 0x52D48A),
            ("sink", 0x7B4FD6, 0xA98BFF), ("scope", 0x7B4FD6, 0xA98BFF), ("output", 0x7B4FD6, 0xA98BFF),
            ("continuous", 0x2B6FD6, 0x6EA8FF), ("discrete", 0xD97A06, 0xFFB547),
            ("math", 0x0B8A7E, 0x3FD2BE), ("logic", 0xC2410C, 0xFF8A5B), ("bit", 0xC2410C, 0xFF8A5B),
            ("routing", 0x5B6672, 0xA3AFBB), ("signal", 0x5B6672, 0xA3AFBB), ("port", 0x5B6672, 0xA3AFBB),
            ("nonlinear", 0xD63B4B, 0xFF6B78), ("discontinu", 0xD63B4B, 0xFF6B78),
            ("lookup", 0xA16207, 0xF2C14E), ("table", 0xA16207, 0xF2C14E),
            ("chart", 0xB0328F, 0xF27AD0), ("state", 0xB0328F, 0xF27AD0),
            ("submodel", 0x2B6FD6, 0x6EA8FF), ("subsystem", 0x2B6FD6, 0x6EA8FF), ("structure", 0x2B6FD6, 0x6EA8FF),
            ("fmu", 0x0E7490, 0x5CC8E0), ("code", 0x0E7490, 0x5CC8E0), ("user", 0x0E7490, 0x5CC8E0),
            ("arithmetic", 0x0B8A7E, 0x3FD2BE), ("comparison", 0xC2410C, 0xFF8A5B), ("wiring", 0x5B6672, 0xA3AFBB),
            ("hierarchy", 0x2B6FD6, 0x6EA8FF), ("utilit", 0x0E7490, 0x5CC8E0),
        ];
        foreach (var entry in table)
        {
            if (key.Contains(entry.Key)) return new Pair(entry.Light, entry.Dark);
        }
        (uint, uint)[] fallback = [(0x2B6FD6, 0x6EA8FF), (0x0B8A7E, 0x3FD2BE), (0x7B4FD6, 0xA98BFF),
                                   (0xD97A06, 0xFFB547), (0xB0328F, 0xF27AD0), (0x0E7490, 0x5CC8E0)];
        var hash = 0;
        foreach (var rune in key.EnumerateRunes()) hash = (hash * 31 + rune.Value) & 0xFFFF;
        var pick = fallback[hash % fallback.Length];
        return new Pair(pick.Item1, pick.Item2);
    }

    /// Segoe Fluent Icons glyph for a block library category.
    public static string CategoryGlyph(string name)
    {
        var key = name.ToLowerInvariant();
        (string Key, string Glyph)[] table =
        [
            ("generator", ""), ("source", ""), ("sink", ""), ("scope", ""), ("output", ""),
            ("continuous", ""), ("discrete", ""), ("math", ""), ("logic", ""), ("bit", ""),
            ("routing", ""), ("signal", ""), ("port", ""), ("nonlinear", ""), ("discontinu", ""),
            ("lookup", ""), ("table", ""), ("chart", ""), ("state", ""), ("submodel", ""),
            ("subsystem", ""), ("structure", ""), ("fmu", ""), ("code", ""), ("user", ""),
            ("arithmetic", ""), ("comparison", ""), ("wiring", ""), ("hierarchy", ""),
            ("utilit", ""),
        ];
        foreach (var entry in table)
        {
            if (key.Contains(entry.Key)) return entry.Glyph;
        }
        return "";
    }

    public static Color WithAlpha(Color color, double alpha) => Color.FromArgb((byte)Math.Clamp(alpha * 255, 0, 255), color.R, color.G, color.B);

    /// Colour of a type badge in the variables inspector.
    public static Pair TypeTint(string type)
    {
        var key = type.ToLowerInvariant();
        if (new[] { "str", "char", "string" }.Any(key.Contains)) return String;
        if (new[] { "dict", "struct", "table", "list", "tuple", "cell" }.Any(key.Contains)) return Keyword;
        if (new[] { "func", "lambda", "model", "sym" }.Any(key.Contains)) return Amber;
        if (new[] { "bool", "logical" }.Any(key.Contains)) return new(0xC2410C, 0xFF8A5B);
        return Accent;
    }

    public static Brush Resource(string key) =>
        (Brush)Application.Current.Resources[key];

    public static SolidColorBrush Transparent => new(Colors.Transparent);
}
