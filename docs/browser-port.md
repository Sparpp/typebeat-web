# Running type!beat in the browser

[Play locally](http://localhost:5089/play) runs the C# game in .NET WebAssembly. A player needs a browser with WebGL2, Web Audio and gzip `DecompressionStream` support. The site supplies the runtime, game code, images, fonts, audio, shaders and dictionary. No desktop game installation or streaming service is involved.

## Build from a clean checkout

Use Git, Python 3.12 or later, curl and the .NET 10 SDK. CI also installs .NET 8 for the resource project and the `wasm-tools` workload so release builds compile hot game and framework paths with Profile-Guided WebAssembly AOT + SIMD (using `src/Typebeat.Play/typebeat.aotprofile.gz`). Locally, `stage.py` automatically enables AOT when `wasm-tools` is installed and falls back to the interpreted runtime otherwise (`--no-aot` skips AOT; `--require-aot` fails if `wasm-tools` is absent, as in CI, so a release is never the interpreted one). A change to the game does not need a new profile: whatever the profile does not name is interpreted, and [aot-calls.c](../src/Typebeat.Play/Native/aot-calls.c) keeps the calls between the two from failing. Follow the [website instructions](../README.md#building) for PostgreSQL.

From the repository root, with read access to the private assets repository, run

```sh
git submodule update --init external/typebeat-osu external/type-beat-assets
python3 src/Typebeat.Play/build.py
dotnet run --project src/Typebeat.Web --launch-profile http
```

Open **Play** in the website navigation to start the game automatically. Browsers may keep audio muted until the first click, tap or key press. The first-run wizard opens once on a fresh profile. Dismissing it counts as having seen it, and the player can still reopen setup in the game. Fullscreen hides the site navigation until you exit fullscreen. There, Chrome and Edge hand Escape to the game ([host.js](../src/Typebeat.Play/wwwroot/host.js)), where it pauses. Held down it still exits fullscreen, as a single press does in other browsers.

Every map of the site is in the game as if it were installed. Nothing is downloaded or imported: see [The site's maps](#the-sites-maps).

A link such as `/play?set=2&diff=3` opens that difficulty in song select. The IDs must exist on the site serving the page. The old JavaScript picker is available at `/play?classic=1` and remains the fallback when no client has been staged. It is also what phones and tablets get, with the same map ([main.js](../src/Typebeat.Play/wwwroot/main.js)): the game is typed with key presses, which an on-screen keyboard does not send.

On a Mac, erasing a word and selecting back to a typo are on Command, as in the installed game. A library from before that is moved over once, other than what the player has bound themselves ([MacKeyBindings.cs](../src/Typebeat.Play/MacKeyBindings.cs)).

The results of the first map a player clears in a browser come with the site's invitation to its Discord, which belongs to the page and not to the game ([main.js](../src/Typebeat.Play/wwwroot/main.js)). The classic player shows the same one and shares the note that it was shown.

The complete build packs the resources project at the version specified by the game, prepares browser sources and stages the release publish. The local NuGet feed is `external/packages`. Keep that feed, `.local/` and `src/Typebeat.Web/wwwroot/client/` out of Git.

For subsequent edits, run only the steps you need.

| Change | Command |
| --- | --- |
| Browser host C#, JavaScript or CSS | `python3 src/Typebeat.Play/stage.py` |
| Game, framework patches or pack tools | `python3 src/Typebeat.Play/prepare.py && python3 src/Typebeat.Play/stage.py` |
| Resource or game dependency pins | `python3 src/Typebeat.Play/build.py` |
| Only the private package for the server's compatibility tests | `python3 src/Typebeat.Play/build.py --pack-only` |

`build.py` and `stage.py` take `--automation` for a client that the [browser smoke test](#production-and-checks) can drive.

If the exact resources package is already in the NuGet cache, the prepare and stage commands can use it with just the game submodule. A locally packed nupkg takes precedence when present. Refresh the page after staging. Restart ASP.NET if it started before the client was first staged.

## The site's maps

What the player sees of a map comes in three steps, each when it is needed.

1. **The list.** The page asks for `/play/library` as it starts: every published set with its titles, difficulties, ratings and cover. [BrowserLibrary.cs](../src/Typebeat.Play/Game/BrowserLibrary.cs) turns each into the record the game keeps of an installed set, and [BrowserLibraryStore.cs](../src/Typebeat.Play/Game/BrowserLibraryStore.cs) puts these beside the sets that are stored in the browser. Search, sorting, grouping, collections, rooms and spectating work on all of them alike. Cards show the covers the site made.
2. **The set.** Stopping at a map asks for `/play/library/{set}`: the names, hashes and sizes of its files, with the charts included. The charts are read there and then, and the map is selected.
3. **The files.** The song and the background follow from `/play/library/{set}/{hash}.{ext}`, while the game goes on ([BrowserLateFiles.cs](../src/Typebeat.Play/Framework/Browser/BrowserLateFiles.cs), [library.js](../src/Typebeat.Play/wwwroot/library.js)). The page decodes both. The game gets a picture as pixels and only ever has the address of a song, so neither goes through the game's own slow decoders. Starting a map whose song is still on its way shows a bar on the loading screen ([BrowserPlayerLoader.cs](../src/Typebeat.Play/Game/BrowserPlayerLoader.cs)), and the play begins once it is in.

A file's address holds its hash, so the browser and the CDN can keep it. The game holds the charts of the last 40 sets, the last two large pictures and the song that is playing.

The site's maps have no rows in the game's database until there is something of the player's to remember, such as a score, an offset, a hidden map or a place in a collection. Rows are added then, without files. A map can be put in from a file as well. Such a copy is stored in the browser and stands in front of the site's, until the site has a newer version than the copy.

Some code opens a map without getting it ready first. The game then asks for the set with a request that holds up the page, and logs "The game waits for song". New ways to open a map should go through `BrowserLibrary.OpenFirst` or `Prepare`.

## Signing in

The game is signed in as whoever is signed in on the website, and signing out in either place signs out of both. [session.js](../src/Typebeat.Play/wwwroot/session.js) asks the site with `POST /play/session` before the game starts, whenever the player comes back to the tab, and when the game needs another token. The answer carries an access token of the game's own, tied to the website session it was issued from. The game holds it in memory only ([BrowserSession.cs](../src/Typebeat.Play/Game/BrowserSession.cs)).

The game has no login form in the browser. **Sign in** and **Register** open the site's own pages with `?return=` set to the game's address, so the password and the emailed code are entered on the site, and the player then comes back to the game. When another site shows the game in a frame, where the site's session cookie does not reach it, they open a new tab instead. An account that does not meet [DiscordRequirement.cs](../src/Typebeat.Web/Auth/DiscordRequirement.cs) yet is not signed in: the account panel says why, and **Sign in** opens the site's settings, where a Discord or Google account is linked.

An account has one realtime connection, and the game in the browser never takes it from an installed game. While both are open the browser has no multiplayer, spectating or online presence, though it plays and submits as usual, and it connects once the installed game has closed.

## What is left to the installed game

Maps are made in the installed game. In the browser the map editor, **Import** (which makes a map from a song and its lyrics), submitting a map and reviewing one are unavailable, as are the settings that change nothing in a browser tab. They stay where the game has them and say "Unavailable in browser" when they are used, through [BrowserUnavailable.cs](../src/Typebeat.Play/Game/BrowserUnavailable.cs). `prepare.py` replaces the ways in that it knows of, and `BrowserGame` in [Program.cs](../src/Typebeat.Play/Program.cs) stops the editor and the import screen if anything else opens them. The skin layout editor works, and finished maps can still be opened from a file.

## Source and assets

The game is the `external/typebeat-osu` gitlink and the private resources are the `external/type-beat-assets` gitlink, at the tag of the package version the game references. [upstream.json](../src/Typebeat.Play/upstream.json) pins the osu-framework release the game references (its tag's commit and the archive's digest) and the payload digest of the resources version. [prepare.py](../src/Typebeat.Play/prepare.py) copies the game and extracts digest-checked osu-framework and NMeCab archives into `.local/play`. It stops when the game references a framework or resources version other than the pinned one. A game that ships a patched osu-framework (`build/framework` in the game repo) references it at a version of its own: the release it was built from is then the one its `framework-package.json` records, and prepare.py applies the game's `build/framework/patches` to the extracted framework, in file name order, before its own replacements. Edit the overlay, never the generated files. Each replacement checks its expected upstream match count, and every replacement is tried before the build stops, so one run lists everything an upstream change broke. `prepare.py --check` applies them all and stops before the packs.

[PlayAssets](../tools/PlayAssets/Program.cs) checks every embedded resource against the payload digest pinned in upstream.json. It hashes each resource, then hashes the UTF-8 names followed by their binary digests in ordinal name order. Building the same files on a different machine can change the DLL header. A mismatch in the payload still stops the build. When the resources version moves, the updater takes the new digest from what the assets tag builds (`dotnet run --project tools/PlayAssets -c Release -- --payload-of <nupkg>` prints it). Before that update is merged, compare the embedded files against the new official client.

The resource assembly retains its code and localisation tables. The game reads the original binary assets from `core.pack`, `fonts.pack`, `samples.pack` and `extra.pack` in memory. The last one downloads after boot; the others are apart because Firefox keeps no file above 50 MB between visits. Sounds of osu!'s other modes and of screens this game does not have are in none of them. `stage.py` compresses the packs and writes the version of each into `packs.js`, a hash of its content that ASP.NET works out the same way. The page asks for a pack by that version and the browser keeps it, so a release downloads only the packs it changed. [PlayShaders](../tools/PlayShaders/Program.cs) compiles shader pairs to GLSL ES at build time. The framework's renderer uses WebGL2, and the browser host handles audio, input and file selection. The volume a map sets for its song is applied by Web Audio as the song plays (`GainedAudio`), with what passes full level cut off as in the installed game.

The game connects to the serving origin. Its browser Realm adapter, settings and imported files persist in IndexedDB per origin. A one-year first-party cookie (`tb_play_prefs`, scoped to `/play`) backs up the setup flag and selected audio, display, input and language settings. The game prefers the full settings files when available. The cookie excludes credentials and account data. Clearing site data removes the saved preferences and local library. When the browser has no IndexedDB for the site, or twice in a row does not take a file that is not in the store of songs and pictures, the game says once a visit that nothing is stored ([BrowserStorage.cs](../src/Typebeat.Play/Framework/Browser/BrowserStorage.cs)).

On startup the page reads the IndexedDB keys and the managed Realm snapshot. It uses the snapshot’s file references to skip content owned by stored sets which the site has too. Local-only imports, protected content, skins and replays keep their usual startup behavior, including files shared with such sets. The card of a stored set uses the small server thumbnail. Choosing it restores its files from IndexedDB before the game opens it. A subsequent storage sync releases the previous song’s unchanged files from the in-memory file system once their writes have committed. It retains files shared with the active song. This frees space for reuse inside the runtime. The browser may retain allocated WebAssembly memory and decoded assets in the engine’s own caches.

Online covers, avatars, backgrounds and flags use the game's trusted-domain checks, share pending requests, decode with the browser and fill sprites on update. Local textures stay synchronous.

## Japanese lyrics

The build compresses the four IPAdic 0.10.0 files separately. Together they download as about 13 MiB and occupy about 50.5 MiB in JavaScript memory after decompression. The browser version of LibNMeCab 0.10.1 reads slices directly from JavaScript on demand instead of copying the full dictionary into WebAssembly linear memory at boot. The ruleset calls the IPA tagger, Kawazu text classifier and Hepburn division constructor directly so a synchronous lyric lookup never waits on a queued parse task. The browser copy of Kawazu 1.1.4 exposes that classifier. Dictionary and NMeCab notices are in `/client/packs/notices.txt`.

To check the actual ruleset in a running page, use the browser console after loading `/play`.

```js
const { Typebeat } = await getDotnetRuntime(0).getAssemblyExports('Typebeat.Play.dll');
['日本語', '東京', '音楽', 'こんにちは', '日本語'].map(s => Typebeat.Play.Program.Romanise(s));
// ['nihongo', 'toukyou', 'ongaku', 'konnichiha', 'nihongo']
```

## Updating the game

[update.py](../src/Typebeat.Play/update.py) moves the game gitlink to a newer game commit and does what follows from it:

- it moves the osu-framework pin when the game references another framework release (for a patched one, the release its `framework-package.json` records);
- it moves the assets gitlink to the tag of a new resources version, and takes the new payload digest from it;
- it tries every browser patch against the new code.

It changes only the working tree. It reports what still needs a person:

- browser patches that no longer apply;
- packages the game added, which must run in WebAssembly;
- new blocking waits in the game's code, which can freeze a single-threaded tab;
- game files whose logic the website ports by hand, with the website files that cite them;
- a new resources payload to check against the official client.

```sh
python3 src/Typebeat.Play/update.py                  # the game's main
python3 src/Typebeat.Play/update.py --ref <commit>   # or a given commit, branch or tag
python3 src/Typebeat.Play/build.py --automation && dotnet build typebeat-web.slnx -c Release
python3 tests/BrowserSmoke/smoke.py
```

`update.py --sync` leaves the game where it is and only brings upstream.json and the assets gitlink in line with it, after the game gitlink was moved by hand.

Any change to the game can stop a patch from applying or the client from compiling, and a client that does not build stops the deployment. Build it before pushing a moved gitlink, as `ship-website.ps1` does.

## Production and checks

The [workflow](../.github/workflows/ci.yml) uses `SUBMODULE_TOKEN` for checkout with read access to the private resources. Its `browser` job builds and stages the client, then runs the staged client's tests and the browser smoke test. It runs on pull requests and on every push to main, where nothing waits for it. Deployment builds a client of its own on the runner, including fast ships. Only the staged client and the existing aligner copy travel with the website source. The submodules, NuGet feed, generated sources and build intermediates stay off the server.

Before a local `docker build .`, run the full build above. The [Dockerfile](../Dockerfile) publishes the ASP.NET app with its staged static files and checks the runtime and packs before producing the final image. A server-only publish without staging will still use the classic picker outside Docker.

With the test database configured as in the README, run

```sh
dotnet test tests/Typebeat.Web.Tests -c Release --filter 'FullyQualifiedName~Website.'
```

The browser client tests cover the list of maps, who can see which, their files and the page's half of fetching them. With the client staged they also verify the shared navigation and delivery of the runtime and dictionary. The classic picker tests request that route explicitly.

The automated [browser smoke test](../tests/BrowserSmoke/smoke.py) needs a full build with `--automation`, `dotnet build typebeat-web.slnx -c Release`, Google Chrome and Node. It starts the site on a throwaway database, registers a player and seeds two generated maps. It then drives the staged client in headless Chrome through a map link on a slowed-down page (both maps must be in song select, only the files of the one that was opened may be fetched, without its video, and the song must play at the volume the map sets), an autoplay to the results screen, a start of the other map before its song has arrived, the editor and Import (which must say that they are unavailable), signing in and out on the site and in the game (each must follow the other), the realtime connections and a typed play that stalls for a second, whose score must reach the database and whose results must come with the invitation to the Discord. The same map then goes in from a file, takes the place of the site's with the play still on it, and must be there on the next visit without fetching it again. In a fresh profile it imports the map's full package with its video and plays it, and no video may load. That profile then comes back on a Mac, in a browser that refuses every write: the gestures of a play must have moved to Command, and the game must say once that nothing is stored. No map package may be downloaded anywhere. Last, a phone opens the map's link and must get the classic player. It fails on a page error or on a page that stops drawing for 10 seconds, which is how an unfinished blocking wait shows. Screenshots and logs go to `.local/smoke`. `TYPEBEAT_TEST_PG_ADMIN` overrides the PostgreSQL login, as for the wire-compat tests.

For a manual check, open Play in a fresh browser profile, dismiss setup and enter Solo. Every map of the site should be there. The Network panel should show covers for the cards in view, and for the map you stop at one `/play/library/{set}` request, its song and its background. Going back to a map should fetch nothing again. Play one and refresh: setup should stay closed, the score should still be on the map and no map should be there twice. Open two maps from files and reload. Opening Solo should read no song bodies, and switching between the two should restore only the selected files. Clear only IndexedDB to check that the cookie still suppresses setup. When throttling a song, a cover or an avatar, the page should continue animating and the image should appear when the request completes.

## Remaining differences

The port still runs on one browser thread. The desktop importer's synchronous metadata lookups can briefly pause the import of a map from a file. First load is substantial, with roughly 78 MiB of game resources in addition to the runtime and dictionary. Desktop-only features such as Discord integration and native windows are unavailable. Exact visual and timing parity across every map, skin and browser has not been verified.

Beatmap videos are never fetched or played: they can be many times the size of the rest of a set, and the browser has no video decoder. The site leaves a video out of a set's files, unless it is also the set's audio, and the settings that only concern video are hidden. A set that holds a video, such as one from a file, plays with its background image.
