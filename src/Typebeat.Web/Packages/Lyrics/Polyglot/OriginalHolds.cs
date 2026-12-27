using System.Globalization;

namespace Typebeat.Web.Packages.Lyrics
{
    /// <summary>
    /// The game's <c>Beatmaps/OriginalHolds.cs</c>, without the members only its editor reads.
    /// Where a word's holds are when Polyglot plays it in its original. The mapper marks the character
    /// (<see cref="WordHold.OriginalChar"/>) and the hold on the typed text gives the times; a hold with no mark is a
    /// plain press. The held cell is due when the typed text has the character's first letter due, so a character of
    /// several keys has its last one, the one held, due where the typed hold starts (<see cref="WordHold.KeyTime"/>).
    /// </summary>
    internal static class OriginalHolds
    {
        /// <summary>What a hold leaves to the letters either side of it, as the editor does.</summary>
        private const double edge_ms = 20;

        /// <summary>
        /// Characters of an original with the typed letters they are written for. Several characters share a run where
        /// the two scripts cannot be cut between them.
        /// </summary>
        /// <param name="FirstLetter">The run's first letter in the typed text.</param>
        /// <param name="LetterEnd">Just past its last one.</param>
        /// <param name="Characters">Where each of its characters starts in the original.</param>
        internal readonly record struct Run(int FirstLetter, int LetterEnd, IReadOnlyList<int> Characters);

        /// <summary>The runs of a word that has an original, in order.</summary>
        internal static IReadOnlyList<Run> RunsOf(TimedUnit unit, string? language)
        {
            var letters = new Dictionary<int, int>();

            for (int cut = 1; cut < unit.Text.Length; cut++)
            {
                if (OriginalLyricSubdivisions.SourceCut(unit, cut, language) is int source)
                    letters.TryAdd(source, cut);
            }

            var starts = new List<int> { 0 };
            var characters = new List<List<int>> { new List<int>() };

            foreach (int character in StringInfo.ParseCombiningCharacters(unit.Original ?? string.Empty))
            {
                if (character > 0 && letters.TryGetValue(character, out int letter) && letter > starts[^1])
                {
                    starts.Add(letter);
                    characters.Add(new List<int>());
                }

                characters[^1].Add(character);
            }

            return starts.Select((start, i) => new Run(start, i + 1 < starts.Count ? starts[i + 1] : unit.Text.Length, characters[i])).ToArray();
        }

        /// <summary>
        /// The marked holds of <paramref name="source"/> on <paramref name="word"/>, the same word cut from its original:
        /// each on the cell of its character, or left out when there is none. Not yet checked for use (<see cref="Resolve"/>).
        /// </summary>
        /// <param name="source">The word as typed, with its original.</param>
        /// <param name="word">The word as played: the cell text, the span and the cuts.</param>
        /// <param name="sourceIndex">For each cell, the character of the original in NFC it comes from.</param>
        /// <param name="language">The language the original is romanised under.</param>
        internal static IReadOnlyList<WordHold> InOriginal(TimedUnit source, TimedUnit word, IReadOnlyList<int> sourceIndex, string? language)
        {
            if (source.Original == null || source.Objects.Holds.All(h => h.OriginalChar == null))
                return Array.Empty<WordHold>();

            var result = new List<WordHold>();
            var runs = RunsOf(source, language);
            double[] due = TypingLine.HeldCellTargetsFor(source);
            double previousEnd = word.StartTime;
            int previous = -1;

            foreach (var hold in source.Objects.Holds.OrderBy(h => h.Char))
            {
                if (hold.OriginalChar is not int character || cellOf(source.Original, character, sourceIndex) is not int cell || cell <= previous
                    || sungOnInside(source, runs, character, hold))
                    continue;

                double start = word.StartTime;

                if (cell > 0)
                {
                    // The vowel of a hangul block is held, after its first consonant.
                    start = PolyglotText.IsHangulSyllable(source.Original[character]) ? hold.StartTime : dueAt(source, runs, due, character, hold) ?? word.StartTime;

                    if (start <= word.StartTime)
                        start = TypingLine.HoldFreeCellTarget(word, cell, Typeability.IsPolyglotTypeCell);

                    start = Math.Max(start, Math.Max(previousEnd, word.StartTime + edge_ms));
                }

                double end = cell + 1 < word.Text.Length ? Math.Min(hold.EndTime, word.EndTime - edge_ms) : Math.Min(hold.EndTime, word.EndTime);

                if (end <= start)
                    continue;

                result.Add(hold with { Char = cell, StartTime = start, EndTime = end, KeyTime = Math.Clamp(hold.StartTime, start, end) });
                previous = cell;
                previousEnd = end;
            }

            return result;
        }

        /// <summary>The marked holds of a word played as it is typed. Its mark is on the letter itself.</summary>
        internal static IReadOnlyList<WordHold> InText(TimedUnit unit)
            => unit.Original != null || unit.Objects.IsEmpty ? Array.Empty<WordHold>() : unit.Objects.Holds.Where(h => h.OriginalChar == h.Char).ToArray();

        /// <summary><paramref name="word"/> with those of <paramref name="holds"/> a play can honour, and no other.</summary>
        internal static TimedUnit Resolve(TimedUnit word, IReadOnlyList<WordHold> holds)
        {
            if (holds.Count == 0)
                return word.Objects.IsEmpty ? word : word.WithObjects(WordObjects.None);

            // Words can be joined into one, whose first letter is held from its start.
            var held = word.WithObjects(new WordObjects { Holds = holds.Select(h => h.Char == 0 ? h with { StartTime = word.StartTime } : h).ToArray() });
            return held.WithObjects(new WordObjects { Holds = HeldWord.UsableHolds(held, Typeability.IsPolyglotTypeCell) });
        }

        /// <summary>
        /// Whether <paramref name="character"/> is several syllables and one of them comes after the held one. It is held on
        /// its last key, so all of them would have to be typed before the first was sung.
        /// </summary>
        private static bool sungOnInside(TimedUnit source, IReadOnlyList<Run> runs, int character, WordHold hold)
        {
            var run = runs.Last(r => r.Characters.Count == 0 || r.Characters[0] <= character);

            if (run.Characters.Count == 0 || run.Characters[^1] > character || hold.Char < run.FirstLetter || hold.Char >= run.LetterEnd)
                return false;

            bool consonant = false;

            foreach (char c in source.Text[(hold.Char + 1)..run.LetterEnd])
            {
                bool vowel = "aeiouAEIOU".Contains(c);

                if (vowel && consonant)
                    return true;

                consonant |= !vowel && char.IsLetter(c);
            }

            return false;
        }

        /// <summary>The cell character <paramref name="character"/> of <paramref name="original"/> is held on, or null.</summary>
        private static int? cellOf(string original, int character, IReadOnlyList<int> sourceIndex)
        {
            if (character < 0 || character >= original.Length)
                return null;

            string before = PolyglotText.ToNfc(original[..(character + 1)]);

            for (int cell = 0; cell < sourceIndex.Count; cell++)
            {
                if (sourceIndex[cell] == before.Length - 1)
                    return PolyglotText.IsHangulSyllable(before[^1]) ? cell + PolyglotText.LastVowelKey(before[^1]) : cell;
            }

            return null;
        }

        /// <summary>
        /// When <paramref name="character"/>'s first letter is due in the typed text. A character that shares its run
        /// takes its share of the way from the run's first letter to the held one, or when they are more characters than
        /// letters (a drawn out なぁぁぁ typed "na"), no time of its own.
        /// </summary>
        private static double? dueAt(TimedUnit source, IReadOnlyList<Run> runs, IReadOnlyList<double> due, int character, WordHold hold)
        {
            var run = runs.Last(r => r.Characters.Count == 0 || r.Characters[0] <= character);
            int letter = source.Text.Take(run.FirstLetter).Count(Typeability.IsCell);
            double first = letter < due.Count ? due[letter] : source.EndTime;
            int index = Math.Max(0, run.Characters.Count(c => c <= character) - 1);

            if (index > hold.Char - run.FirstLetter)
                return null;

            return index == 0 || hold.StartTime <= first ? first : first + (hold.StartTime - first) * index / run.Characters.Count;
        }
    }
}
