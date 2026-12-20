# Running type!beat in the browser

Keep the production C# game, screens and ruleset on .NET WebAssembly. Start with a browser port of the framework host. Use JavaScript for browser APIs and try WebGL 2 first. Full visual parity is unproven. The next decision depends on seeing the real menu draw and accept input.

## What ran locally

The [macOS release feed](https://typebeat.sh/releases/releases.osx.json) listed 2026.1219.1. Its downloaded package matched the feed's SHA-256. The game's embedded informational version identified [2b5a096](https://github.com/Sparpp/typebeat/tree/2b5a096abd00c37d10c29936e29a36bc8a818439), the same commit as the web submodule and game main at the time of testing. The released typebeat.Game.Resources.dll matched NuGet 2026.1025.0 byte for byte (SHA-256 8898a70d9ce8aff7d605ea28e2e2ca90d08803ad56ff324e295be583e7c62b3f). Recheck both pins when a new client ships.

The standalone [probe](../tools/BrowserProbe) references the actual game projects. In Chrome, typing `beat` advanced the original TypingEngine combo from 0 to 4 using synthetic timestamps. Seven PNGs used by [ButtonSystem](../external/typebeat-osu/typebeat.Game/Screens/Menu/ButtonSystem.cs) decoded directly from the assembly. No desktop process or stream is involved. This only tests one synthetic line. The HTML is a diagnostic page and does not implement the game UI.

Two independent tests failed in the default single-threaded WebAssembly build.

- Constructing MainMenu hit Thread.Start in ThreadedTaskScheduler during CompositeDrawable static initialization. Changing the game loop to single-thread mode alone cannot fix this.
- Host.GetSuitableDesktopHost hit RuntimeInfo's unsupported OS check. A working browser host also needs a canvas, an event loop, graphics, audio and storage.

The local agy checkout at `~/Documents/Audio and Video/typebeat optimization` was tested from an isolated copy of 2806edde including its working changes. Both builds passed the input and icon tests and failed on those same two framework paths. Both use ppy.osu.Framework 2026.1203.0, Realm 20.1.0 and the same resource package.

| Debug output | Production source | Local agy snapshot |
| --- | ---: | ---: |
| C# files in Game and TypeBeat ruleset, excluding bin and obj | 2,811 | 2,348 |
| Source size in decimal MB | 16.67 | 8.72 |
| Total bytes in top-level _framework/*.wasm.gz | 119,018,019 | 118,717,483 |
| Of which game resources | 94,371,666 | 94,371,666 |

The measured saving is 0.25%. These are build artifacts, not measured network traffic or heap use. Some cuts removed unused features, while others compacted source formatting. Keep the live pin and review individual removals from agy only when they simplify a specific browser dependency.

## Implementation order

1. **Get a frame on screen.** Start from the [exact framework revision](https://github.com/ppy/osu-framework/tree/163d3f6d5f43403781dde2610ec9b5cb064a4858). Add a browser platform to RuntimeInfo. Replace the browser path in ThreadedTaskScheduler with a cooperative queue and avoid synchronous waits. Split Platform/GameHost.cs startup, windowUpdate and shutdown so requestAnimationFrame drives one update and draw at a time. Keep the host alive between callbacks. Test a single textured drawable and pointer hit testing before booting OsuGameBase.
2. **Prove the menu can be reused.** Adapt CreateGLRenderer and the graphics surface to WebGL 2. Test shader translation, masks, blending, font atlases, framebuffers and blur. Batch draw data across the [C# and JS boundary](https://learn.microsoft.com/en-us/aspnet/core/client-side/dotnet-interop/?view=aspnetcore-10.0). Load the original ButtonSystem, then MainMenu with minimal service adapters. Check Play, Solo, Multi, Browse, Import, Settings, back and hover transitions against the same release at matched resolution, UI scale and animation time. Record frame time and memory before considering WebGPU.
3. **Keep the exact art while shrinking startup.** Generate a versioned asset manifest from the pinned resource assembly at build time. Resolve the game's own OsuIcon descriptions and resource paths. Compare extracted hashes against the release and fail on missing entries. Replace the monolithic browser resource dependency with a resource store that preloads the menu set and fetches additional groups before screen transitions. Check redistribution rights for fonts and media. Cache compressed files by content hash, keep active decoded assets in RAM and textures on the GPU, and free old song data on transitions. Three minutes of stereo float PCM at 48 kHz alone takes about 66 MiB. Avoid keeping the whole library decoded.
4. **Play one song end to end.** Replace BASS with Web Audio and drive the simulation from the audio clock. Map browser input timestamps to it, including pause, seek, focus loss and IME input. Use the real beatmap loader, ruleset, HUD and results screen. Compare a fixed replay against the released client for judgements, combo, accuracy and score. Isolate Realm-backed key bindings, settings and library access behind browser storage adapters using IndexedDB and an in-memory working set. Test one local file import without modifying its source.
5. **Integrate Play after the slice works.** Lazy-load the browser build from the website. Test a fresh browser without the desktop client. Verify the release build with trimming, localization and resource lookup, review the ImageSharp 3.1.11 audit warnings before accepting untrusted files, then extend coverage to browsing, multiplayer and the remaining screens.

If the GL adapter cannot reproduce the required effects, keep the C# screens and implement a browser renderer for the framework's draw data. If the screen dependencies themselves prove inseparable, retain C# simulation and scoring and rebuild only the display layer in TypeScript using the same assets and screenshot tests. A Rust rewrite would still need all the platform adapters and a separate parity effort. Reserve it for an isolated measured bottleneck.

## Reproduce

From the web repo with .NET 10 and Python 3 installed, run the following commands and open http://127.0.0.1:5092/. The probe is deliberately separate from the public website.

```sh
git submodule update --init --depth 1 external/typebeat-osu
dotnet build tools/BrowserProbe
python3 -m http.server 5092 --bind 127.0.0.1 --directory tools/BrowserProbe/bin/Debug/net10.0/wwwroot
```

## Claude Code handoff

> Work locally in ~/typebeat-web on codex/browser-production. Read docs/browser-port.md and run tools/BrowserProbe. Preserve the live submodule pin, the previous main branch and the agy checkout. Start with a local framework source override at the pinned revision. Fix the two recorded browser startup failures and draw one original textured C# drawable, then the real ButtonSystem with pointer and keyboard input. Keep desktop behavior unchanged. Use the original asset store and compare against release 2026.1219.1. Avoid redrawing icons, streaming or replacing the gameplay engine. Record the next concrete blocker if the menu fails. Keep verification focused, commit changes locally, leave a runnable localhost build and do not push.
