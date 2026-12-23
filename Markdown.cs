using System.Text;
using System.Windows;
using System.Windows.Documents;

namespace Olive;

/// <summary>
/// Converts between Markdown and the page, which holds one paragraph per line of the file.
/// Bold (**), italic (*) and underline (&lt;u&gt;, as Markdown has none of its own) become real
/// formatting. Everything else, such as headings and lists, stays on the page as typed.
/// A line is only converted if writing it back would reproduce it exactly.
/// </summary>
public static class Markdown
{
    [Flags] enum Style : byte { None = 0, Italic = 1, Bold = 2, Underline = 4 }

    const string Escapable = "\\*`<";

    // ------------------------------------------------------------ Page level

    public static void Load(FlowDocument page, string text)
    {
        page.Blocks.Clear();
        bool inFence = false;
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.TrimStart();
            bool fence = trimmed.StartsWith("```") || trimmed.StartsWith("~~~");
            bool code = inFence || fence || line.StartsWith("    ") || line.StartsWith('\t');
            if (fence) inFence = !inFence;
            page.Blocks.Add(ToParagraph(line, code));
        }
    }

    public static string Save(FlowDocument page)
    {
        var lines = new List<string>();
        var text = new StringBuilder();
        var styles = new List<Style>();

        void EndLine()
        {
            lines.Add(WriteLine(text.ToString(), [.. styles]));
            text.Clear();
            styles.Clear();
        }
        void Walk(InlineCollection inlines, bool underlined)
        {
            foreach (Inline inline in inlines)
            {
                bool under = underlined || inline is Underline ||
                    inline.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true;
                if (inline is Run run)
                {
                    Style style = (under ? Style.Underline : 0)
                        | (run.FontWeight.ToOpenTypeWeight() >= 600 ? Style.Bold : 0)
                        | (run.FontStyle != FontStyles.Normal ? Style.Italic : 0);
                    text.Append(run.Text);
                    styles.AddRange(Enumerable.Repeat(style, run.Text.Length));
                }
                else if (inline is Span span) Walk(span.Inlines, under);
                else if (inline is LineBreak) EndLine();
            }
        }
        void WalkBlocks(BlockCollection blocks)
        {
            foreach (Block block in blocks)
            {
                if (block is Section section) WalkBlocks(section.Blocks);
                else if (block is Paragraph paragraph)
                {
                    Walk(paragraph.Inlines, false);
                    EndLine();
                }
            }
        }
        WalkBlocks(page.Blocks);
        return string.Join('\n', lines);
    }

    static Paragraph ToParagraph(string line, bool literal)
    {
        var paragraph = new Paragraph();
        if (literal || Parse(line) is not { } parsed || parsed.Styles.All(s => s == 0)
            || WriteLine(parsed.Text, parsed.Styles) != line)
        {
            if (line.Length > 0) paragraph.Inlines.Add(new Run(line));
            return paragraph;
        }
        var (text, styles) = parsed;
        for (int start = 0, end; start < text.Length; start = end)
        {
            for (end = start + 1; end < text.Length && styles[end] == styles[start]; end++) { }
            var run = new Run(text[start..end]);
            if (styles[start].HasFlag(Style.Bold)) run.FontWeight = FontWeights.Bold;
            if (styles[start].HasFlag(Style.Italic)) run.FontStyle = FontStyles.Italic;
            if (styles[start].HasFlag(Style.Underline)) run.TextDecorations = TextDecorations.Underline;
            paragraph.Inlines.Add(run);
        }
        return paragraph;
    }

    // ------------------------------------------------------------ Line level

    static string WriteLine(string text, Style[] styles)
    {
        styles = [.. styles];
        // "**word **" is not bold in Markdown: the markers must hug the words.
        TrimSpaces(text, styles, Style.Bold);
        TrimSpaces(text, styles, Style.Italic);

        // A line without formatting is Markdown as typed, and is left alone.
        if (styles.All(s => s == 0)) return text;

        // Escape literal asterisks and so on only when they would be misread.
        string plain = Emit(text, styles, escape: false);
        return Parse(plain) is { } p && p.Text == text && p.Styles.SequenceEqual(styles)
            ? plain
            : Emit(text, styles, escape: true);
    }

    static void TrimSpaces(string text, Style[] styles, Style flag)
    {
        for (int i = 0; i < text.Length; i++)
            if (char.IsWhiteSpace(text[i]) && (i == 0 || !styles[i - 1].HasFlag(flag))) styles[i] &= ~flag;
        for (int i = text.Length - 1; i >= 0; i--)
            if (char.IsWhiteSpace(text[i]) && (i == text.Length - 1 || !styles[i + 1].HasFlag(flag))) styles[i] &= ~flag;
    }

    static string Emit(string text, Style[] styles, bool escape)
    {
        var output = new StringBuilder();
        Style current = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            Style next = i < text.Length ? styles[i] : 0;
            Style change = current ^ next;
            if (change.HasFlag(Style.Underline) && current.HasFlag(Style.Underline)) output.Append("</u>");
            output.Append('*', (int)(change & (Style.Bold | Style.Italic)));   // 1, 2 or 3
            if (change.HasFlag(Style.Underline) && next.HasFlag(Style.Underline)) output.Append("<u>");
            current = next;
            if (i == text.Length) break;
            if (escape && Escapable.Contains(text[i])) output.Append('\\');
            output.Append(text[i]);
        }
        return output.ToString();
    }

    /// <summary>
    /// Reads one line. A run of one, two or three asterisks toggles italic, bold or both.
    /// Null if a marker is never closed.
    /// </summary>
    static (string Text, Style[] Styles)? Parse(string s)
    {
        var text = new StringBuilder();
        var styles = new List<Style>();
        Style state = 0;
        int i = 0;

        void Literal(int length)
        {
            text.Append(s, i, length);
            styles.AddRange(Enumerable.Repeat(state, length));
            i += length;
        }
        int RunLength(int at)
        {
            int end = at;
            while (end < s.Length && s[end] == s[at]) end++;
            return end - at;
        }

        while (i < s.Length)
        {
            if (s[i] == '\\' && i + 1 < s.Length && Escapable.Contains(s[i + 1]))
            {
                i++;
                Literal(1);
            }
            else if (s[i] == '`')
            {
                // Nothing inside `code` is a marker.
                int ticks = RunLength(i), close = i + ticks;
                while (close < s.Length && !(s[close] == '`' && RunLength(close) == ticks))
                    close += s[close] == '`' ? RunLength(close) : 1;
                Literal(close < s.Length ? close + ticks - i : ticks);
            }
            else if (!state.HasFlag(Style.Underline) && string.CompareOrdinal(s, i, "<u>", 0, 3) == 0)
            {
                state |= Style.Underline;
                i += 3;
            }
            else if (state.HasFlag(Style.Underline) && string.CompareOrdinal(s, i, "</u>", 0, 4) == 0)
            {
                state &= ~Style.Underline;
                i += 4;
            }
            else if (s[i] == '*')
            {
                int stars = RunLength(i);
                Style toggled = stars <= 3 ? (Style)stars : 0;
                bool opens = (toggled & ~state) != 0, closes = (toggled & state) != 0;
                bool wordAfter = i + stars < s.Length && !char.IsWhiteSpace(s[i + stars]);
                bool wordBefore = i > 0 && !char.IsWhiteSpace(s[i - 1]);
                if (toggled == 0 || (opens && !wordAfter) || (closes && !wordBefore)) Literal(stars);
                else
                {
                    state ^= toggled;
                    i += stars;
                }
            }
            else Literal(1);
        }
        return state == 0 ? (text.ToString(), styles.ToArray()) : null;
    }
}
