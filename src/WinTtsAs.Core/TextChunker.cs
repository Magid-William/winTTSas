using System.Text;
using System.Text.RegularExpressions;

namespace WinTtsAs.Core;

public static class TextNormalizer
{
    public static string Normalize(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var builder = new StringBuilder(normalized.Length);

        foreach (var ch in normalized)
        {
            if (ch == '\n' || ch == '\t' || !char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        var result = builder.ToString().Trim();
        return Regex.Replace(result, @"\n{3,}", "\n\n");
    }
}

public static class TextChunker
{
    private static readonly Regex SentenceBoundary = new(
        @"(?<=[\.\!\?…])\s+|\n{2,}",
        RegexOptions.Compiled);

    public static IReadOnlyList<string> Split(string text, int maxChars) =>
        Split(text, maxChars, maxChars);

    /// <summary>
    /// Splits text into chunks of at most <paramref name="maxChars"/>, except the
    /// first chunk, which is capped at <paramref name="firstMaxChars"/> so speech
    /// can start sooner. A smaller first chunk only adds a boundary; the remaining
    /// text still packs up to <paramref name="maxChars"/>.
    /// </summary>
    public static IReadOnlyList<string> Split(string text, int maxChars, int firstMaxChars)
    {
        maxChars = Math.Max(1, maxChars);
        firstMaxChars = firstMaxChars <= 0 || firstMaxChars > maxChars
            ? maxChars
            : firstMaxChars;

        var chunks = new List<string>();
        var current = new StringBuilder();
        var cap = firstMaxChars;

        void Flush()
        {
            if (current.Length == 0)
            {
                return;
            }

            chunks.Add(current.ToString());
            current.Clear();
            cap = maxChars;
        }

        foreach (var sentence in SentenceBoundary.Split(text))
        {
            if (string.IsNullOrWhiteSpace(sentence))
            {
                continue;
            }

            foreach (var piece in SplitLong(sentence.Trim(), maxChars))
            {
                var remaining = piece;
                while (remaining.Length > 0)
                {
                    if (current.Length == 0)
                    {
                        if (remaining.Length <= cap)
                        {
                            current.Append(remaining);
                            break;
                        }

                        var head = HeadAtWordBoundary(remaining, cap);
                        current.Append(head);
                        remaining = remaining[head.Length..].TrimStart();
                        Flush();
                        continue;
                    }

                    if (current.Length + 1 + remaining.Length <= cap)
                    {
                        current.Append(' ').Append(remaining);
                        break;
                    }

                    Flush();
                }
            }
        }

        Flush();
        return chunks.Count == 0 ? [text] : chunks;
    }

    private static string HeadAtWordBoundary(string value, int maxChars)
    {
        if (value.Length <= maxChars)
        {
            return value;
        }

        var cut = value.LastIndexOf(' ', Math.Min(value.Length - 1, maxChars - 1));
        return cut > 0 ? value[..cut] : value[..maxChars];
    }

    private static IEnumerable<string> SplitLong(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            yield return text;
            yield break;
        }

        var current = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length > maxChars)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                for (var i = 0; i < word.Length; i += maxChars)
                {
                    yield return word.Substring(i, Math.Min(maxChars, word.Length - i));
                }

                continue;
            }

            if (current.Length == 0)
            {
                current.Append(word);
            }
            else if (current.Length + 1 + word.Length <= maxChars)
            {
                current.Append(' ').Append(word);
            }
            else
            {
                yield return current.ToString();
                current.Clear();
                current.Append(word);
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }
}
