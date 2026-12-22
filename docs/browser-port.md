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

Open **Play** in the website navigation to start the game automatically. Browsers may keep audio muted until the first click, tap or key press. The first-run wizard opens once on a fresh profile. Dismissing it counts as having seen it, and the player can still reopen setup in the game. Fullscreen hides the site navigation until you exit fullscreen.

**Play → Solo** uses the game's song selector. The page follows the site's `/beatmapsets?mode=play` cursors in the background. The carousel shows detached metadata for playable difficulties alongside installed maps. Search and sorting work before installation. Visible cards request small cover images. Selecting a song downloads its set, including its sibling difficulties, through the game's regular downloader. After import, the playable entries replace the catalog cards.

Confirming a difficulty during download opens the game's start screen immediately. It uses catalog metadata and waits for the same set download that started in the selector. The bar shows a percentage when the server supplies a length, or bytes received with an animated bar otherwise. For cached songs the screen indicates a local load. Gameplay waits for the selected chart to be ready. Going back leaves the download free to finish without starting gameplay.

**Browse** in the game and **Beatmaps** on the website remain available.

A link such as `/play?set=2&diff=3` asks the game to open that difficulty after importing its set. The IDs must exist on the site serving the page. The old JavaScript picker is available at `/play?classic=1` and remains the fallback when no client has been staged. It is also what phones and tablets get, with the same map ([main.js](../src/Typebeat.Play/wwwroot/main.js)): the game is typed with key presses, which an on-screen keyboard does not send.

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

## Signing in

The game is signed in as whoever is signed in on the website, and signing out in either place signs out of both. [session.js](../src/Typebeat.Play/wwwroot/session.js) asks the site with `POST /play/session` before the game starts, whenever the player comes back to the tab, and when the game needs another token. The answer carries an access token of the game's own, tied to the website session it was issued from. The game holds it in memory only ([BrowserSession.cs](../src/Typebeat.Play/Game/BrowserSession.cs)).

The game has no login form in the browser. **Sign in** and **Register** open the site's own pages with `?return=` set to the game's address, so the password and the emailed code are entered on the site, and the player then comes back to the game. When another site shows the game in a frame, where the site's session cookie does not reach it, they open a new tab instead. An account that has to link a Discord account first ([DiscordRequirement.cs](../src/Typebeat.Web/Auth/DiscordRequirement.cs)) is not signed in: the account panel says why, and **Sign in** opens the site's settings, where it is linked.

An account has one realtime connection, and the game in the browser never takes it from an installed game. While both are open the browser has no multiplayer, spectating or online presence, though it plays and submits as usual, and it connects once the installed game has closed.

## What is left to the installed game

Maps are made in the installed game. In the browser the map editor, **Import** (which makes a map from a song and its lyrics), submitting a map and reviewing one are unavailable, as are the settings that change nothing in a browser tab. They stay where the game has them and say "Unavailable in browser" when they are used, through [BrowserUnavailable.cs](../src/Typebeat.Play/Game/BrowserUnavailable.cs). `prepare.py` replaces the ways in that it knows of, and `BrowserGame` in [Program.cs](../src/Typebeat.Play/Program.cs) stops the editor and the import screen if anything else opens them. The skin layout editor works, and finished maps can still be opened from a file.

## Source and assets

The game is the `external/typebeat-osu` gitlink and the private resources are the `external/type-beat-assets` gitlink, at the tag of the package version the game references. [upstream.json](../src/Typebeat.Play/upstream.json) pins the osu-framework release the game references (its tag's commit and the archive's digest) and the payload digest of the resources version. [prepare.py](../src/Typebeat.Play/prepare.py) copies the game and extracts digest-checked osu-framework and NMeCab archives into `.local/play`. It stops when the game references a framework or resources version other than the pinned one. Edit the overlay, never the generated files. Each replacement checks its expected upstream match count, and every replacement is tried before the build stops, so one run lists everything an upstream change broke. `prepare.py --check` applies them all and stops before the packs.

[PlayAssets](../tools/PlayAssets/Program.cs) checks every embedded resource against the payload digest pinned in upstream.json. It hashes each resource, then hashes the UTF-8 names followed by their binary digests in ordinal name order. Building the same files on a different machine can change the DLL header. A mismatch in the payload still stops the build. When the resources version moves, the updater takes the new digest from what the assets tag builds (`dotnet run --project tools/PlayAssets -c Release -- --payload-of <nupkg>` prints it). Before that update is merged, compare the embedded files against the new official client.

The resource assembly retains its code and localisation tables. The game reads the original binary assets from `core.pack` and `extra.pack` in memory. The latter downloads after boot. [PlayShaders](../tools/PlayShaders/Program.cs) compiles shader pairs to GLSL ES at build time. The framework's renderer uses WebGL2, and the browser host handles audio, input and file selection.

The game connects to the serving origin. Its browser Realm adapter, settings and imported files persist in IndexedDB per origin. A one-year first-party cookie (`tb_play_prefs`, scoped to `/play`) backs up the setup flag and selected audio, display, input and language settings. The game prefers the full settings files when available. The cookie excludes credentials and account data. Clearing site data removes the saved preferences and local library.

On startup the page reads the IndexedDB keys and the managed Realm snapshot. It uses the snapshot’s file references to skip content owned by downloaded beatmap sets. Local-only imports, protected content, skins and replays keep their usual startup behavior, including files shared with downloaded songs. A cached song card uses the small server thumbnail. Choosing a song restores its files from IndexedDB before the game opens it. A subsequent storage sync releases the previous song’s unchanged files from the in-memory file system once their writes have committed. It retains files shared with the active song. This frees space for reuse inside the runtime. The browser may retain allocated WebAssembly memory and decoded assets in the engine’s own caches.

Online covers, avatars, backgrounds and flags use the game's trusted-domain checks, share pending requests, decode with the browser and fill sprites on update. Local textures stay synchronous.

## Japanese lyrics

The build compresses the four IPAdic 0.10.0 files separately. Together they download as about 13 MiB and occupy about 50.5 MiB after decompression. Before boot, the page supplies them to the browser version of LibNMeCab 0.10.1. The tagger pins those arrays in place of memory-mapped files. The importer's two reading indexes share the same bytes. The ruleset calls the IPA tagger, Kawazu text classifier and Hepburn division constructor directly so a synchronous lyric lookup never waits on a queued parse task. The browser copy of Kawazu 1.1.4 exposes that classifier. Dictionary and NMeCab notices are in `/client/packs/notices.txt`.

To check the actual ruleset in a running page, use the browser console after loading `/play`.

```js
const { Typebeat } = await getDotnetRuntime(0).getAssemblyExports('Typebeat.Play.dll');
['日本語', '東京', '音楽', 'こんにちは', '日本語'].map(s => Typebeat.Play.Program.Romanise(s));
// ['nihongo', 'toukyou', 'ongaku', 'konnichiha', 'nihongo']
```

## Updating the game

[update.py](../src/Typebeat.Play/update.py) moves the game gitlink to a newer game commit and does what follows from it:

- it moves the osu-framework pin when the game references another framework release;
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

The [Game update workflow](../.github/workflows/game-update.yml) does this on GitHub. Every hour it compares the game's main with the pin on main and with the open update. When either is behind, it moves the pins, builds the client, runs the unit, parity and wire-compat tests and the browser smoke test, and pushes the result to `automation/game-update`. One pull request carries the report and a table of the checks. Its title starts with "Game update needs a person" when a check failed. A person merges it, and the merge deploys as any push to main does. When someone pushes a fix to that branch, later updates are added on top of it instead of replacing it. The workflow can also be started by hand from the Actions tab, optionally for a given game commit.

- `SUBMODULE_TOKEN` is the read token CI already uses.
- `GAME_UPDATE_TOKEN` is optional: a fine-grained token with Contents and Pull requests write access to this repository. Without it the workflow pushes and opens the pull request with its own token. GitHub then starts no CI on that pull request; close and reopen it to run CI, though the update workflow has already run the same checks.
- The repository variable `GAME_UPDATE_AUTOMERGE` set to `true` merges an update when every check passed and nothing needs a person. It requires `GAME_UPDATE_TOKEN`, since a merge with the workflow's own token would not start the deploy. It is off unless set.

To update within a minute of a game push rather than within the hour, the game repository can send a dispatch from its own workflow on pushes to main. This needs a token there with Contents write access to this repository:

```yaml
- run: gh api repos/Sparpp/typebeat-web/dispatches -f event_type=game-updated
  env:
    GH_TOKEN: ${{ secrets.WEB_DISPATCH_TOKEN }}
```

## Production and checks

The [workflow](../.github/workflows/ci.yml) uses `SUBMODULE_TOKEN` for checkout with read access to the private resources. Pull requests stage the browser files before the website tests. Deployment builds the client on the runner, including fast ships. Only the staged client and the existing aligner copy travel with the website source. The submodules, NuGet feed, generated sources and build intermediates stay off the server.

Before a local `docker build .`, run the full build above. The [Dockerfile](../Dockerfile) publishes the ASP.NET app with its staged static files and checks the runtime and packs before producing the final image. A server-only publish without staging will still use the classic picker outside Docker.

With the test database configured as in the README, run

```sh
dotnet test tests/Typebeat.Web.Tests -c Release --filter 'FullyQualifiedName~Website.'
```

The browser client tests cover catalog paging, map visibility and difficulty selection. With the client staged they also verify the shared navigation and delivery of the runtime and dictionary. The classic picker tests request that route explicitly.

The automated [browser smoke test](../tests/BrowserSmoke/smoke.py) runs on pull requests and in the game update. It needs a full build with `--automation`, `dotnet build typebeat-web.slnx -c Release`, Google Chrome and Node. It starts the site on a throwaway database, registers a player and seeds a generated map. It then drives the staged client in headless Chrome through a map link on a slowed-down page (the download must leave out the map's video), an autoplay to the results screen, the editor and Import (which must say that they are unavailable), signing in and out on the site and in the game (each must follow the other), the realtime connections and a typed play that stalls for a second, whose score must reach the database. Last, in a fresh profile, it imports the map's full package with its video and plays it, and no video may load. It fails on a page error or on a page that stops drawing for 10 seconds, which is how an unfinished blocking wait shows. Screenshots and logs go to `.local/smoke`. `TYPEBEAT_TEST_PG_ADMIN` overrides the PostgreSQL login, as for the wire-compat tests.

For a manual check of caching, open Play in a fresh browser profile, dismiss setup, enter Solo and search for a single song. Check the Network panel for zero package downloads until selection, then one `/api/v2/beatmapsets/{id}/download` request. Start gameplay and refresh. Setup should stay closed, the selected set should remain playable and there should be no duplicate cards. Cache two sets and reload again. Check that opening Solo reads no song bodies, switching sets restores only the selected files and playing the first set again needs no further package download. Clear only IndexedDB to check that the cookie still suppresses setup. When throttling an avatar or cover, the page should continue animating and the image should appear when the request completes.

## Remaining differences

The port still runs on one browser thread. The desktop importer's synchronous metadata lookups can briefly pause a map import. First load is substantial, with a roughly 78 MiB core pack in addition to the runtime and dictionary. Desktop-only features such as Discord integration and native windows are unavailable. Exact visual and timing parity across every map, skin and browser has not been verified.

Beatmap videos are never downloaded or played: they can be many times the size of the rest of a set, and the browser has no video decoder. Every download asks the site for the set without its video (`?noVideo=1`; the site keeps a video only when it is also the set's audio). The set overlay offers that single download, and the settings that only concern video are hidden. A set that still holds a video, such as a local import, plays with its background image.
