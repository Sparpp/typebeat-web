using System;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using Newtonsoft.Json;
using osu.Framework.Graphics.Shaders;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// Shader cross-compilations made at build time (tools/PlayShaders), keyed as the framework's shader
    /// cache keys them. The browser has no SPIR-V compiler, so this stands in for compiling on a cache miss.
    /// </summary>
    public static partial class BrowserShaders
    {
        private static readonly BrowserResources pack = new BrowserResources();

        [JSExport]
        internal static void AddPack(byte[] data) => pack.AddPack(data);

        public static VertexFragmentShaderCompilation Get(string filename)
        {
            byte[] data = pack.Get(filename)
                          ?? throw new InvalidOperationException($"No shader compilation was made for {filename} at build time. Rebuild with src/Typebeat.Play/prepare.py.");

            var compilation = JsonConvert.DeserializeObject<VertexFragmentShaderCompilation>(Encoding.UTF8.GetString(data))!;
            compilation.WasCached = true;
            return compilation;
        }
    }
}
