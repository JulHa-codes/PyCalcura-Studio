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
