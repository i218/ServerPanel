using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ServerPanel.App.Services;

namespace ServerPanel.App.Views;

/// <summary>Строка консоли в цветах сервера: <see cref="Spans"/> превращаются в куски текста; выделять и копировать можно.</summary>
public sealed class ConsoleText : SelectableTextBlock
{
    public static readonly StyledProperty<IReadOnlyList<ConsoleSpan>?> SpansProperty =
        AvaloniaProperty.Register<ConsoleText, IReadOnlyList<ConsoleSpan>?>(nameof(Spans));

    private static readonly Dictionary<string, IBrush> Brushes = [];

    public IReadOnlyList<ConsoleSpan>? Spans
    {
        get => GetValue(SpansProperty);
        set => SetValue(SpansProperty, value);
    }

    // Оформление — как у обычного SelectableTextBlock
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SpansProperty) return;

        var inlines = new InlineCollection();
        foreach (var span in Spans ?? [])
        {
            var run = new Run(span.Text);
            if (span.Color is { } color) run.Foreground = BrushFor(color);
            if (span.Bold) run.FontWeight = FontWeight.Bold;
            inlines.Add(run);
        }

        Inlines = inlines;
    }

    // Кистей мало (палитра сервера), держим по одной на цвет
    private static IBrush BrushFor(string color)
    {
        lock (Brushes)
        {
            if (Brushes.Count >= 1024) Brushes.Clear();
            if (!Brushes.TryGetValue(color, out var brush))
                Brushes[color] = brush = new ImmutableSolidColorBrush(Color.Parse(color));
            return brush;
        }
    }
}
