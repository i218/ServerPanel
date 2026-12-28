using System.Globalization;
using System.Text;

namespace ServerPanel.App.Services;

/// <summary>Кусок строки консоли одного цвета; <see cref="Color"/> <c>null</c> — цвет текста темы.</summary>
public sealed record ConsoleSpan(string Text, string? Color, bool Bold);

/// <summary>
/// Цвета строки консоли, как их рисует терминал сервера: SGR-последовательности ANSI (16 цветов, 256 цветов,
/// truecolor, жирный, сброс) и коды Minecraft <c>§0–§f</c>, <c>§l</c>, <c>§r</c>, <c>§x§r§r§g§g§b§b</c>.
/// Фон, курсив и подчёркивание не рисуются: консоль окна однофонная. Остальные escape-последовательности
/// пропускаются. Тёмные цвета палитры осветлены, чтобы читаться на тёмном фоне окна.
/// </summary>
public static class ConsoleColors
{
    // 16 цветов ANSI: 0–7 обычные, 8–15 яркие (Velocity кладёт §e, §a, §c в 11, 10, 9)
    private static readonly string[] Ansi16 =
    [
        "#5C6370", "#E06C75", "#4FBF6A", "#D8A23A", "#5B8DEF", "#C678DD", "#3FB6C6", "#C9D1D9",
        "#8B949E", "#FF6B6B", "#5CE07A", "#F2D45C", "#7FB2FF", "#F28BEE", "#5CDCE6", "#FFFFFF"
    ];

    // Коды Minecraft §0–§f; §0 и §1 осветлены: чёрный и тёмно-синий не видны на тёмном фоне
    private static readonly string[] Minecraft =
    [
        "#5C6370", "#4A6BFF", "#00AA00", "#00AAAA", "#D03A3A", "#B44CB4", "#FFAA00", "#AAAAAA",
        "#7A7A7A", "#5555FF", "#55FF55", "#55FFFF", "#FF5555", "#FF55FF", "#FFFF55", "#FFFFFF"
    ];

    public static IReadOnlyList<ConsoleSpan> Parse(string line)
    {
        var spans = new List<ConsoleSpan>();
        var text = new StringBuilder();
        string? color = null;
        var bold = false;

        void Flush()
        {
            if (text.Length == 0) return;
            spans.Add(new ConsoleSpan(text.ToString(), color, bold));
            text.Clear();
        }

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\u001b' && i + 1 < line.Length && line[i + 1] is ']' or 'P' or '^' or '_')
            {
                // Ignore OSC/DCS strings, including terminal hyperlinks and window-title controls.
                i += 2;
                while (i < line.Length && line[i] != '\a' && !(line[i] == '\u001b' && i + 1 < line.Length && line[i + 1] == '\\')) i++;
                if (i < line.Length && line[i] == '\u001b') i++;
                continue;
            }
            if (c == '\u001b' && i + 1 < line.Length && line[i + 1] == '[')
            {
                var end = i + 2;
                while (end < line.Length && line[end] is >= '0' and <= '?') end++;
                while (end < line.Length && line[end] is >= ' ' and <= '/') end++;
                if (end >= line.Length) break;
                if (line[end] == 'm')
                {
                    Flush();
                    ApplySgr(line[(i + 2)..end], ref color, ref bold);
                }

                i = end;
                continue;
            }

            if (c == '§' && i + 1 < line.Length)
            {
                var code = char.ToLowerInvariant(line[i + 1]);
                if (code == 'x' && TryHex(line, i + 2, out var hex))
                {
                    Flush();
                    color = hex;
                    i += 13;
                    continue;
                }

                var index = "0123456789abcdef".IndexOf(code);
                if (index >= 0 || code is 'k' or 'l' or 'm' or 'n' or 'o' or 'r')
                {
                    Flush();
                    if (index >= 0)
                    {
                        // Как в игре: цвет сбрасывает начертание
                        color = Minecraft[index];
                        bold = false;
                    }
                    else if (code == 'l') bold = true;
                    else if (code == 'r')
                    {
                        color = null;
                        bold = false;
                    }

                    i++;
                    continue;
                }
            }

            if (c == '\u001b') { if (i + 1 < line.Length) i++; continue; }
            if (!char.IsControl(c) || c == '\t') text.Append(c);
        }

        Flush();
        return spans;
    }

    public static string Plain(string line) => string.Concat(Parse(line).Select(span => span.Text));

    private static void ApplySgr(string parameters, ref string? color, ref bool bold)
    {
        if (parameters.Contains(':')) parameters = string.Join(';', parameters.Split(';').SelectMany(part =>
        {
            var values = part.Split(':');
            return values.Length == 6 && values[0] is "38" or "48" && values[1] == "2"
                ? values.Take(2).Concat(values.Skip(3)) : values;
        }));
        var codes = parameters.Length == 0
            ? [0]
            : parameters.Split(';').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        for (var k = 0; k < codes.Length; k++)
        {
            switch (codes[k])
            {
                case 0:
                    color = null;
                    bold = false;
                    break;
                case 1:
                    bold = true;
                    break;
                case 22:
                    bold = false;
                    break;
                case >= 30 and <= 37:
                    color = Ansi16[codes[k] - 30];
                    break;
                case >= 90 and <= 97:
                    color = Ansi16[codes[k] - 90 + 8];
                    break;
                case 39:
                    color = null;
                    break;
                case 38 when k + 2 < codes.Length && codes[k + 1] == 5:
                    color = Indexed(codes[k + 2]);
                    k += 2;
                    break;
                case 38 when k + 4 < codes.Length && codes[k + 1] == 2:
                    color = Rgb(codes[k + 2], codes[k + 3], codes[k + 4]);
                    k += 4;
                    break;
                case 48 when k + 2 < codes.Length && codes[k + 1] == 5:
                    k += 2; // фон не рисуем
                    break;
                case 48 when k + 4 < codes.Length && codes[k + 1] == 2:
                    k += 4;
                    break;
            }
        }
    }

    /// <summary>Палитра xterm на 256 цветов: 0–15 базовые, 16–231 куб 6×6×6, 232–255 серые.</summary>
    private static string Indexed(int n)
    {
        if (n is >= 0 and < 16) return Ansi16[n];
        if (n is >= 16 and <= 231)
        {
            n -= 16;
            int Level(int v) => v == 0 ? 0 : 55 + v * 40;
            return Rgb(Level(n / 36), Level(n / 6 % 6), Level(n % 6));
        }

        var grey = n is >= 232 and <= 255 ? 8 + (n - 232) * 10 : 200;
        return Rgb(grey, grey, grey);
    }

    private static string Rgb(int r, int g, int b)
        => string.Create(CultureInfo.InvariantCulture, $"#{Math.Clamp(r, 0, 255):X2}{Math.Clamp(g, 0, 255):X2}{Math.Clamp(b, 0, 255):X2}");

    // §x§R§R§G§G§B§B: шесть пар «§ и шестнадцатеричная цифра» после §x
    private static bool TryHex(string line, int start, out string hex)
    {
        hex = "";
        if (start + 12 > line.Length) return false;
        var digits = new StringBuilder(6);
        for (var k = 0; k < 6; k++)
        {
            var at = start + k * 2;
            if (line[at] != '§' || !Uri.IsHexDigit(line[at + 1])) return false;
            digits.Append(char.ToUpperInvariant(line[at + 1]));
        }

        hex = "#" + digits;
        return true;
    }

    /// <summary>Первые <paramref name="count"/> символов текста с их цветами.</summary>
    public static IReadOnlyList<ConsoleSpan> Take(IReadOnlyList<ConsoleSpan> spans, int count)
    {
        var result = new List<ConsoleSpan>();
        foreach (var span in spans)
        {
            if (count <= 0) break;
            result.Add(span.Text.Length <= count ? span : span with { Text = span.Text[..count] });
            count -= span.Text.Length;
        }

        return result;
    }

    /// <summary>Отрезать первые <paramref name="count"/> символов текста (отметку времени и т. п.), сохранив цвета остального.</summary>
    public static IReadOnlyList<ConsoleSpan> Skip(IReadOnlyList<ConsoleSpan> spans, int count)
    {
        if (count <= 0) return spans;
        var result = new List<ConsoleSpan>(spans.Count);
        foreach (var span in spans)
        {
            if (count >= span.Text.Length)
            {
                count -= span.Text.Length;
                continue;
            }

            result.Add(count > 0 ? span with { Text = span.Text[count..] } : span);
            count = 0;
        }

        return result;
    }
}
