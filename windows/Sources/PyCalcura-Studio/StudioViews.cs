using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.UI.Text;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace PyCalcuraStudio;

// Reusable views of the studio tools in the "Calcura Studio" look (the view part of StudioSupport.swift): building
// blocks, toolbar rows, status dots, the step sidebar, metric cards, a segmented control and the job indicator.

// MARK: - Building blocks

public static class StudioUI
{
    public static FontFamily Mono => Drawing.Mono;

    public static Brush Muted => Theme.Muted.Brush;

    public static TextBlock Label(string text, double size = 12, FontWeight? weight = null, Brush? foreground = null,
                                  bool mono = false)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (foreground is not null) label.Foreground = foreground;
        if (mono) label.FontFamily = Mono;
        return label;
    }

    /// Wrapping, muted help text.
    public static TextBlock Note(string text, double size = 11) => new()
    {
        Text = text, FontSize = size, Foreground = Muted, TextWrapping = TextWrapping.Wrap, MaxWidth = 620,
        HorizontalAlignment = HorizontalAlignment.Left,
    };

    /// Small uppercase caption with an icon (Theme.caption on macOS).
    public static StackPanel Caption(string title, string? glyph = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (glyph is not null) row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 11, Foreground = Muted });
        row.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Style = (Style)Application.Current.Resources["StudioCaptionStyle"] });
        return row;
    }

    public static TextBox Field(string? placeholder = null, double? width = null, bool mono = true)
    {
        var field = new TextBox
        {
            PlaceholderText = placeholder ?? "", IsSpellCheckEnabled = false, TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center, MinWidth = 0,
        };
        if (mono) field.FontFamily = Mono;
        if (width is { } value) field.Width = value;
        return field;
    }

    /// A push button with an icon; `prominent` uses the accent style (the main action).
    public static Button Button(string title, string? glyph, Action? action, bool prominent = false, string? tip = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = title.Length == 0 ? 0 : 7 };
        if (glyph is not null) content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        if (title.Length > 0) content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, VerticalAlignment = VerticalAlignment.Center };
        if (prominent) button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        if (action is not null) button.Click += (_, _) => action();
        ToolTipService.SetToolTip(button, tip ?? title);
        AutomationProperties.SetName(button, title.Length > 0 ? title : tip ?? "");
        return button;
    }

    /// A small push button (text only).
    public static Button SmallButton(string title, Action? action, string? tip = null)
    {
        var button = new Button { Content = title, Padding = new Thickness(9, 3, 9, 4), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        if (action is not null) button.Click += (_, _) => action();
        if (tip is not null) ToolTipService.SetToolTip(button, tip);
        return button;
    }

    /// A borderless icon button (card headers: add, remove, refresh).
    public static Button IconButton(string glyph, string tip, Action? action)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 12 }, Style = (Style)Application.Current.Resources["StudioIconButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (action is not null) button.Click += (_, _) => action();
        ToolTipService.SetToolTip(button, tip);
        AutomationProperties.SetName(button, tip);
        return button;
    }

    public static StackPanel Row(IEnumerable<UIElement> views, double spacing = 8)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var view in views)
        {
            if (view is FrameworkElement element && element.VerticalAlignment == VerticalAlignment.Stretch) element.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(view);
        }
        return row;
    }

    public static StackPanel Column(IEnumerable<UIElement> views, double spacing = 8)
    {
        var column = new StackPanel { Spacing = spacing };
        foreach (var view in views) column.Children.Add(view);
        return column;
    }

    /// A row with views at the leading and at the trailing edge (the flexible spacer of an NSStackView).
    public static Grid Split(IEnumerable<UIElement> leading, IEnumerable<UIElement> trailing, double spacing = 8)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var first = Row(leading, spacing);
        var last = Row(trailing, spacing);
        Grid.SetColumn(last, 2);
        grid.Children.Add(first);
        grid.Children.Add(last);
        return grid;
    }

    /// A card with a caption, optional trailing accessories and content.
    public static Border Section(string title, string? glyph, UIElement content, IEnumerable<UIElement>? accessories = null,
                                 double padding = 12)
    {
        var header = Split([Caption(title, glyph)], accessories ?? [], 6);
        header.MinHeight = 24;
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(header);
        stack.Children.Add(content);
        return new Border
        {
            Style = (Style)Application.Current.Resources["StudioCardStyle"], Padding = new Thickness(padding, 10, padding, padding),
            Child = stack,
        };
    }

    /// A vertical scroll view whose stack fills the width; add sections to the stack.
    public static (ScrollViewer Scroll, StackPanel Stack) ScrollingColumn()
    {
        var stack = new StackPanel { Spacing = 12, Padding = new Thickness(14, 14, 14, 18) };
        var scroll = new ScrollViewer
        {
            Content = stack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        return (scroll, stack);
    }

    /// Two-column form (label, control) with right-aligned labels. Rows can be hidden with `SetRowVisible`.
    public static Grid Form(IEnumerable<(string Title, UIElement View)> rows, double labelWidth = 130)
    {
        var grid = new Grid { RowSpacing = 8, ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var index = 0;
        foreach (var (title, view) in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Label(title, 11.5, foreground: Muted);
            label.HorizontalAlignment = HorizontalAlignment.Right;
            label.TextAlignment = TextAlignment.Right;
            Grid.SetRow(label, index);
            grid.Children.Add(label);
            if (view is FrameworkElement element)
            {
                if (element.HorizontalAlignment == HorizontalAlignment.Stretch && element is not TextBlock) element.HorizontalAlignment = HorizontalAlignment.Left;
                element.VerticalAlignment = VerticalAlignment.Center;
            }
            Grid.SetRow((FrameworkElement)view, index);
            Grid.SetColumn((FrameworkElement)view, 1);
            grid.Children.Add(view);
            index += 1;
        }
        return grid;
    }

    /// Shows or hides one row of a `Form`.
    public static void SetRowVisible(Grid form, int row, bool visible)
    {
        foreach (var child in form.Children.OfType<FrameworkElement>())
        {
            if (Grid.GetRow(child) == row) child.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    /// A thin separator line (horizontal when `vertical` is false).
    public static Border Line(bool vertical = false, double length = double.NaN) => new()
    {
        Background = Theme.Resource("StudioCardBorderBrush"), Width = vertical ? 1 : length, Height = vertical ? length : 1,
        VerticalAlignment = vertical ? VerticalAlignment.Center : VerticalAlignment.Stretch,
    };

    public static FontIcon Icon(string glyph, Theme.Pair tint, double size = 12) => new()
    {
        Glyph = glyph, FontSize = size, Foreground = tint.Brush, VerticalAlignment = VerticalAlignment.Center,
    };
}

/// Segoe Fluent Icons glyphs of the studio tools.
public static class StudioGlyphs
{
    public const string Optimizer = "";
    public const string Network = "";
    public const string Table = "";
    public const string Function = "";
    public const string Sliders = "";
    public const string Play = "";
    public const string Stop = "";
    public const string Seal = "";
    public const string Check = "";
    public const string Save = "";
    public const string Document = "";
    public const string Error = "";
    public const string Warning = "";
    public const string Success = "";
    public const string Clock = "";
    public const string Ellipsis = "";
    public const string Settings = "";
    public const string Add = "";
    public const string Remove = "";
    public const string Refresh = "";
    public const string Chart = "";
    public const string Grid = "";
    public const string List = "";
    public const string Weight = "";
    public const string Target = "";
    public const string Sum = "";
}

// MARK: - Toolbar row

/// Horizontal bar of buttons and labels above a pane (Run, Stop, Save, …): leading views and trailing views.
public sealed class StudioToolbarRow : Grid
{
    public Grid Bar { get; }

    public StudioToolbarRow(IEnumerable<UIElement> leading, IEnumerable<UIElement>? trailing = null, bool header = true)
    {
        Bar = StudioUI.Split(leading, trailing ?? [], 8);
        Bar.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(Bar);
        Padding = new Thickness(12, 6, 12, 6);
        MinHeight = 38;
        if (header) Background = Theme.Resource("StudioCardHeaderBrush");
    }

    /// A vertical separator between toolbar groups.
    public static Border Separator() => StudioUI.Line(vertical: true, length: 20);
}

// MARK: - Status dot

/// A small coloured dot; `Pulsing` fades it in and out (running states).
public sealed class StudioStatusDot : Grid
{
    private readonly Ellipse dot = new() { Width = 9, Height = 9 };
    private readonly Storyboard pulse = new() { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };
    private Theme.Pair color = Theme.Muted;
    private bool pulsing;

    public StudioStatusDot()
    {
        VerticalAlignment = VerticalAlignment.Center;
        Children.Add(dot);
        var fade = new DoubleAnimation { From = 1, To = 0.3, Duration = new Duration(TimeSpan.FromMilliseconds(700)) };
        Storyboard.SetTarget(fade, dot);
        Storyboard.SetTargetProperty(fade, "Opacity");
        pulse.Children.Add(fade);
        dot.Fill = color.Brush;
        ActualThemeChanged += (_, _) => dot.Fill = color.Brush;
    }

    public Theme.Pair Color
    {
        get => color;
        set
        {
            color = value;
            dot.Fill = value.Brush;
        }
    }

    public bool Pulsing
    {
        get => pulsing;
        set
        {
            if (pulsing == value) return;
            pulsing = value;
            if (value) pulse.Begin();
            else
            {
                pulse.Stop();
                dot.Opacity = 1;
            }
        }
    }
}

// MARK: - Segmented control

/// A row of exclusive toggle buttons (NSSegmentedControl).
public sealed class StudioSegmented : StackPanel
{
    private readonly List<ToggleButton> buttons = [];
    private int selected = -1;

    /// Called when the user picks a segment (not for `Selected` assignments).
    public Action<int>? OnChange { get; set; }

    public StudioSegmented(params string[] labels)
    {
        Orientation = Orientation.Horizontal;
        Spacing = 0;
        VerticalAlignment = VerticalAlignment.Center;
        for (var index = 0; index < labels.Length; index++)
        {
            var position = index;
            var button = new ToggleButton
            {
                Content = labels[index], Padding = new Thickness(10, 4, 10, 5), FontSize = 12,
                CornerRadius = new CornerRadius(index == 0 ? 4 : 0, index == labels.Length - 1 ? 4 : 0,
                                                index == labels.Length - 1 ? 4 : 0, index == 0 ? 4 : 0),
            };
            button.Click += (_, _) =>
            {
                Selected = position;
                OnChange?.Invoke(position);
            };
            buttons.Add(button);
            Children.Add(button);
        }
        Selected = 0;
    }

    public int Selected
    {
        get => selected;
        set
        {
            selected = value;
            for (var index = 0; index < buttons.Count; index++) buttons[index].IsChecked = index == value;
        }
    }

    public bool IsEnabled
    {
        get => buttons.All(button => button.IsEnabled);
        set { foreach (var button in buttons) button.IsEnabled = value; }
    }
}

// MARK: - Step sidebar

/// Vertical list of the tool's steps (Data → Model → … → Validation) with a status dot per step.
public sealed class StepSidebar : UserControl
{
    public enum Status { None, Ok, Warning, Error, Running }

    public sealed class Step(string id, string title, string glyph, string? subtitle = null)
    {
        public string Id { get; } = id;
        public string Title { get; set; } = title;
        public string Glyph { get; set; } = glyph;
        public string? Subtitle { get; set; } = subtitle;
        public Status Status { get; set; }
        public bool Enabled { get; set; } = true;
    }

    /// Called when the user picks a step (not for `Select` calls without `notify`).
    public Action<int, Step>? OnSelect { get; set; }
    public IReadOnlyList<Step> Steps => steps;
    public int SelectedIndex { get; private set; }
    private List<Step> steps;
    private readonly StackPanel stack = new() { Spacing = 2, Padding = new Thickness(8, 10, 8, 10) };
    private bool reloadPending;

    public StepSidebar(IEnumerable<Step> steps, string? title = null)
    {
        this.steps = [.. steps];
        var frame = new Border { Background = Theme.Resource("StudioCardHeaderBrush") };
        MinWidth = 170;
        var column = new StackPanel { Spacing = 6, Padding = new Thickness(0, title is null ? 0 : 12, 0, 0) };
        if (title is not null)
        {
            var caption = StudioUI.Caption(title);
            caption.Margin = new Thickness(16, 0, 0, 0);
            column.Children.Add(caption);
        }
        column.Children.Add(stack);
        frame.Child = column;
        Content = frame;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, title ?? "Steps");
        KeyDown += SidebarKeyDown;
        ActualThemeChanged += (_, _) => Reload();
        Reload();
    }

    public void SetSteps(IEnumerable<Step> steps)
    {
        this.steps = [.. steps];
        SelectedIndex = Math.Min(SelectedIndex, Math.Max(this.steps.Count - 1, 0));
        Reload();
    }

    /// Selects a step; `notify` also calls `OnSelect`.
    public void Select(int index, bool notify = false)
    {
        if (index < 0 || index >= steps.Count) return;
        SelectedIndex = index;
        Reload();
        if (notify) OnSelect?.Invoke(index, steps[index]);
    }

    public void Select(string id, bool notify = false)
    {
        var index = steps.FindIndex(step => step.Id == id);
        if (index >= 0) Select(index, notify);
    }

    public Step? SelectedStep => SelectedIndex >= 0 && SelectedIndex < steps.Count ? steps[SelectedIndex] : null;

    public void SetStatus(Status status, string id) => Update(id, step => step.Status = status);
    public void SetEnabled(bool enabled, string id) => Update(id, step => step.Enabled = enabled);
    public void SetSubtitle(string? subtitle, string id) => Update(id, step => step.Subtitle = subtitle);

    private void Update(string id, Action<Step> change)
    {
        var step = steps.FirstOrDefault(item => item.Id == id);
        if (step is null) return;
        var before = (step.Status, step.Enabled, step.Subtitle);
        change(step);
        if (before != (step.Status, step.Enabled, step.Subtitle)) ScheduleReload();
    }

    /// Several updates in a row rebuild the rows once.
    private void ScheduleReload()
    {
        if (reloadPending) return;
        reloadPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            reloadPending = false;
            Reload();
        });
    }

    private void Reload()
    {
        stack.Children.Clear();
        for (var index = 0; index < steps.Count; index++) stack.Children.Add(Row(steps[index], index));
    }

    private Border Row(Step step, int index)
    {
        var selected = index == SelectedIndex;
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon
        {
            Glyph = step.Glyph, FontSize = 13, Foreground = selected ? Theme.Accent.Brush : Theme.Muted.Brush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock
        {
            Text = step.Title, FontSize = 12.5, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = selected ? Theme.Text.Brush : Theme.Muted.Brush, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrEmpty(step.Subtitle))
        {
            labels.Children.Add(new TextBlock
            {
                Text = step.Subtitle, FontSize = 10.5, Foreground = Theme.Muted.Brush, TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);
        var dot = new StudioStatusDot { Visibility = step.Status == Status.None ? Visibility.Collapsed : Visibility.Visible };
        dot.Color = step.Status switch
        {
            Status.Ok => Theme.Success,
            Status.Warning => Theme.Amber,
            Status.Error => Theme.Danger,
            _ => Theme.Accent,
        };
        dot.Pulsing = step.Status == Status.Running;
        Grid.SetColumn(dot, 2);
        grid.Children.Add(dot);
        var row = new Border
        {
            Child = grid, CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 6, 10, 6), MinHeight = 32,
            Background = selected ? Theme.AccentSoft.Brush : Theme.Transparent, Opacity = step.Enabled ? 1 : 0.45,
        };
        ToolTipService.SetToolTip(row, string.IsNullOrEmpty(step.Subtitle) ? step.Title : $"{step.Title} – {step.Subtitle}");
        var state = step.Status switch
        {
            Status.Ok => ", done",
            Status.Warning => ", needs attention",
            Status.Error => ", has errors",
            Status.Running => ", running",
            _ => "",
        };
        AutomationProperties.SetName(row, $"Step {index + 1}: {step.Title}{state}");
        AutomationProperties.SetAutomationControlType(row, AutomationControlType.RadioButton);
        row.PointerEntered += (_, _) => { if (!selected && step.Enabled) row.Background = Theme.Resource("StudioCardBorderBrush"); };
        row.PointerExited += (_, _) => { if (!selected) row.Background = Theme.Transparent; };
        row.Tapped += (_, _) =>
        {
            if (!step.Enabled) return;
            Select(index, notify: true);
            Focus(FocusState.Pointer);
        };
        return row;
    }

    private void SidebarKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var delta = args.Key switch { VirtualKey.Down => 1, VirtualKey.Up => -1, _ => 0 };
        if (delta == 0) return;
        var index = SelectedIndex + delta;
        while (index >= 0 && index < steps.Count && !steps[index].Enabled) index += delta;
        if (index >= 0 && index < steps.Count) Select(index, notify: true);
        args.Handled = true;
    }
}

// MARK: - Metric card

/// Small card with a caption, a large value and a subtitle (e.g. "R²  0.987  validation").
public sealed class MetricCard : UserControl
{
    private readonly TextBlock titleLabel = new() { FontSize = 10, FontWeight = FontWeights.Bold, CharacterSpacing = 40 };
    private readonly TextBlock valueLabel = new()
    {
        FontSize = 18, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly TextBlock subtitleLabel = new() { FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border bar = new() { Width = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 2, 0, 2) };
    private Theme.Pair tint;
    private string title = "";

    public MetricCard(string title, string value = StudioFormatting.Missing, string subtitle = "", Theme.Pair? tint = null)
    {
        this.tint = tint ?? Theme.Accent;
        var card = new Border { Style = (Style)Application.Current.Resources["StudioCardStyle"], Padding = new Thickness(8, 9, 10, 9) };
        MinWidth = 100;
        var column = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        column.Children.Add(titleLabel);
        column.Children.Add(valueLabel);
        column.Children.Add(subtitleLabel);
        var grid = new Grid { ColumnSpacing = 9 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(bar);
        Grid.SetColumn(column, 1);
        grid.Children.Add(column);
        card.Child = grid;
        Content = card;
        Title = title;
        Value = value;
        Subtitle = subtitle;
        ApplyColors();
        ActualThemeChanged += (_, _) => ApplyColors();
    }

    public string Title
    {
        get => title;
        set
        {
            title = value;
            titleLabel.Text = value.ToUpperInvariant();
            UpdateAccessibility();
        }
    }

    public string Value
    {
        get => valueLabel.Text;
        set
        {
            valueLabel.Text = value;
            UpdateAccessibility();
        }
    }

    public string Subtitle
    {
        get => subtitleLabel.Text;
        set
        {
            subtitleLabel.Text = value;
            subtitleLabel.Visibility = StudioUI.Visible(value.Length > 0);
            UpdateAccessibility();
        }
    }

    public Theme.Pair Tint
    {
        get => tint;
        set
        {
            tint = value;
            ApplyColors();
        }
    }

    /// A tooltip for the whole card (e.g. the full status message).
    public string? Tip
    {
        set => ToolTipService.SetToolTip(this, string.IsNullOrEmpty(value) ? null : value);
    }

    private void ApplyColors()
    {
        bar.Background = tint.Brush;
        valueLabel.Foreground = tint.Brush;
        titleLabel.Foreground = Theme.Muted.Brush;
        subtitleLabel.Foreground = Theme.Muted.Brush;
    }

    private void UpdateAccessibility() =>
        AutomationProperties.SetName(this, $"{title}: {valueLabel.Text} {subtitleLabel.Text}".Trim());
}

// MARK: - Job indicator

/// Compact job indicator for the status bar: kind icon, title, progress, step and a stop button.
public sealed class StudioJobIndicator : StackPanel
{
    public Action? OnStop { get; set; }
    public Action? OnShow { get; set; }
    private readonly FontIcon icon = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock title = new()
    {
        FontSize = 11, FontWeight = FontWeights.SemiBold, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly ProgressBar progress = new() { Width = 110, IsIndeterminate = true, Minimum = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock step = new() { FontSize = 10.5, FontFamily = StudioUI.Mono, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button stop;

    public StudioJobIndicator()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 6;
        VerticalAlignment = VerticalAlignment.Center;
        stop = StudioUI.IconButton("", "Stop the running job", () => OnStop?.Invoke());
        stop.Padding = new Thickness(4, 2, 4, 2);
        foreach (var child in new UIElement[] { icon, title, progress, step, stop }) Children.Add(child);
        Visibility = Visibility.Collapsed;
        Background = Theme.Transparent;
        Tapped += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject source && IsInside(source, stop)) return;
            OnShow?.Invoke();
        };
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current == container) return true;
        }
        return false;
    }

    public void Show(StudioJobInfo? job)
    {
        if (job is null)
        {
            progress.IsIndeterminate = false;
            Visibility = Visibility.Collapsed;
            return;
        }
        Visibility = Visibility.Visible;
        icon.Glyph = job.Kind == "training" ? StudioGlyphs.Network : StudioGlyphs.Optimizer;
        icon.Foreground = Theme.Accent.Brush;
        stop.Foreground = Theme.Danger.Brush;
        step.Foreground = Theme.Muted.Brush;
        title.Text = job.Title;
        string text;
        if (job.Total is { } total && total > 0)
        {
            progress.IsIndeterminate = false;
            progress.Maximum = total;
            progress.Value = Math.Min(job.Step, total);
            text = $"{job.Step}/{total}";
        }
        else
        {
            progress.IsIndeterminate = true;
            text = job.Step > 0 ? job.Step.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        }
        if (job.Elapsed > 0) text += (text.Length == 0 ? "" : " · ") + StudioFormatting.Duration(job.Elapsed);
        step.Text = text;
        ToolTipService.SetToolTip(this, $"{job.Title} – click to show its window");
        AutomationProperties.SetName(this, $"Job running: {job.Title}, {text}");
    }
}
