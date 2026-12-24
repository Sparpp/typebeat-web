using System.Diagnostics;
using Typebeat.Tools.SongCatalogue;
using Typebeat.Web.Songs;
using Catalogue = Typebeat.Web.Songs.SongCatalogue;

// curl <mbdump.tar.bz2> | lbzip2 -dc | dotnet run -c Release --project tools/song-catalogue -- <folder>

if (args is not [string folder])
{
    Console.Error.WriteLine("usage: song-catalogue <folder to write the list to>   (MusicBrainz's mbdump.tar, uncompressed, on standard input)");
    return 2;
}

string path = Path.Combine(Directory.CreateDirectory(folder).FullName, Catalogue.FileName);
var clock = Stopwatch.StartNew();
void log(string text) => Console.Error.WriteLine($"{clock.Elapsed:mm\\:ss} {text}");

using (var archive = Console.OpenStandardInput())
using (var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
    ListBuilder.Write(Dump.Read(archive, log), output, log);

// A column that moved in MusicBrainz's tables would leave a list that is whole and wrong.
using var list = Catalogue.Open(path);
log($"{list.SongCount:N0} titles, {new FileInfo(path).Length:N0} bytes, data of {list.MadeAt:yyyy-MM-dd}");

foreach (var (title, artist) in ((string, string)[])[("Creep", "Radiohead"), ("Lucid Dreams", "Juice WRLD"), ("Clarity (feat. Foxes)", "Zedd"), ("前前前世", "RADWIMPS"), ("Lemon", "Kenshi Yonezu")])
{
    var found = list.Find(SongNames.Of(title, null, artist, null), 1).FirstOrDefault();
    log($"{title} by {artist}: {found?.Name} by {found?.By}, on {found?.Known} releases");

    if (found is not { Title: >= 0.9, Artist: >= 0.9, Known: > 1, Composition: > 0 })
    {
        Console.Error.WriteLine("A well-known song is missing, so the list is not to be used.");
        return 1;
    }
}

return 0;
