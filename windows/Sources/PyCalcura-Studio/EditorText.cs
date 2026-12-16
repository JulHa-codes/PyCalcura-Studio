using WinUIEditor;

namespace PyCalcuraStudio;

/// The whole document of a Scintilla editor.
internal static class EditorText
{
    /// SCI_GETTEXT copies length - 1 characters and a terminating NUL, so the length passed is the text length + 1;
    /// the wrapper sizes its buffer to the text length and returns exactly the text.
    public static string Of(Editor editor)
    {
        var length = editor.TextLength;
        if (length == 0) return "";
        var text = editor.GetText(length + 1);
        return text.Length > 0 && text[^1] == '\0' ? text[..^1] : text;
    }
}
