using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Typebeat.Web.Packages.Lyrics;

namespace Typebeat.Web.Songs;

/// <summary>One spelling of a title or an artist as a key (<see cref="SongText.Key"/>). <paramref name="Weight"/> is 1
/// for the whole name and less for a part of it, which is weaker evidence.</summary>
public readonly record struct NameKey(string Key, double Weight);

/// <summary>
/// How song titles, artists and lyrics are folded before they are compared. Mappers write the same song in many ways
/// ("Watson (feat. Oslo Green) Cut ver", "さよならテンダー　Cover. LOLUET"), so a name is compared as every spelling it
/// may hold, and a map's words as the short phrases in them. The outside song list (<see cref="SongCatalogue"/>) is
/// built and read with the same folding: a change to <see cref="Key"/> or <see cref="StripNotes"/> needs its
/// <see cref="SongCatalogue.FormatVersion"/> raised.
/// </summary>
public static class SongText
{
    /// <summary>Raised when <see cref="Phrases"/> would give a stored map other phrases, so that they are read again.</summary>
    public const int PhrasesVersion = 1;

    /// <summary>The longest name read. Nothing real is longer, and a name can arrive from a client.</summary>
    public const int MaxNameLength = 512;

    private const RegexOptions regex_options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    // ---- names ----

    /// <summary>The letters and digits of a name, lower-case, without accents or spaces: "Beyoncé, JAY‐Z" is "beyoncejayz".</summary>
    public static string Key(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        if (text.Length > MaxNameLength)
            text = text[..MaxNameLength];

        Span<char> ascii = stackalloc char[MaxNameLength];
        int length = 0;

        foreach (char c in text)
        {
            if (c >= 0x80 || c == '&')
                return keyOf(Fold(text));

            if (char.IsAsciiLetterOrDigit(c))
                ascii[length++] = char.ToLowerInvariant(c);
        }

        return new string(ascii[..length]);
    }

    private static string keyOf(string folded)
    {
        var key = new StringBuilder(folded.Length);

        foreach (var rune in folded.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || isVoicingMark(rune.Value))
                key.Append(rune);
            else if (rune.Value == '&')
                key.Append("and");
        }

        return key.ToString();
    }

    /// <summary>Lower-case, full-width and other compatibility forms made plain, accents dropped (kana keep their voicing).</summary>
    public static string Fold(string text)
    {
        var folded = new StringBuilder(text.Length);

        foreach (char c in normalize(text, NormalizationForm.FormKC))
        {
            char lower = char.ToLowerInvariant(c);

            if (lower < 0x80 || lower > 0x1FFF && !char.IsSurrogate(lower))
            {
                folded.Append(lower);
                continue;
            }

            switch (lower)
            {
                case 'ß': folded.Append("ss"); break;
                case 'æ': folded.Append("ae"); break;
                case 'œ': folded.Append("oe"); break;
                case 'þ': folded.Append("th"); break;
                case 'ø': folded.Append('o'); break;
                case 'ł': folded.Append('l'); break;
                case 'đ' or 'ð': folded.Append('d'); break;
                case 'ı': folded.Append('i'); break;
                default:
                    foreach (char part in char.IsSurrogate(lower) ? lower.ToString() : lower.ToString().Normalize(NormalizationForm.FormD))
                    {
                        if (CharUnicodeInfo.GetUnicodeCategory(part) is not UnicodeCategory.NonSpacingMark)
                            folded.Append(part);
                    }

                    break;
            }
        }

        return folded.ToString();
    }

    private static string normalize(string text, NormalizationForm form)
    {
        try
        {
            return text.Normalize(form);
        }
        catch (ArgumentException)
        {
            // Half of a surrogate pair: make the rest usable.
            return new string(text.Where(c => !char.IsSurrogate(c)).ToArray()).Normalize(form);
        }
    }

    private static bool isVoicingMark(int c) => c is 0x3099 or 0x309A;

    private const string brackets = @"[\(\[\{【「『〔（［][^\)\]\}】」』〕）］]*[\)\]\}】」』〕）］]";

    private static readonly Regex bracketed = new(brackets, regex_options);

    // What a note says when it only names a version of the song, which every version shares.
    private static readonly Regex version_note = new(
        @"^\W*(?:the\s+)?(?:(?:full|short|cut|sped[\s-]?up|speed[\s-]?up|slowed|nightcore|daycore|hyper|tv|anime|movie|album|single|radio"
        + @"|extended|original|clean|explicit|instrumental|acoustic|live|demo|nostalgia|easier|school|official|music|lyrics?|video|audio"
        + @"|visuali[sz]er|mv|hd|hq|4k|ver(?:sion|\.)?|edit|mix|size|cover|english|japanese|polish|spanish|russian|german|french|korean"
        + @"|chinese|portuguese|italian|re-?master(?:ed)?|wip|heavy|with|and|&|\+|for|op|ed|opening|ending|theme|reverb|reverbed|ost|from"
        + @"|part|pt|loop|loopable|x?\d+(?:\.\d+)?x?|x)(?:\W+|$))+$", regex_options);

    private static readonly Regex remix = new(
        @"\bre-?mix(?:ed)?\b|\brmx\b|\bboot-?leg\b|\bmash-?\s?up\b|\bmedley\b|\bmega-?mix\b|\bflip\b|\bvip\b|\bre-?work\b|\bcompilation\b"
        + @"|\bparody\b|\bhard-?style\b|\bhard-?core\b|\bfrench-?core\b|\bdnb\b|\bd&b\b|\bdrum\s*(?:and|&|n)\s*bass\b|\bdub-?step\b", regex_options);

    // Only the speed is another one, whatever the note calls it.
    private static readonly Regex speed_remix = new(@"\b(?:nightcore|daycore|sped[\s-]?up|speed[\s-]?up|slowed)\s+re-?mix\b", regex_options);

    private static readonly Regex named_mix = new(@"\bmix\s*$", regex_options);
    private static readonly Regex plain_mix = new(
        @"\b(?:original|extended|radio|album|single|main|full|short|long|clean|stereo|mono|nightcore|sped[\s-]?up|slowed|instrumental|vocal|acoustic)\s+mix\s*$",
        regex_options);

    /// <summary>
    /// Whether a title says it is a song of its own although it is made from another: a remix (whatever the genre), a
    /// bootleg, a mashup, a medley, a parody. By the site's rule those never share a song with what they are made from,
    /// and their words cannot show it.
    /// </summary>
    public static bool IsRemix(string? title) => !string.IsNullOrEmpty(title) && saysRemix(Fold(limited(title)));

    private static bool saysRemix(string folded) => remix.IsMatch(folded) && remix.IsMatch(speed_remix.Replace(folded, " "));

    /// <summary>
    /// The same, or whether a note names some mix. "(Hearteye Mix)" is likely a remix too, but "(Movie Mix)" is the song
    /// itself, so of these only the mapper can tell.
    /// </summary>
    public static bool IsOwnSong(string? title)
    {
        if (string.IsNullOrEmpty(title))
            return false;

        title = Fold(limited(title));

        return saysRemix(title) || bracketed.EnumerateMatches(title) is var notes && anyNamedMix(title, notes);
    }

    private static bool anyNamedMix(string title, Regex.ValueMatchEnumerator notes)
    {
        foreach (var note in notes)
        {
            var words = title.AsSpan(note.Index + 1, note.Length - 2);

            if (named_mix.IsMatch(words) && !plain_mix.IsMatch(words))
                return true;
        }

        return false;
    }

    // Not "(Russian Roulette)": the language is all the note is about.
    private static readonly Regex translated = new(
        @"^[\W_]*(?:(?:the|full|official|short|cut|tv|and|ver(?:sion|\.)?|cover(?:ed)?|lyrics?|dub(?:bed)?|sub(?:bed)?|size|in)\W+)*"
        + @"(?:english|japanese|korean|chinese|mandarin|cantonese|spanish|latino?|castellano|portuguese|french|german|italian|polish"
        + @"|russian|ukrainian|swedish|dutch|turkish|vietnamese|thai|indonesian|hebrew|arabic|hungarian|eng|jp|jpn|kor|kr|esp|pt|rus?)"
        + @"(?:\W+(?:the|full|official|short|cut|tv|and|ver(?:sion|\.)?|cover(?:ed)?|lyrics?|dub(?:bed)?|sub(?:bed)?|size|by|vocals?)\b.*)?[\W_]*$", regex_options);

    /// <summary>Whether a title has a note naming a language ("USSEEWA (English Cover)"), so that its words are likely not the original's.</summary>
    public static bool IsTranslation(string? title)
    {
        if (string.IsNullOrEmpty(title))
            return false;

        title = Fold(limited(title));

        foreach (var note in bracketed.EnumerateMatches(title))
        {
            if (translated.IsMatch(title.AsSpan(note.Index + 1, note.Length - 2)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// A title without its bracketed notes: "Clarity (Live) [feat. Foxes]" is "Clarity". A note that makes the title a
    /// song of its own (<see cref="IsOwnSong"/>) stays, and so does the only text there is.
    /// </summary>
    public static string StripNotes(string title)
    {
        if (title.AsSpan().IndexOfAny("([{【「『〔（［") < 0)
            return title;

        string bare = spaces.Replace(bracketed.Replace(title, note => IsOwnSong(note.Value) ? note.Value : " "), " ").Trim();

        return Key(bare).Length > 0 ? bare : title;
    }

    private static readonly Regex spaces = new(@"\s+", regex_options);
    private static readonly Regex featuring = new(@"\s*[\(\[]?\b(?:feat|ft|featuring|prod|w/)\b.*$", regex_options);
    private static readonly Regex extension = new(@"\.(?:mp4|mp3|wav|ogg|flac)$", regex_options);
    private static readonly Regex tail_note = new(@"\s*-[^-]+-\s*$|\s+(?:cover\b|covered\s+by\b|arr\b|mv\b).*$|(?<=\p{Lo})mv\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex note_about_credit = new(@"^\s*(?:feat|ft|prod|with)\b|(?:remix|cover|mix|ver\.?|version)\s*$", regex_options);
    private static readonly Regex credit_in_note = new(@"^\s*(?:cover\s+by\s+)?(.+?)(?:'s)?\s+cover\s*$|^\s*cover\s+by\s+(.+)$", regex_options);
    private static readonly Regex title_separator = new(@"\s+[-\u2013\u2014|/~]\s+|\s*[|]\s*|\s/|/\s|~|:\s+|,\s+(?=arr)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex by_someone = new(@"^(.{3,}?)\s+by\s+(.{3,})$", regex_options);
    private static readonly Regex quoted = new(@"^.*?[""“”'『「](.{3,}?)[""“”'』」].*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    private static readonly Regex artist_separator = new(
        @"\s*(?:,|;|/|\||&|\+|×|、|・|\bfeat\b\.?|\bft\b\.?|\bfeaturing\b|\bwith\b|\bprod\b\.?|\bvs\b\.?|\bx\b|\band\b|\be\b|\by\b|\bby\b|@|\(|\)|\[|\]|（|）)\s*",
        regex_options);

    /// <summary>
    /// Every spelling of a map's title worth comparing, strongest first: the whole title, then the title without its
    /// notes, its featured artists, a version named at the end, and the parts around a dash or in quotes.
    /// </summary>
    public static IReadOnlyList<NameKey> TitleKeys(params IEnumerable<string?> titles)
    {
        var keys = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (string? each in titles)
        {
            string title = tidy(each);

            if (title.Length == 0)
                continue;

            add(title, 1);
            title = extension.Replace(title, "");
            add(title, 1);

            string bare = spaces.Replace(bracketed.Replace(title, " "), " ").Trim();
            add(bare, 1);
            add(featuring.Replace(bare, ""), 0.98);
            add(featuring.Replace(title, ""), 0.98);

            string trimmed = tail_note.Replace(bare, "");
            add(trimmed, 0.95);

            foreach (var note in bracketed.Matches(title).Select(m => m.Value[1..^1]))
            {
                if (!version_note.IsMatch(note) && !note_about_credit.IsMatch(note))
                    add(note, 0.75);
            }

            foreach (string part in title_separator.Split(bare))
            {
                if (version_note.IsMatch(part))
                    continue;

                add(featuring.Replace(part, ""), 0.85);
                add(withoutVersion(featuring.Replace(part, "")), 0.8);
            }

            if (by_someone.Match(bare) is { Success: true } by)
                add(by.Groups[1].Value, 0.85);

            if (quoted.Match(title) is { Success: true } inner)
                add(inner.Groups[1].Value, 0.8);

            add(withoutVersion(bare), 0.9);
        }

        return ordered(keys);

        // "Neon Nights cut ver" is "Neon Nights".
        static string withoutVersion(string text)
        {
            string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int count = words.Length;

            while (count > 1 && version_note.IsMatch(words[count - 1]))
                count--;

            return string.Join(' ', words[..count]);
        }

        void add(string text, double weight)
        {
            string key = Key(text);

            if (key.Length > 0 && weight > keys.GetValueOrDefault(key))
                keys[key] = weight;
        }
    }

    /// <summary>The most an artist weighs who is named in the title only.</summary>
    public const double FromTitle = 0.85;

    /// <summary>
    /// Every spelling of a map's artists worth comparing: the whole credit, then each artist named in it, and the ones
    /// a title names ("Clementine (grentperez cover)", "Locus Iste by Anton Bruckner", "Synth Rider - Neon Nights").
    /// </summary>
    public static IReadOnlyList<NameKey> ArtistKeys(IEnumerable<string?> artists, IEnumerable<string?>? titles = null)
    {
        var keys = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (string? each in artists)
        {
            string artist = tidy(each);

            if (artist.Length == 0)
                continue;

            add(artist, 1);
            add(bracketed.Replace(artist, " "), 1);

            foreach (string part in artist_separator.Split(artist))
                add(part, 0.95);
        }

        foreach (string? each in titles ?? [])
        {
            string title = tidy(each);

            foreach (Match note in bracketed.Matches(title))
            {
                if (credit_in_note.Match(note.Value[1..^1]) is { Success: true } credit)
                    add(credit.Groups[1].Success ? credit.Groups[1].Value : credit.Groups[2].Value, FromTitle);
            }

            string bare = bracketed.Replace(title, " ").Trim();

            if (by_someone.Match(bare) is { Success: true } by)
                add(by.Groups[2].Value, 0.7);

            // Videos are called "Synth Rider - Neon Nights", or the other way round.
            if (title_separator.Split(bare) is { Length: > 1 } parts)
            {
                foreach (string part in parts.Where(p => !version_note.IsMatch(p)))
                    add(part, FromTitle);
            }
        }

        return ordered(keys);

        void add(string text, double weight)
        {
            string key = Key(text);

            if (key.Length > 0 && weight > keys.GetValueOrDefault(key))
                keys[key] = weight;
        }
    }

    private static IReadOnlyList<NameKey> ordered(Dictionary<string, double> keys)
        => keys.OrderByDescending(k => k.Value).Select(k => new NameKey(k.Key, k.Value)).ToList();

    private static string limited(string text) => text.Length > MaxNameLength ? text[..MaxNameLength] : text;

    private static string tidy(string? text)
        => string.IsNullOrWhiteSpace(text) ? "" : normalize(limited(text), NormalizationForm.FormKC).Replace('\u2019', '\'').Trim();

    // ---- other scripts ----

    /// <summary>
    /// A name in another script as the key of how it sounds, or null for one in Latin letters or that cannot be read. The
    /// usual ways of writing one sound agree ("Gotoubun", "Gotobun"). Chinese characters are read as Japanese ones.
    /// </summary>
    public static string? SoundKey(string text)
    {
        if (!Romaniser.HasNonLatin(text))
            return null;

        var read = new StringBuilder();

        // Word by word, because the dictionary takes a text without spaces.
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var spelled = JapaneseReading.Romanise(word, "japanese") ?? Romaniser.Romanise(word);

            if (!spelled.IsComplete)
                return null;

            read.Append(spelled.Text);
        }

        return SoundKeyOfLatin(Key(read.ToString()));
    }

    /// <summary>The same for the <see cref="Key"/> of a name somebody spelled in Latin letters, or null for another one.</summary>
    public static string? SoundKeyOfLatin(string key) => key.Length > 0 && key.All(char.IsAsciiLetterOrDigit) ? foldSounds(key) : null;

    private static readonly (string From, string To)[] sounds =
    [
        ("shch", "s"), ("tch", "c"), ("cch", "c"), ("ssh", "s"), ("tsu", "tu"), ("zh", "z"), ("kh", "h"), ("sh", "s"), ("ch", "c"), ("ts", "c"), ("ph", "f"),
        ("ti", "ci"), ("dzu", "zu"), ("du", "zu"), ("dj", "j"), ("ji", "zi"), ("di", "zi"), ("ja", "zya"), ("ju", "zyu"), ("jo", "zyo"), ("fu", "hu"),
        ("sya", "sa"), ("syu", "su"), ("syo", "so"), ("tya", "ca"), ("tyu", "cu"), ("tyo", "co"), ("wo", "o"), ("ou", "o"), ("ei", "e"),
        ("iy", "i"), ("yy", "y"), ("ye", "e"), ("yo", "o"), ("j", "z"), ("y", "i"), ("mb", "nb"), ("mp", "np"), ("w", "v"), ("q", "k"),
    ];

    private static string foldSounds(string key)
    {
        foreach (var (from, to) in sounds)
            key = key.Replace(from, to, StringComparison.Ordinal);

        var single = new StringBuilder(key.Length);

        foreach (char c in key)
        {
            if (single.Length == 0 || single[^1] != c || char.IsAsciiDigit(c))
                single.Append(c);
        }

        return single.ToString();
    }

    // ---- likeness ----

    /// <summary>How alike two keys are, 0 to 1: twice the letters they share in order, over all their letters.</summary>
    public static double Likeness(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.SequenceEqual(b))
            return 1;

        if (a.Length > b.Length)
        {
            var longer = a;
            a = b;
            b = longer;
        }

        if (a.Length == 0)
            return 0;

        // The longest run of letters in common, in order.
        Span<int> row = b.Length < 256 ? stackalloc int[b.Length + 1] : new int[b.Length + 1];
        row.Clear();

        foreach (char c in a)
        {
            int diagonal = 0;

            for (int j = 1; j <= b.Length; j++)
            {
                int above = row[j];
                row[j] = c == b[j - 1] ? diagonal + 1 : Math.Max(above, row[j - 1]);
                diagonal = above;
            }
        }

        return 2.0 * row[b.Length] / (a.Length + b.Length);
    }

    // ---- lyrics ----

    /// <summary>
    /// The phrases in a map's words, each as a number: every three words in a row, or every five characters where the
    /// words are written in Chinese, Japanese or Korean. Two maps of one song share many, whichever part of it each
    /// maps; two different songs share next to none. <paramref name="texts"/> holds each difficulty's typed words and
    /// original script as separate texts. In ascending order.
    /// </summary>
    public static long[] Phrases(IEnumerable<string?> texts)
    {
        var phrases = new HashSet<long>();

        foreach (string text in texts.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct()!)
        {
            var words = wordsOf(text);
            int length = words.Count(w => isEastAsian(w[0])) * 2 > words.Count ? 5 : 3;

            for (int i = 0; i + length <= words.Count; i++)
                phrases.Add(hash(words, i, length));
        }

        return phrases.Order().ToArray();
    }

    /// <summary>How many phrases two maps both hold.</summary>
    public static int CountShared(long[] mine, long[] theirs)
    {
        int shared = 0;

        for (int i = 0, j = 0; i < mine.Length && j < theirs.Length;)
        {
            if (mine[i] == theirs[j])
                (shared, i, j) = (shared + 1, i + 1, j + 1);
            else if (mine[i] < theirs[j])
                i++;
            else
                j++;
        }

        return shared;
    }

    /// <summary>The words of what somebody typed to find a song, folded as keys are.</summary>
    public static string[] Words(string text) => wordsOf(limited(text)).ToArray();

    private static List<string> wordsOf(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();

        foreach (char c in Fold(text))
        {
            if (isEastAsian(c))
            {
                end();
                words.Add(c.ToString());
            }
            else if (char.IsLetterOrDigit(c))
                word.Append(c);
            else if (c is not ('\'' or '\u2019' or '\u2018' or '`'))
                end();
        }

        end();
        return words;

        void end()
        {
            if (word.Length > 0)
                words.Add(word.ToString());
            word.Clear();
        }
    }

    private static bool isEastAsian(char c) => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7af';

    /// <summary>FNV-1a, 64 bits: the same number on every machine and in every process.</summary>
    private static long hash(List<string> words, int from, int count)
    {
        ulong h = 14695981039346656037;

        for (int i = from; i < from + count; i++)
        {
            foreach (char c in words[i])
                h = (h ^ c) * 1099511628211;

            h = (h ^ ' ') * 1099511628211;
        }

        return unchecked((long)h);
    }
}
