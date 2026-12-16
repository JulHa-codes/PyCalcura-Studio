using System.Text;
using Microsoft.UI.Xaml;
using WinUIEditor;

namespace PyCalcuraStudio;

/// Read-only console output (Scintilla): standard output in the text colour, errors in red. Output arrives in
/// batches every 25 ms and the view keeps the last 180,000 bytes once it grows past 220,000.
public sealed class ConsoleView
{
    private const int StylePlain = 0;
    private const int StyleError = 1;
    private const int StyleDefault = 32;
    private const int Limit = 220_000;
    private const int Keep = 180_000;

    public CodeEditorControl Control { get; } = new();
    private readonly List<(string Text, bool IsError)> pending = [];
    private readonly DispatcherQueueTimerHolder timer;
    private bool configured;

    public ConsoleView()
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Control, "Console output");
        Control.Loaded += (_, _) => Configure();
        timer = new DispatcherQueueTimerHolder(TimeSpan.FromMilliseconds(25), Flush);
    }

    private Editor Editor => Control.Editor;

    private void Configure()
    {
        if (configured) return;
        configured = true;
        Editor.SetILexer(0);
        Editor.WrapMode = Wrap.Word;
        HideMargins();
        Editor.CaretLineVisible = false;
        Editor.ReadOnly = true;
        Editor.UndoCollection = false;
        // The text is styled when appended; anything else stays plain.
        Editor.StyleNeeded += (_, args) =>
        {
            Editor.StartStyling(Editor.EndStyled, 0);
            Editor.SetStyling(args.Position - Editor.EndStyled, StylePlain);
        };
        Control.DefaultColorsChanged += (_, _) => ApplyColors();
        ApplyColors();
        // The control applies its own defaults (line numbers) after Loaded.
        Control.DispatcherQueue.TryEnqueue(ApplyColors);
        Flush();
    }

    public void ApplyColors()
    {
        if (!configured) return;
        Editor.StyleSetFont(StyleDefault, "Cascadia Mono");
        Editor.StyleSetSize(StyleDefault, 10);
        Editor.StyleSetFore(StyleDefault, Theme.Text.Bgr);
        Editor.StyleSetBack(StyleDefault, Theme.Console.Bgr);
        Editor.StyleClearAll();
        Editor.StyleSetFore(StyleError, Theme.ErrorText.Bgr);
        Editor.SetMarginBackN(0, Theme.Console.Bgr);
        HideMargins();
    }

    /// No line numbers: the control resizes its number margin when lines change, so margin 0 becomes a symbol margin.
    private void HideMargins()
    {
        Editor.SetMarginTypeN(0, MarginType.Symbol);
        for (var margin = 0; margin < 5; margin++) Editor.SetMarginWidthN(margin, 0);
    }

    public void Append(string text, bool isError)
    {
        if (text.Length == 0) return;
        pending.Add((text, isError));
        timer.Schedule();
    }

    /// The whole console text (smoke checks).
    public string Text => configured ? EditorText.Of(Editor) : string.Concat(pending.Select(entry => entry.Text));

    public void Clear()
    {
        pending.Clear();
        if (!configured) return;
        Editor.ReadOnly = false;
        Editor.ClearAll();
        Editor.ReadOnly = true;
    }

    private void Flush()
    {
        if (!configured || pending.Count == 0) return;
        var entries = pending.ToArray();
        pending.Clear();
        Editor.ReadOnly = false;
        foreach (var (text, isError) in entries)
        {
            var start = Editor.TextLength;
            var length = Encoding.UTF8.GetByteCount(text);
            Editor.AppendText(length, text);
            Editor.StartStyling(start, 0);
            Editor.SetStyling(length, isError ? StyleError : StylePlain);
        }
        if (Editor.TextLength > Limit)
        {
            // Cut at a line start so no character is split.
            var cut = Editor.PositionFromLine(Editor.LineFromPosition(Editor.TextLength - Keep));
            Editor.DeleteRange(0, cut);
        }
        if (Editor.GetMarginWidthN(0) != 0) HideMargins();
        Editor.ReadOnly = true;
        Editor.ScrollRange(Editor.TextLength, Editor.TextLength);
        Editor.DocumentEnd();
    }
}

/// A one-shot timer on the UI thread: `Schedule` runs the action once after the delay.
public sealed class DispatcherQueueTimerHolder
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private bool scheduled;

    public DispatcherQueueTimerHolder(TimeSpan delay, Action action)
    {
        timer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = delay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            scheduled = false;
            action();
        };
    }

    public void Schedule()
    {
        if (scheduled) return;
        scheduled = true;
        timer.Start();
    }

    public void Cancel()
    {
        scheduled = false;
        timer.Stop();
    }
}
