using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using osu.Framework;
using osu.Framework.Graphics.Shaders;
using osu.Framework.IO.Stores;
using osu.Framework.Platform.Browser;
using osuTK.Graphics.ES30;
using Veldrid.SPIRV;

// Cross-compiles every vertex/fragment pairing of the framework's and the client's shaders to GLSL ES,
// as the framework's own GL renderer does at runtime on desktop, and writes the results as a pack the
// browser build reads in place of its shader cache (BrowserShaders). The shader text is built by the
// framework's own GLShaderPart, so the cache keys match exactly what the browser computes.
//
// usage: PlayShaders <core.pack> <shaders.pack>
var resources = new BrowserResources();
resources.AddPack(File.ReadAllBytes(args[0]));

// The same lookup order as the game's ShaderManager: the framework's shaders, then the client's.
var store = new ResourceStore<byte[]>();
store.AddStore(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
store.AddStore(new NamespacedResourceStore<byte[]>(resources, "Shaders"));
var shaderStore = new Store(store);

var renderer = RuntimeHelpers.GetUninitializedObject(typeof(Game).Assembly.GetType("osu.Framework.Graphics.OpenGL.GLRenderer", true)!); // UseStructuredBuffers: false, as on WebGL2
var partType = typeof(Game).Assembly.GetType("osu.Framework.Graphics.OpenGL.Shaders.GLShaderPart", true)!;
var getRawText = partType.GetMethod("GetRawText")!;

string raw(string name, ShaderType type)
{
    var part = Activator.CreateInstance(partType, BindingFlags.Public | BindingFlags.Instance, null, new object?[] { renderer, name, store.Get(name), type, shaderStore }, null)!;
    GC.SuppressFinalize(part);
    // The framework ends lines as the system it runs on does. The browser ends them with \n, and the
    // text is the key the browser looks the shader up by.
    return ((string)getRawText.Invoke(part, null)!).ReplaceLineEndings("\n");
}

static string md5(string text)
{
    byte[] data = Encoding.UTF8.GetBytes(text);
    string expected = Convert.ToHexStringLower(MD5.HashData(data));
    // ReadOnlySpan can't be boxed for reflection; check the Stream overload, which shares the transform.
    var viaStream = typeof(Game).Assembly.GetType("osu.Framework.Platform.Browser.Md5", true)!
                                  .GetMethod("HashData", new[] { typeof(Stream) })!;
    string actual = Convert.ToHexStringLower((byte[])viaStream.Invoke(null, new object[] { new MemoryStream(data) })!);
    if (actual != expected)
        throw new InvalidOperationException($"The browser's MD5 disagrees with the system's ({actual} != {expected}).");
    return expected;
}

var names = store.GetAvailableResources().Where(n => !n.Contains('/')).ToArray();
var vertices = names.Where(n => n.EndsWith(".vs", StringComparison.Ordinal)).Order().ToArray();
var fragments = names.Where(n => n.EndsWith(".fs", StringComparison.Ordinal)).Order().ToArray();

var compiler = new ShaderCompilationStore();
var entries = new List<(string Name, byte[] Data)>();
var failures = new List<string>();

foreach (string v in vertices)
{
    string vertexText = raw(v, ShaderType.VertexShader);

    foreach (string f in fragments)
    {
        string fragmentText = raw(f, ShaderType.FragmentShader);

        VertexFragmentShaderCompilation compilation;

        try
        {
            compilation = compiler.CompileVertexFragment(vertexText, fragmentText, CrossCompileTarget.ESSL);
        }
        catch (Exception e)
        {
            failures.Add($"{v} + {f}: {e.Message.Split('\n')[0]}");
            continue;
        }

        // The GL renderer only reads the cross-compiled text and reflection.
        compilation.VertexBytes = Array.Empty<byte>();
        compilation.FragmentBytes = Array.Empty<byte>();

        string key = $"{md5(vertexText)}#{md5(fragmentText)}#{(int)CrossCompileTarget.ESSL}#1";
        entries.Add((key, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(compilation))));
    }
}

using (var stream = File.Create(args[1]))
using (var writer = new BinaryWriter(stream, Encoding.UTF8))
{
    writer.Write(Encoding.ASCII.GetBytes("TBPK"));
    writer.Write(entries.Count);

    foreach (var (name, data) in entries)
    {
        byte[] encoded = Encoding.UTF8.GetBytes(name);
        writer.Write((ushort)encoded.Length);
        writer.Write(encoded);
        writer.Write(data.Length);
    }

    foreach (var (_, data) in entries)
        writer.Write(data);
}

Console.WriteLine($"Cross-compiled {entries.Count} shader pairings ({vertices.Length} vertex × {fragments.Length} fragment; {failures.Count} do not link) to {new FileInfo(args[1]).Length / 1024} KB.");

internal sealed class Store : IShaderStore
{
    private readonly IResourceStore<byte[]> store;

    public Store(IResourceStore<byte[]> store) => this.store = store;

    public byte[]? GetRawData(string fileName) => store.Get(fileName);
}
