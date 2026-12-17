using System.Text;
using System.Text.RegularExpressions;

namespace PyCalcuraStudio;

/// What the GUI builder does with the editor tab of its script (the EditorTab extension in GuiDocument.swift).
public sealed partial class EditorTab
{
    /// Replaces the text with `text`, changing only the lines that differ so that breakpoints, the selection and the
    /// undo history stay meaningful. The changes form one undo step.
    public void ReplaceText(string text)
    {
        var old = Text;
        if (old == text) return;
        if (!configured)
        {
            pendingSource = text;
            SetDirty(true);
            return;
        }
        var oldLines = Lines(old);
        var newLines = Lines(text);
        var hunks = Hunks(oldLines, newLines);
        // Byte offsets (Scintilla positions) of the old line starts.
        var starts = new long[oldLines.Count + 1];
        for (var index = 0; index < oldLines.Count; index++) starts[index + 1] = starts[index] + Encoding.UTF8.GetByteCount(oldLines[index]);
        Editor.BeginUndoAction();
        try
        {
            for (var index = hunks.Count - 1; index >= 0; index--)
            {
                var (from, to, replacement) = hunks[index];
                Replace(starts[Math.Min(from, oldLines.Count)], starts[Math.Min(to, oldLines.Count)], replacement);
            }
            if (Text != text) Replace(0, Editor.TextLength, text);
        }
        finally
        {
            Editor.EndUndoAction();
        }
        UpdateLineNumberWidth();
    }

    private void Replace(long start, long end, string text)
    {
        Editor.SetTargetRange(start, end);
        Editor.ReplaceTarget(Encoding.UTF8.GetByteCount(text), text);
    }

    /// Lines keep their terminators, so joining a slice reproduces the text exactly.
    private static List<string> Lines(string text)
    {
        var result = new List<string>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n') continue;
            result.Add(text[start..(index + 1)]);
            start = index + 1;
        }
        if (start < text.Length) result.Add(text[start..]);
        return result;
    }

    /// Runs of removed old lines and inserted new lines (old range, replacement), from a longest common subsequence.
    private static List<(int From, int To, string Text)> Hunks(List<string> oldLines, List<string> newLines)
    {
        var prefix = 0;
        while (prefix < oldLines.Count && prefix < newLines.Count && oldLines[prefix] == newLines[prefix]) prefix++;
        var suffix = 0;
        while (suffix < oldLines.Count - prefix && suffix < newLines.Count - prefix
               && oldLines[oldLines.Count - 1 - suffix] == newLines[newLines.Count - 1 - suffix]) suffix++;
        var a = oldLines.Skip(prefix).Take(oldLines.Count - prefix - suffix).ToList();
        var b = newLines.Skip(prefix).Take(newLines.Count - prefix - suffix).ToList();
        var hunks = new List<(int, int, string)>();
        if (a.Count == 0 && b.Count == 0) return hunks;
        if ((long)a.Count * b.Count > 4_000_000)
        {
            hunks.Add((prefix, prefix + a.Count, string.Concat(b)));
            return hunks;
        }
        // lengths[i, j]: LCS length of a[i..] and b[j..].
        var lengths = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
        {
            for (var j = b.Count - 1; j >= 0; j--)
            {
                lengths[i, j] = a[i] == b[j] ? lengths[i + 1, j + 1] + 1 : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
            }
        }
        int x = 0, y = 0;
        while (x < a.Count || y < b.Count)
        {
            if (x < a.Count && y < b.Count && a[x] == b[y])
            {
                x++;
                y++;
                continue;
            }
            var start = x;
            var replacement = new StringBuilder();
            while (x < a.Count || y < b.Count)
            {
                if (x < a.Count && y < b.Count && a[x] == b[y]) break;
                if (y < b.Count && (x == a.Count || lengths[x, y + 1] >= lengths[x + 1, y]))
                {
                    replacement.Append(b[y]);
                    y++;
                }
                else
                {
                    x++;
                }
            }
            hunks.Add((prefix + start, prefix + x, replacement.ToString()));
        }
        return hunks;
    }

    /// Selects the definition of method `name` (the first line of its body) and scrolls it into view; false when it
    /// is missing.
    public bool RevealDefinition(string name)
    {
        var text = Text;
        var match = Regex.Match(text, $@"^[ \t]*def[ \t]+{Regex.Escape(name)}[ \t]*\(", RegexOptions.Multiline);
        if (!match.Success) return false;
        // Put the cursor on the first line of the body.
        var lineEnd = text.IndexOf('\n', match.Index);
        var bodyStart = lineEnd < 0 ? text.Length : lineEnd + 1;
        int from = bodyStart, to = bodyStart;
        if (bodyStart < text.Length)
        {
            var bodyEnd = text.IndexOf('\n', bodyStart);
            var line = text[bodyStart..(bodyEnd < 0 ? text.Length : bodyEnd)].TrimEnd('\r');
            var indent = line.Length - line.TrimStart(' ', '\t').Length;
            from = bodyStart + indent;
            to = bodyStart + Math.Max(indent, line.Length);
        }
        long start = Encoding.UTF8.GetByteCount(text.AsSpan(0, from)), end = Encoding.UTF8.GetByteCount(text.AsSpan(0, to));
        if (configured) Select(start, end);
        else
        {
            void Loaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
            {
                Control.Loaded -= Loaded;
                Select(start, end);
            }
            Control.Loaded += Loaded;
        }
        return true;
    }

    private void Select(long start, long end)
    {
        Editor.SetSel(start, end);
        Editor.ScrollRange(end, start);
    }

    /// The selected text (empty while the editor is not loaded).
    public string SelectedText
    {
        get
        {
            if (!configured) return "";
            var bytes = Encoding.UTF8.GetBytes(Text);
            var start = (int)Math.Clamp(Editor.SelectionStart, 0, bytes.Length);
            var end = (int)Math.Clamp(Editor.SelectionEnd, start, bytes.Length);
            return Encoding.UTF8.GetString(bytes, start, end - start);
        }
    }
}
