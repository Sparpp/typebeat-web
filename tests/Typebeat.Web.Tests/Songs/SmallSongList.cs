using Typebeat.Web.Songs;

namespace Typebeat.Web.Tests.Songs;

/// <summary>A few songs written as tools/song-catalogue writes the real list.</summary>
internal static class SmallSongList
{
    public static readonly DateTimeOffset MadeAt = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);

    /// <param name="Others">Other titles the song goes by.</param>
    public sealed record Entry(string Title, string Artist, int Known = 1, int Composition = 0, params string[] Others);

    /// <param name="aliases">Other names an artist goes by. Songs credited to one of them are the same artist's.</param>
    public static string Write(string path, IEnumerable<Entry> songs, params (string Artist, string Alias)[] aliases)
    {
        var artists = songs.GroupBy(s => s.Artist).ToArray();
        int[] own = artists.Select((a, i) => Array.FindIndex(artists, o => aliases.Contains((o.Key, a.Key))) is var main and >= 0 ? main : i).ToArray();

        using var file = File.Create(path);
        SongCatalogue.Write(file, MadeAt,
            table =>
            {
                for (int a = 0; a < artists.Length; a++)
                {
                    table.Begin("", Enumerable.Range(0, artists.Length).Where(credit => own[credit] == a).ToArray());

                    foreach (string name in aliases.Where(x => x.Artist == artists[a].Key).Select(x => x.Alias).Prepend(artists[a].Key))
                        table.Add(name, artists[a].Count(), 0, null, SongText.Key(name));
                }
            },
            table =>
            {
                for (int a = 0; a < artists.Length; a++)
                {
                    table.Begin(artists[a].Key, [own[a]]);

                    foreach (var song in artists[a].OrderByDescending(s => s.Known))
                    {
                        uint at = add(table, song.Title, song);

                        foreach (string other in song.Others)
                            add(table, other, song, at);
                    }
                }
            });

        return path;

        static uint add(NameTableWriter table, string title, Entry song, uint? main = null)
        {
            string key = NameTable.KeyOf(title, whole: false), whole = NameTable.KeyOf(title, whole: true);
            return table.Add(title, song.Known, (uint)song.Composition, key, whole == key ? null : whole, main);
        }
    }

    public static string NewPath() => Path.Combine(TestContext.CurrentContext.WorkDirectory, $"songs-{Guid.NewGuid():N}.bin");
}
