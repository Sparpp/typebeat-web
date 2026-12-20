using Mono.Cecil;
using System.Security.Cryptography;

// Keep the original localisation types and resources. Remove desktop-only payloads
// from a private copy before the WebAssembly SDK wraps the DLL as WebCIL.
const string file = "typebeat.Game.Resources.dll";
const string prefix = "typebeat.Game.Resources.";
var input = Path.Combine(AppContext.BaseDirectory,file);
using (var stream = File.OpenRead(input))
    if (Convert.ToHexString(SHA256.HashData(stream)) != "8898A70D9CE8AFF7D605EA28E2E2CA90D08803AD56FF324E295BE583E7C62B3F")
        throw new InvalidDataException("Resource version differs from the verified client. Check the submodule and package pins.");
using var assembly = AssemblyDefinition.ReadAssembly(input);
var output = Directory.CreateDirectory(args.Single());
var resources = assembly.MainModule.Resources;
foreach (var item in resources.OfType<EmbeddedResource>().ToArray())
{
    var name = item.Name;
    if (!name.StartsWith(prefix)) continue;
    var path = name[prefix.Length..];
    if (path.EndsWith(".resources") || path.StartsWith("Textures.Icons.") ||
        path.StartsWith("Textures.Menu.") || path.StartsWith("Samples.Menu.") ||
        path.StartsWith("Shaders.") || path.StartsWith("Fonts.Torus.") ||
        path.StartsWith("Fonts.Torus_Alternate.") || path.StartsWith("Fonts.Inter.") ||
        path.StartsWith("Fonts.Noto.Noto-Basic") || path.Contains("LICENCE",StringComparison.OrdinalIgnoreCase))
    {
        if (!path.StartsWith("Textures.Menu.menu-background-") || path.EndsWith("-1.jpg")) continue;
    }
    resources.Remove(item);
}
assembly.Write(Path.Combine(output.FullName,file));
Console.WriteLine($"Packed {resources.Count} unmodified client resources.");
