# Running type!beat in the browser

[Play locally](http://localhost:5089/play) runs the C# game in .NET WebAssembly. A player needs a browser with WebGL2, Web Audio and gzip `DecompressionStream` support. The site supplies the runtime, game code, images, fonts, audio, shaders and dictionary. No desktop game installation or streaming service is involved.

## Build from a clean checkout

Use Git, Python 3.12 or later, curl and the .NET 10 SDK. CI also installs .NET 8 for the resource project. The untrimmed client uses the SDK's WebAssembly runtime without the optional wasm-tools workload. Follow the [website instructions](../README.md#building) for PostgreSQL.

From the repository root, with read access to the private assets repository, run

```sh
git submodule update --init external/typebeat-osu external/type-beat-assets
python3 src/Typebeat.Play/build.py
dotnet run --project src/Typebeat.Web --launch-profile http
```

Open `/play` from the website navigation. **Start game** opens the desktop menu and the first-run setup on a fresh origin. **Choose song** opens the website catalog before launch or from the navigation bar during play. On an empty device, the game's **Play → Solo** also opens this picker. Fullscreen hides the site navigation until you exit fullscreen.

The picker uses `/beatmapsets?mode=play`, which shares search, sorting, visibility and cursor paging with the Beatmaps page. It lists published sets with an available package and a live `.osu` difficulty, including pending and unranked songs. Selecting a difficulty imports only that set and opens the game's song select. A link such as `/play?set=2&diff=3` asks the game to open that difficulty after importing its set. The IDs must exist on the site serving the page. The old JavaScript picker is available at `/play?classic=1` and remains the fallback when no client has been staged.

The complete build packs the resources project at the version specified by the game, prepares browser sources and stages the release publish. The local NuGet feed is `external/packages`. Keep that feed, `.local/` and `src/Typebeat.Web/wwwroot/client/` out of Git.

For subsequent edits, run only the steps you need.

| Change | Command |
| --- | --- |
| Browser host C#, JavaScript or CSS | `python3 src/Typebeat.Play/stage.py` |
| Game, framework patches or pack tools | `python3 src/Typebeat.Play/prepare.py && python3 src/Typebeat.Play/stage.py` |
| Resource or game dependency pins | `python3 src/Typebeat.Play/build.py` |
| Only the private package for the server's compatibility tests | `python3 src/Typebeat.Play/build.py --pack-only` |

If the exact resources package is already in the NuGet cache, the prepare and stage commands can use it with just the game submodule. A locally packed nupkg takes precedence when present. Refresh the page after staging. Restart ASP.NET if it started before the client was first staged.

## Source and assets

The checked-in game pin is [0cbf2a2](https://github.com/Sparpp/typebeat/tree/0cbf2a25d310c93a42903ef4bfd969c4a8a2e4dd) for release 2026.1220.0. The private resources pin is `eaa627e` for package 2026.1025.0. [prepare.py](../src/Typebeat.Play/prepare.py) copies the game and extracts digest-checked osu-framework and NMeCab archives into `.local/play`. Edit the overlay, never the generated files. Each replacement checks its expected upstream match count.

[PlayAssets](../tools/PlayAssets/Program.cs) checks every embedded resource against the verified release payload. It hashes each resource, then hashes the UTF-8 names followed by their binary digests in ordinal name order. Building the same files on a different machine can change the DLL header. A mismatch in the payload still stops the build. When updating pins, compare the embedded files against the new official client before updating the expected digest.

The resource assembly retains its code and localisation tables. The game reads the original binary assets from `core.pack` and `extra.pack` in memory. The latter downloads after boot. [PlayShaders](../tools/PlayShaders/Program.cs) compiles shader pairs to GLSL ES at build time. The framework's renderer uses WebGL2, and the browser host handles audio, input and file selection.

The game connects to the serving origin. Its browser Realm adapter and player files persist in IndexedDB per origin. Clearing site data removes those local files. Online covers, avatars, backgrounds and flags use the game's trusted-domain checks, share pending requests, decode with the browser and fill sprites on update. Local textures stay synchronous.

## Japanese lyrics

The build compresses the four IPAdic 0.10.0 files separately. Together they download as about 13 MiB and occupy about 50.5 MiB after decompression. Before boot, the page supplies them to the browser version of LibNMeCab 0.10.1. The tagger pins those arrays in place of memory-mapped files. The importer's two reading indexes share the same bytes. The ruleset calls the IPA tagger, Kawazu text classifier and Hepburn division constructor directly so a synchronous lyric lookup never waits on a queued parse task. The browser copy of Kawazu 1.1.4 exposes that classifier. Dictionary and NMeCab notices are in `/client/packs/notices.txt`.

To check the actual ruleset in a running page, use the browser console after loading `/play`.

```js
const { Typebeat } = await typebeat.runtime.getAssemblyExports('Typebeat.Play.dll');
['日本語', '東京', '音楽', 'こんにちは', '日本語'].map(s => Typebeat.Play.Program.Romanise(s));
// ['nihongo', 'toukyou', 'ongaku', 'konnichiha', 'nihongo']
```

## Production and checks

The [workflow](../.github/workflows/ci.yml) uses `SUBMODULE_TOKEN` for checkout with read access to the private resources. Pull requests stage the browser files before the website tests. Deployment builds the client on the runner, including fast ships. Only the staged client and the existing aligner copy travel with the website source. The submodules, NuGet feed, generated sources and build intermediates stay off the server.

Before a local `docker build .`, run the full build above. The [Dockerfile](../Dockerfile) publishes the ASP.NET app with its staged static files and checks the runtime and packs before producing the final image. A server-only publish without staging will still use the classic picker outside Docker.

With the test database configured as in the README, run

```sh
dotnet test tests/Typebeat.Web.Tests -c Release --filter 'FullyQualifiedName~Website.'
```

The browser client tests cover catalog paging, map visibility and difficulty selection. With the client staged they also verify the shared navigation and delivery of the runtime and dictionary. The classic picker tests request that route explicitly. For a browser smoke test, verify first-run setup, the menu, a map download, and persistence on reload. When throttling an avatar or cover, the page should continue animating and the image should appear when the request completes.

## Remaining differences

The port still runs on one browser thread. The desktop importer's synchronous metadata lookups can briefly pause a map import. First load is substantial, with a roughly 78 MiB core pack in addition to the runtime and dictionary. Desktop-only features such as local lyric alignment, Discord integration and native windows are unavailable. Use the server aligner where configured. Exact visual and timing parity across every map, skin and browser has not been verified.
