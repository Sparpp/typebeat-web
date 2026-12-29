using Mono.Cecil;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

// Splits the verified client resource assembly in two: the assembly itself keeps its code and the
// compiled localisation tables (the runtime's ResourceManager reads those from the assembly), and every
// other resource moves, byte for byte, into packs the page downloads and serves from memory
// (osu.Framework.Platform.Browser.BrowserResources).
//
//   core.pack, fonts.pack, samples.pack   what the client needs to reach the main menu and play
//   extra.pack                            what only some screens use; the page loads it after the game starts
//
// The first is in three because Firefox keeps no file above 50 MB between visits: as one file it was downloaded
// again every time.
const string file = "typebeat.Game.Resources.dll";
const string prefix = "typebeat.Game.Resources.";

//   PlayAssets <output folder> <payload digest> [package]    cut the packs, from the package when given
//   PlayAssets --payload-of <package>                          print the package's payload digest
//
// The payload digest is pinned in src/Typebeat.Play/upstream.json beside the resources version.
if (args.Length == 2 && args[0] == "--payload-of")
{
    using var probe = openResources(args[1]);
    using var probed = AssemblyDefinition.ReadAssembly(probe);
    Console.WriteLine(payloadDigest(probed.MainModule.Resources));
    return;
}

// When CI packs a gitlink, always use that exact package even if a previous
// restore put another assembly with the same version in the global NuGet cache.
var output = Directory.CreateDirectory(args[0]);
using var input = openResources(args.Length > 2 ? args[2] : null);
using var assembly = AssemblyDefinition.ReadAssembly(input);
var resources = assembly.MainModule.Resources;

string payload = payloadDigest(resources);
if (!payload.Equals(args[1], StringComparison.OrdinalIgnoreCase))
    throw new InvalidDataException($"Resource payload {payload} differs from the verified release ({args[1]}). Check the assets pin.");

// Make Kawazu's classifier available to the synchronous browser parse path.
using (var kawazu = AssemblyDefinition.ReadAssembly(Path.Combine(AppContext.BaseDirectory, "Kawazu.dll")))
{
    kawazu.MainModule.GetType("Kawazu.Utilities").Methods.Single(m => m.Name == "GetTextType").IsPublic = true;
    kawazu.Write(Path.Combine(output.FullName, "Kawazu.dll"));
}

File.WriteAllText(Path.Combine(output.FullName, "ipadic.txt"),
    string.Join("\n", new[] { "AUTHORS", "COPYING" }.Select(name => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "IpaDic", name)))));
foreach (string name in new[] { "char.bin", "matrix.bin", "sys.dic", "unk.dic" })
{
    using var source = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "IpaDic", name));
    using var dest = File.Create(Path.Combine(output.FullName, name + ".pack"));
    using var gzip = new GZipStream(dest, CompressionLevel.Optimal);
    source.CopyTo(gzip);
}

string[] extraPrefixes =
{
    "Samples.Multiplayer.",
    "Samples.Results.",
    "Samples.Gameplay.Argon.",
    "Samples.Gameplay.ArgonPro.",
    "Samples.Gameplay.drum-",
    "Samples.Gameplay.soft-",
    "Samples.Gameplay.normal-",
    "Skins.Legacy.",
    "Skins.Retro.",
    "Textures.Flags.",
    "Textures.Gameplay.catch.",
};

// Sounds of osu!'s other modes and of screens this game does not have. No code can ask for them, so they are in no pack.
string[] unplayedPrefixes =
{
    "Samples.DailyChallenge.",
    "Samples.Multiplayer.Matchmaking.",
    "Samples.Menu.button-daily-select.",
    "Samples.UI.ruleset-select-",
    "Tracks.rankedplay_bgm",
};
string[] unplayedHitsounds = { "slider", "spinner", "taiko-" };
int unplayed = 0;

var core = new List<(string Name, byte[] Data)>();
var fonts = new List<(string Name, byte[] Data)>();
var samples = new List<(string Name, byte[] Data)>();
var extra = new List<(string Name, byte[] Data)>();

foreach (var item in resources.OfType<EmbeddedResource>().ToArray())
{
    if (!item.Name.StartsWith(prefix, StringComparison.Ordinal) || item.Name.EndsWith(".resources", StringComparison.Ordinal))
        continue;

    string name = item.Name[prefix.Length..];
    bool starts(string with) => name.StartsWith(with, StringComparison.Ordinal);
    resources.Remove(item);

    if (unplayedPrefixes.Any(starts) || (starts("Samples.Gameplay.") && unplayedHitsounds.Any(name.Contains)))
        unplayed++;
    else
        (extraPrefixes.Any(starts) ? extra : starts("Fonts.") ? fonts : starts("Samples.") ? samples : core).Add((name, item.GetResourceData()));
}

// The launch screen is visible before the runtime can read its in-memory packs.
foreach (string name in new[] { "logo.png", "menu-background-4.jpg" })
    File.WriteAllBytes(Path.Combine(output.FullName, name), core.Single(r => r.Name == "Textures.Menu." + name).Data);

writePack(Path.Combine(output.FullName, "core.pack"), core);
writePack(Path.Combine(output.FullName, "fonts.pack"), fonts);
writePack(Path.Combine(output.FullName, "samples.pack"), samples);
writePack(Path.Combine(output.FullName, "extra.pack"), extra);
assembly.Write(Path.Combine(output.FullName, file));

Console.WriteLine($"Packed {core.Count + fonts.Count + samples.Count} core and {extra.Count} extra resources ({new[] { core, fonts, samples }.Sum(p => p.Sum(c => c.Data.LongLength)) / 1048576.0:F1} MB + {extra.Sum(c => c.Data.LongLength) / 1048576.0:F1} MB); {unplayed} sounds nothing plays left out; {resources.Count} stay in the assembly.");

// Rebuilding the private package changes the PE metadata. Check the actual release
// payload, including localisation tables, in a stable order on every platform.
static string payloadDigest(IEnumerable<Resource> resources)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var item in resources.OfType<EmbeddedResource>().OrderBy(r => r.Name, StringComparer.Ordinal))
    {
        hash.AppendData(Encoding.UTF8.GetBytes(item.Name));
        hash.AppendData(SHA256.HashData(item.GetResourceData()));
    }
    return Convert.ToHexString(hash.GetHashAndReset());
}

static Stream openResources(string? path)
{
    if (path == null)
        return File.OpenRead(Path.Combine(AppContext.BaseDirectory, file));

    using var package = ZipFile.OpenRead(path);
    using var source = package.GetEntry("lib/net8.0/" + file)?.Open()
        ?? throw new InvalidDataException("Game resources missing from package");
    var data = new MemoryStream();
    source.CopyTo(data);
    data.Position = 0;
    return data;
}

// In the order of the names, so that the same files give the same pack wherever it is built: a browser keeps a pack by its content.
static void writePack(string path, List<(string Name, byte[] Data)> items)
{
    items.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

    using var stream = File.Create(path);
    using var writer = new BinaryWriter(stream, Encoding.UTF8);

    writer.Write(Encoding.ASCII.GetBytes("TBPK"));
    writer.Write(items.Count);

    foreach (var (name, data) in items)
    {
        byte[] encoded = Encoding.UTF8.GetBytes(name);
        writer.Write((ushort)encoded.Length);
        writer.Write(encoded);
        writer.Write(data.Length);
    }

    foreach (var (_, data) in items)
        writer.Write(data);
}
