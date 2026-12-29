using System.Text;

namespace Typebeat.Web.Search;

/// <summary>
/// The text a search compares: Latin letters without their accents and every apostrophe straight, so that "beyonce" finds
/// Beyoncé and "don't" a title with a curly one. This is for what was typed; the maps go through the database's
/// <c>search_fold</c> (101_search_folding.sql), which has to answer the same. The game's song select folds alike
/// (<c>SearchTextFolding</c>). Other scripts stay as they are: ガ is not カ with a mark.
/// </summary>
public static class SearchFold
{
    public static string Fold(string text)
    {
        if (Ascii.IsValid(text))
            return text;

        var folded = new StringBuilder(text.Length);
        bool afterLatinLetter = false;

        foreach (char c in text)
        {
            // An accent written as a character of its own, behind its letter.
            if (afterLatinLetter && isAccent(c))
                continue;

            folded.Append(fold(c));
            afterLatinLetter = char.IsAsciiLetter(c) || isLatinWithAccents(c);
        }

        return folded.ToString();
    }

    private static char fold(char c)
    {
        if (c is '\u2018' or '\u2019')
            return '\'';

        if (!isLatinWithAccents(c))
            return c;

        string letter = c.ToString().Normalize(NormalizationForm.FormD);
        return letter.Skip(1).All(isAccent) ? letter[0] : c;
    }

    private static bool isLatinWithAccents(char c) => c is >= '\u00C0' and <= '\u024F' or >= '\u1E00' and <= '\u1EFF';

    private static bool isAccent(char c) => c is >= '\u0300' and <= '\u036F';

    /// <summary>
    /// The POSIX regular expression for <paramref name="folded"/> as whole words, as the game reads quotes: "rap" is not in
    /// "trap". An end that is no letter or digit needs no edge, and a quote that is not closed yet (<paramref name="open"/>)
    /// may still go on.
    /// </summary>
    public static string WholeWords(string folded, bool open = false)
    {
        var pattern = new StringBuilder();

        foreach (char c in folded)
        {
            // Escaped before a letter, a backslash would be an instruction.
            if (char.IsAscii(c) && !char.IsAsciiLetterOrDigit(c))
                pattern.Append('\\');
            pattern.Append(c);
        }

        if (Rune.DecodeFromUtf16(folded, out var first, out _) == System.Buffers.OperationStatus.Done && isWord(first))
            pattern.Insert(0, @"\y");
        if (!open && Rune.DecodeLastFromUtf16(folded, out var last, out _) == System.Buffers.OperationStatus.Done && isWord(last))
            pattern.Append(@"\y");

        return pattern.ToString();
    }

    private static bool isWord(Rune rune) => Rune.IsLetterOrDigit(rune) || rune.Value == '_';
}
