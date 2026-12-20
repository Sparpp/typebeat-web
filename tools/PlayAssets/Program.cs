using Mono.Cecil;
using System.Security.Cryptography;
using System.Text;

// Splits the verified client resource assembly in two: the assembly itself keeps its code and the
// compiled localisation tables (the runtime's ResourceManager reads those from the assembly), and every
// other resource moves, byte for byte, into packs the page downloads and serves from memory
// (osu.Framework.Platform.Browser.BrowserResources).
//
//   core.pack   what the client needs to reach the main menu and play
//   extra.pack  what only some screens use; the page loads it after the game starts
const string file = "typebeat.Game.Resources.dll";
const string prefix = "typebeat.Game.Resources.";

var input = Path.Combine(AppContext.BaseDirectory, file);
using (var stream = File.OpenRead(input))
    if (Convert.ToHexString(SHA256.HashData(stream)) != "8898A70D9CE8AFF7D605EA28E2E2CA90D08803AD56FF324E295BE583E7C62B3F")
        throw new InvalidDataException("Resource version differs from the verified client. Check the submodule and package pins.");

using var assembly = AssemblyDefinition.ReadAssembly(input);
var output = Directory.CreateDirectory(args.Single());
var resources = assembly.MainModule.Resources;

string[] extraPrefixes =
{
    "Samples.Multiplayer.",
    "Samples.DailyChallenge.",
    "Tracks.rankedplay_bgm",
    "Skins.Legacy.",
    "Textures.Flags.",
};

var core = new List<(string Name, byte[] Data)>();
var extra = new List<(string Name, byte[] Data)>();

foreach (var item in resources.OfType<EmbeddedResource>().ToArray())
{
    if (!item.Name.StartsWith(prefix, StringComparison.Ordinal) || item.Name.EndsWith(".resources", StringComparison.Ordinal))
        continue;

    string name = item.Name[prefix.Length..];
    (extraPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)) ? extra : core).Add((name, item.GetResourceData()));
    resources.Remove(item);
}

writePack(Path.Combine(output.FullName, "core.pack"), core);
writePack(Path.Combine(output.FullName, "extra.pack"), extra);
assembly.Write(Path.Combine(output.FullName, file));

Console.WriteLine($"Packed {core.Count} core and {extra.Count} extra resources ({core.Sum(c => c.Data.LongLength) / 1048576.0:F1} MB + {extra.Sum(c => c.Data.LongLength) / 1048576.0:F1} MB); {resources.Count} stay in the assembly.");

static void writePack(string path, List<(string Name, byte[] Data)> items)
{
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
