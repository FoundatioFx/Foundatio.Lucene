using System.Buffers;

namespace Foundatio.Lucene;

/// <summary>
/// Escaping helpers for Lucene query text.
/// </summary>
public static class QueryText
{
    private static readonly SearchValues<char> SpecialCharacters = SearchValues.Create("+-!(){}[]^\"~*?:\\/&|<> \t\r\n");
    private static readonly SearchValues<char> TimeCharacters = SearchValues.Create("0123456789-:T.+");
    private static readonly SearchValues<char> PhraseSpecialCharacters = SearchValues.Create("\"\\");

    /// <summary>
    /// Whether text before a colon reads as the start of a time (<c>10</c>, <c>2024-01-01T10:30</c>) rather than as a
    /// field name.
    /// </summary>
    internal static bool IsTimePrefix(ReadOnlySpan<char> text)
    {
        return text.Length > 0 && char.IsAsciiDigit(text[0]) && char.IsAsciiDigit(text[^1])
            && text.IndexOfAnyExcept(TimeCharacters) < 0;
    }

    /// <summary>
    /// Removes backslash escapes from <paramref name="text"/>. A trailing lone backslash is preserved.
    /// </summary>
    public static string Unescape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Unescape(text.AsSpan(), text);
    }

    /// <summary>
    /// Removes backslash escapes from <paramref name="text"/>. When there is nothing to unescape,
    /// <paramref name="original"/> is returned (if provided) to avoid an allocation.
    /// </summary>
    internal static string Unescape(ReadOnlySpan<char> text, string? original = null)
    {
        if (text.IndexOf('\\') < 0)
            return original ?? text.ToString();

        Span<char> buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        return buffer[..UnescapeInto(text, buffer)].ToString();
    }

    private static int UnescapeInto(ReadOnlySpan<char> text, Span<char> buffer)
    {
        int written = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
                c = text[++i];

            buffer[written++] = c;
        }

        return written;
    }

    /// <summary>
    /// Unescapes into a new memory block, or returns <paramref name="text"/> unchanged when it has no escapes.
    /// </summary>
    internal static ReadOnlyMemory<char> UnescapeMemory(ReadOnlyMemory<char> text)
    {
        var span = text.Span;
        if (span.IndexOf('\\') < 0)
            return text;

        var buffer = new char[span.Length];
        return buffer.AsMemory(0, UnescapeInto(span, buffer));
    }

    /// <summary>
    /// Escapes all characters that have special meaning in an unquoted Lucene term, including whitespace. Text that is
    /// exactly an operator (<c>AND</c>, <c>OR</c>, <c>NOT</c>) is escaped too, so the result always parses as one term.
    /// </summary>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return IsOperator(text) ? "\\" + text : EscapeCore(text, SpecialCharacters, escapeWhiteSpace: true);
    }

    /// <summary>
    /// Escapes the characters that have special meaning inside a quoted phrase (<c>"</c> and <c>\</c>).
    /// </summary>
    public static string EscapePhrase(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return EscapeCore(text, PhraseSpecialCharacters, escapeWhiteSpace: false);
    }

    /// <summary>
    /// Whether <paramref name="text"/> is read as an operator when it is written unescaped.
    /// </summary>
    internal static bool IsOperator(string text) => text is "AND" or "OR" or "NOT";

    private static string EscapeCore(string text, SearchValues<char> special, bool escapeWhiteSpace)
    {
        System.Text.StringBuilder? builder = null;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (special.Contains(c) || escapeWhiteSpace && char.IsWhiteSpace(c))
                (builder ??= new System.Text.StringBuilder(text.Length + 4).Append(text, 0, i)).Append('\\');
            builder?.Append(c);
        }

        return builder?.ToString() ?? text;
    }
}
