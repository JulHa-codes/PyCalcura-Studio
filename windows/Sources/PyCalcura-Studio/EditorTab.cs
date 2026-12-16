using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WinUIEditor;

namespace PyCalcuraStudio;

/// One Python editor tab: a Scintilla editor (WinUIEdit) with Python highlighting, breakpoints in the margin,
/// the execution line of the debugger and a hover inspector for variables.
///
/// Scintilla positions are UTF-8 byte offsets; line numbers in this class are 1-based like the worker's.
public sealed partial class EditorTab
{
    private const int BreakpointMarker = 1;
    private const int ExecutionMarker = 2;
    private const int ExecutionLineMarker = 3;
    private const int LineNumberMargin = 0;
    private const int SymbolMargin = 1;
    private const int StyleDefault = 32;
    private const int StyleLineNumber = 33;
    private const int StylePlain = 0;
    private const int StyleKeyword = 1;
    private const int StyleString = 2;
    private const int StyleNumber = 3;
    private const int StyleComment = 4;

    public CodeEditorControl Control { get; } = new();
    public TabViewItem Item { get; } = new();
    public string? Path { get; private set; }
    public string Name { get; }
    public bool IsDirty { get; private set; }
    public int? ExecutionLine { get; private set; }
    public bool AllowsBreakpointChanges { get; set; } = true;

    /// Called after the user toggles a breakpoint.
    public Action? OnBreakpointsChange { get; set; }
    /// Called when the tab title or the unsaved marker changes.
    public Action? OnLabelChange { get; set; }
    /// Describes the variable under the pointer; null when there is nothing to show.
    public Func<string, Task<string?>>? OnHover { get; set; }

    private readonly Flyout hover = new();
    private readonly TextBlock hoverText = new()
    {
        FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
        MaxWidth = 560, IsTextSelectionEnabled = true,
    };
    private long hoverPosition = -1;
    private bool loading;

    public EditorTab(string? path, string name, string source, bool isDirty = false)
    {
        Path = path is null ? null : System.IO.Path.GetFullPath(path);
        Name = name;
        IsDirty = isDirty;
        Item.IsClosable = true;
        hover.Content = hoverText;
        hover.ShouldConstrainToRootBounds = false;
        // Until the control is loaded (a tab that was never shown), Text and saving use the pending source.
        pendingSource = source;
        Control.Loaded += (_, _) => Configure(source);
        AutomationName("Python editor");
        UpdateLabel();
    }

    private bool configured;
    /// True once the editor control is loaded and shows the text (markers such as breakpoints need it).
    public bool IsLoaded => configured;
    private string? pendingSource;

    private void AutomationName(string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Control, name);

    private Editor Editor => Control.Editor;

    private void Configure(string source)
    {
        if (configured) return;
        configured = true;
        // Container lexing: this class styles the text itself (StyleNeeded) with the rules of the macOS editor.
        Editor.SetILexer(0);
        Editor.UseTabs = false;
        Editor.TabWidth = 4;
        Editor.Indent = 4;
        Editor.MouseDwellTime = 350;
        Editor.WrapMode = Wrap.None;
        Editor.SetMarginTypeN(LineNumberMargin, MarginType.Number);
        Editor.SetMarginTypeN(SymbolMargin, MarginType.Symbol);
        Editor.SetMarginMaskN(LineNumberMargin, 0);
        Editor.SetMarginMaskN(SymbolMargin, (1 << BreakpointMarker) | (1 << ExecutionMarker));
        Editor.SetMarginWidthN(SymbolMargin, 16);
        for (var margin = 2; margin < 5; margin++) Editor.SetMarginWidthN(margin, 0);
        Editor.SetMarginSensitiveN(LineNumberMargin, true);
        Editor.SetMarginSensitiveN(SymbolMargin, true);
        Editor.SetMarginCursorN(LineNumberMargin, CursorShape.Arrow);
        Editor.SetMarginCursorN(SymbolMargin, CursorShape.Arrow);
        Editor.MarkerDefine(BreakpointMarker, MarkerSymbol.Circle);
        Editor.MarkerDefine(ExecutionMarker, MarkerSymbol.ShortArrow);
        Editor.MarkerDefine(ExecutionLineMarker, MarkerSymbol.Background);
        ApplyColors();
        Control.DefaultColorsChanged += (_, _) => ApplyColors();
        Editor.StyleNeeded += (_, args) => Highlight(args.Position);
        Editor.MarginClick += (_, args) => ToggleBreakpoint(LineAt(args.Position));
        Editor.SavePointLeft += (_, _) => SetDirty(true);
        Editor.SavePointReached += (_, _) => SetDirty(false);
        Editor.Modified += (_, args) =>
        {
            // Lines added or removed: the marker set (breakpoints) moved with the text.
            if (args.LinesAdded != 0) UpdateLineNumberWidth();
        };
        Editor.UpdateUI += (_, _) => CloseHover();
        Editor.DwellStart += (_, args) => DwellStarted(args.Position, args.X, args.Y);
        Editor.DwellEnd += (_, _) => CloseHover();
        SetText(pendingSource ?? source, keepDirty: IsDirty);
        pendingSource = null;
    }

    /// Colours of the current light or dark theme (called again when the theme changes).
    public void ApplyColors()
    {
        if (!configured) return;
        Editor.StyleSetFont(StyleDefault, "Cascadia Mono");
        Editor.StyleSetSize(StyleDefault, 10);
        Editor.StyleSetFore(StyleDefault, Theme.Text.Bgr);
        Editor.StyleSetBack(StyleDefault, Theme.Card.Bgr);
        Editor.StyleClearAll();
        Editor.StyleSetFore(StyleKeyword, Theme.Keyword.Bgr);
        Editor.StyleSetFore(StyleString, Theme.String.Bgr);
        Editor.StyleSetFore(StyleNumber, Theme.Number.Bgr);
        Editor.StyleSetFore(StyleComment, Theme.Comment.Bgr);
        Editor.StyleSetFore(StyleLineNumber, Theme.GutterText.Bgr);
        Editor.StyleSetBack(StyleLineNumber, Theme.Gutter.Bgr);
        Editor.SetMarginBackN(SymbolMargin, Theme.Gutter.Bgr);
        Editor.MarkerSetFore(BreakpointMarker, Theme.Danger.Bgr);
        Editor.MarkerSetBack(BreakpointMarker, Theme.Danger.Bgr);
        Editor.MarkerSetFore(ExecutionMarker, Theme.Amber.Bgr);
        Editor.MarkerSetBack(ExecutionMarker, Theme.Amber.Bgr);
        Editor.MarkerSetBack(ExecutionLineMarker, Theme.Bgr(Theme.Dark ? 0x4A3A1Au : 0xFFEFD2u));
        Editor.Colourise(0, -1);
        UpdateLineNumberWidth();
    }

    private void UpdateLineNumberWidth()
    {
        if (!configured) return;
        var digits = Math.Max(3, Editor.LineCount.ToString().Length);
        Editor.SetMarginWidthN(LineNumberMargin, Editor.TextWidth(StyleLineNumber, new string('9', digits + 1)));
    }

    // MARK: Text

    public string Text
    {
        get => configured ? EditorText.Of(Editor) : pendingSource ?? "";
        set => SetText(value, keepDirty: false);
    }

    private void SetText(string source, bool keepDirty)
    {
        if (!configured)
        {
            pendingSource = source;
            return;
        }
        loading = true;
        Editor.EOLMode = source.Contains("\r\n") ? EndOfLine.CrLf : EndOfLine.Lf;
        Editor.SetText(source);
        Editor.EmptyUndoBuffer();
        Editor.SetSavePoint();
        loading = false;
        UpdateLineNumberWidth();
        if (keepDirty) SetDirty(true);
    }

    /// Appends text at the end, as an undoable edit (import tool → editor).
    public void Append(string text)
    {
        if (!configured)
        {
            pendingSource = (pendingSource ?? "") + text;
            return;
        }
        Editor.AppendText(Encoding.UTF8.GetByteCount(text), text);
        Editor.ScrollRange(Editor.TextLength, Editor.TextLength);
    }

    public bool IsEditable
    {
        get => !configured || !Editor.ReadOnly;
        set { if (configured) Editor.ReadOnly = !value; }
    }

    public void Focus() => Control.Focus(FocusState.Programmatic);

    /// Tab title without the unsaved marker.
    public string DisplayName => Path is null ? Name : System.IO.Path.GetFileName(Path);

    /// File name passed to the worker: the path, or `<name>` for an unsaved script.
    public string Filename => Path ?? $"<{Name}>";

    /// Resolved path for debugger breakpoints (links resolved like on macOS).
    public string DebugFilename
    {
        get
        {
            if (Path is null) return Filename;
            try
            {
                var info = new FileInfo(Path);
                return info.ResolveLinkTarget(true)?.FullName ?? info.FullName;
            }
            catch (IOException)
            {
                return Path;
            }
        }
    }

    public int SelectedLine => configured ? LineAt(Editor.CurrentPos) : 1;

    private int LineAt(long position) => (int)Editor.LineFromPosition(position) + 1;

    public void Save(string destination)
    {
        File.WriteAllText(destination, Text, new UTF8Encoding(false));
        Path = System.IO.Path.GetFullPath(destination);
        if (configured) Editor.SetSavePoint();
        SetDirty(false);
        UpdateLabel();
    }

    private void SetDirty(bool value)
    {
        if (loading || IsDirty == value) return;
        IsDirty = value;
        UpdateLabel();
    }

    private void UpdateLabel()
    {
        Item.Header = DisplayName + (IsDirty ? " •" : "");
        ToolTipService.SetToolTip(Item, Path ?? Name);
        OnLabelChange?.Invoke();
    }

    // MARK: Breakpoints and execution line

    /// Lines (1-based) with a breakpoint; Scintilla moves the markers with the text.
    public SortedSet<int> Breakpoints
    {
        get
        {
            var result = new SortedSet<int>();
            if (!configured) return result;
            var line = Editor.MarkerNext(0, 1 << BreakpointMarker);
            while (line >= 0)
            {
                result.Add((int)line + 1);
                line = Editor.MarkerNext(line + 1, 1 << BreakpointMarker);
            }
            return result;
        }
    }

    public void ToggleBreakpoint(int line)
    {
        if (!configured || !AllowsBreakpointChanges || line < 1 || line > Editor.LineCount) return;
        var index = line - 1;
        if ((Editor.MarkerGet(index) & (1 << BreakpointMarker)) != 0) Editor.MarkerDelete(index, BreakpointMarker);
        else Editor.MarkerAdd(index, BreakpointMarker);
        OnBreakpointsChange?.Invoke();
    }

    public void RevealExecutionLine(int? line)
    {
        ExecutionLine = line;
        if (!configured) return;
        Editor.MarkerDeleteAll(ExecutionMarker);
        Editor.MarkerDeleteAll(ExecutionLineMarker);
        if (line is { } value && value >= 1 && value <= Editor.LineCount)
        {
            Editor.MarkerAdd(value - 1, ExecutionMarker);
            Editor.MarkerAdd(value - 1, ExecutionLineMarker);
            Editor.EnsureVisible(value - 1);
            var position = Editor.PositionFromLine(value - 1);
            Editor.ScrollRange(position, position);
        }
    }

    // MARK: Python highlighting (same tokens as the macOS editor)

    [GeneratedRegex("""#[^\r\n]*|"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*'|\b(?:and|as|assert|async|await|break|case|class|continue|def|del|elif|else|except|False|finally|for|from|global|if|import|in|is|lambda|match|None|nonlocal|not|or|pass|raise|return|True|try|type|while|with|yield)\b|\b(?:\d+(?:\.\d*)?(?:[eE][+-]?\d+)?j?)\b""")]
    private static partial Regex Tokens();

    private void Highlight(long end)
    {
        var firstLine = Editor.LineFromPosition(Editor.EndStyled);
        var lastLine = Editor.LineFromPosition(end);
        for (var line = firstLine; line <= lastLine; line++)
        {
            var start = Editor.PositionFromLine(line);
            var text = Editor.GetLine(line);
            var bytes = Encoding.UTF8.GetByteCount(text);
            Editor.StartStyling(start, 0);
            var cursor = 0;
            // Extremely long generated lines stay editable: only their beginning is scanned.
            var scanned = text.Length > 16_384 ? text[..16_384] : text;
            foreach (Match match in Tokens().Matches(scanned))
            {
                if (match.Index > cursor) Editor.SetStyling(Encoding.UTF8.GetByteCount(text.AsSpan(cursor, match.Index - cursor)), StylePlain);
                var style = match.Value[0] switch
                {
                    '#' => StyleComment,
                    '"' or '\'' => StyleString,
                    >= '0' and <= '9' => StyleNumber,
                    _ => StyleKeyword,
                };
                Editor.SetStyling(Encoding.UTF8.GetByteCount(match.Value), style);
                cursor = match.Index + match.Length;
            }
            var styled = Encoding.UTF8.GetByteCount(text.AsSpan(0, cursor));
            if (bytes > styled) Editor.SetStyling(bytes - styled, StylePlain);
        }
    }

    // MARK: Hover inspector

    private async void DwellStarted(long position, int x, int y)
    {
        if (position < 0 || OnHover is null) return;
        var start = Editor.WordStartPosition(position, true);
        var end = Editor.WordEndPosition(position, true);
        if (end <= start) return;
        var line = Editor.LineFromPosition(start);
        var lineStart = Editor.PositionFromLine(line);
        var text = Editor.GetLine(line);
        var from = CharIndex(text, start - lineStart);
        var to = CharIndex(text, end - lineStart);
        if (to <= from) return;
        var name = text[from..to];
        // Attribute names (after a dot) and numbers are not variables.
        if (!IsIdentifier(name) || (from > 0 && text[from - 1] == '.')) return;
        hoverPosition = start;
        var description = await OnHover(name);
        if (description is null || hoverPosition != start) return;
        hoverText.Text = description;
        var scale = Control.XamlRoot?.RasterizationScale ?? 1;
        hover.ShowAt(Control, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(x / scale, y / scale + 12),
            ShowMode = FlyoutShowMode.Transient,
        });
    }

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && !char.IsDigit(name[0]) && name.All(character => character == '_' || char.IsLetterOrDigit(character));

    /// UTF-16 index of a UTF-8 byte offset inside `text`.
    private static int CharIndex(string text, long byteOffset)
    {
        var bytes = 0L;
        for (var index = 0; index < text.Length; index++)
        {
            if (bytes >= byteOffset) return index;
            var width = char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? 4
                : text[index] < 0x80 ? 1 : text[index] < 0x800 ? 2 : 3;
            if (width == 4) index++;
            bytes += width;
        }
        return text.Length;
    }

    public void CloseHover()
    {
        hoverPosition = -1;
        if (hover.IsOpen) hover.Hide();
    }
}
