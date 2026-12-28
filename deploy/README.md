# Deploy

Single Hetzner box, Docker Compose. Caddy terminates TLS for `typebeat.sh` and
reverse-proxies to the ASP.NET app; Postgres lives on the private compose network.

## Running compose on the box

**Every compose command on the box goes through `./deploy/up.sh` from `/opt/typebeat-web`.** That is
what CI itself calls for the build, the swap and the caddy reload (`.github/workflows/ci.yml`), and
the commands in this file are written that way.

```
cd /opt/typebeat-web
./deploy/up.sh up -d app          # the shape every example below uses
```

**`docker compose -f deploy/compose.prod.yml …` is WRONG and this file used to tell you to run it.**
With `-f` alone, compose takes the project directory from the compose FILE's directory, which has
two consequences, both bad:

- the app's build context `.` resolves to `deploy/` instead of the repo root, so the image build
  reads the wrong tree;
- the project name defaults to that directory's name, `deploy`, so the containers become
  `deploy-app-1` and the volumes `deploy_appdata`. That is a **second, empty stack**: a fresh
  Postgres with no data, next to the real `typebeat-web-*` one, on the same disk.

Without `up.sh`, the equivalent is to state both explicitly, from anywhere:

```
docker compose -p typebeat-web --project-directory /opt/typebeat-web \
  -f /opt/typebeat-web/deploy/compose.prod.yml up -d app
```

`-p typebeat-web` is the project name the live containers and volumes already carry
(`typebeat-web-app-1`, `typebeat-web_appdata`), and `--project-directory` is what puts the build
context back on the repo root. Getting either wrong is the failure above.

`up.sh` is tracked in this repo as `deploy/up.sh` (mode 100755). It is the whole wrapper:
`cd /opt/typebeat-web` and then `docker compose --project-directory /opt/typebeat-web -f
deploy/compose.prod.yml --env-file deploy/.env "$@"`. Every deploy ships it over the box's copy
(and re-applies the executable bit, see the Ship step in `ci.yml`), so a change to it is reviewed
and deployed like any other file.

## First deploy

1. DNS: an `A` record `typebeat.sh -> <server ip>` must resolve (DNS-only at first, so
   Caddy's ACME HTTP challenge reaches the box; switch Cloudflare to proxied afterwards).
2. On the box, in the repo root (`/opt/typebeat-web`):
   ```
   ./deploy/up.sh up -d --build
   ```
   `deploy/.env` (git-ignored) must define `POSTGRES_PASSWORD`. Compose reads it automatically
   when named `.env` in the compose file's directory, or pass `--env-file deploy/.env`.
3. Watch Caddy obtain the certificate:
   ```
   ./deploy/up.sh logs -f caddy
   ```
4. Verify: `curl https://typebeat.sh/health` returns `ok`.

## Update

A deploy is a push to `main` (through `./ship-website.ps1` from the parent repo, never a bare
`git push`); CI builds the image on the box, swaps the app container, reloads caddy and checks
`/health`. By hand on the box the equivalent is `./deploy/up.sh up -d --build`.

What a deploy costs the users (backlog 368): only the MIGRATIONS run before the new container
listens. The backfill sweeps (Pace, Fingerprint, Language, Song, the refunds, Pp) run afterwards in the
`StartupSweeps` hosted service, so pages, scores and logins work as soon as the app is up. Two
things wait for the sweeps and answer **503 with Retry-After** until they are through: BSS package
ingest (the full upload, the patch, the upload-session complete; the game retries a 503, and a
chunked upload keeps its chunks) and the website's Rank button. `/health` is liveness and never
waits; `/health/ready` says `sweeping`, `ready` or `failed: <Stage>`. The log line to watch for is
`Startup sweeps: done in N s`. A sweep that throws no longer kills the boot: it is logged as
`Startup sweeps: <Stage> FAILED`, the sweeps after it do not run, the rank button opens, and
package ingest stays refused if the failure was at or before the fingerprint backfill (opening it
would let a re-upload demote a ranked map), until a restart.

### Shipping under load

Most deploys need none of this. Use it for a deploy whose diff has a new migration, a
`LyricPace.VERSION` or `GameplayFingerprint.VERSION` bump (each re-sweeps the whole catalogue at
boot), or a `PerformancePoints.VERSION` bump (re-prices every score):

1. Pick a low-traffic hour.
2. Check for uploads in flight: `docker exec typebeat-web-app-1 ls /data/upload-sessions` (an
   in-progress chunked upload survives the swap, but its complete is held until the sweeps finish).
3. Read the diff for new files under `src/Typebeat.Web/Data/Migrations/` (are they additive? see
   Rollback below) and for the VERSION bumps above.
4. Optionally turn maintenance on: `touch /opt/typebeat-web/deploy/maintenance.on`. Every request
   then answers 503 with Retry-After (a small page for browsers, a plain-text body for the game and
   the API) EXCEPT `/health` and `/health/ready`, so CI's health check still sees the app and the
   deploy does not roll itself back, and `/api/v2/realtime/status`, so the ship script's live-match
   check still sees the matches (hub connections opened before the flag keep running). No reload is
   needed (see `deploy/maintenance.caddy`).
5. Ship (`./ship-website.ps1`).
6. Watch the boot: `docker logs -f typebeat-web-app-1` until `Startup sweeps: done`, or poll
   `curl -s https://typebeat.sh/health/ready` until it says `ready`.
7. Maintenance off: `rm /opt/typebeat-web/deploy/maintenance.on`.
8. Check `curl https://typebeat.sh/health` says `ok`, and that one upload goes through.

The flag is git-ignored, so a deploy's tar never creates or removes it: if you turned it on, only
you turn it off. During an ordinary swap (no flag) a browser page load that hits the gap between
the old container stopping and the new one listening gets a "restarting" page (503, Retry-After 15)
instead of a bare 502; the game and the API keep the bare 502, which they already retry. NOT YET
VERIFIED: whether Cloudflare passes that origin 503 page through untouched (it should, since it only
substitutes its own page when it cannot reach the origin, but check once from a browser during a
deploy).

### Rollback (automatic)

The deploy job tags the image the RUNNING app container was created from as
`typebeat-web-app:previous` before it builds. If the swap or the health check fails, the
"Roll back to the previous image" step prints the failing container's last 150 log lines, runs
`docker tag typebeat-web-app:previous typebeat-web-app` and
`./deploy/up.sh up -d --no-build --no-deps --force-recreate app`, and re-checks `/health`. The job
stays red either way. A failed build or caddy reload does not trigger it (the running app was never
touched). The same by hand:

```
docker image ls typebeat-web-app          # latest and previous
docker tag typebeat-web-app:previous typebeat-web-app
./deploy/up.sh up -d --no-build --no-deps --force-recreate app
```

A healthy deploy writes its commit to `deploy/.deployed` on the box, and the deploy job refuses a
commit older than that one, so running an old CI run again does not take the site back. To deploy
an older commit that way on purpose, delete the file first. Reverting in git needs nothing.

Limits, read them before relying on it:

- **Migrations are forward-only.** The old binary ignores the applied migrations it does not know
  (`Db.MigrateAsync`) and runs against the newer schema, so a rollback is safe only when the failed
  deploy's migrations were additive (new tables, new nullable columns, new indexes). A rename, a
  drop or a NOT NULL without a default can leave the old binary broken too; then fix forward.
- **A `GameplayFingerprint.VERSION` bump** makes the rollback re-sweep the whole catalogue at boot
  (the backfill compares versions with NOT LIKE, both ways), and the next good deploy sweeps it
  again. Package ingest is held for both sweeps. Pace and pp versions use `<` and are untouched by
  a rollback.
- **Files evicted from the disk stay gone** for an older image. One from before the package cache
  (backlog 530) cannot rebuild a map download, and one from before the private bucket (531) cannot
  fetch an uploaded file; rolled back to, it answers 404 for those. See "The assembled packages are
  a cache" under Disk for how to keep the way back open on the first deploy.
- **The Caddyfile is not rolled back**: a broken Caddyfile fails the reload step (caddy keeps the
  old config) and needs a fix forward.
- `:previous` is whatever was RUNNING, so after a deploy that went red without rolling back (a
  failed caddy reload, say) it is the new image. Check `docker image ls typebeat-web-app` before a
  manual rollback.

After any `deploy/Caddyfile` change, verify the running container actually sees the new content
(CI reloads caddy on every deploy, but if the md5s below ever differ, run
`./deploy/up.sh up -d --force-recreate caddy` and re-check):

```
md5sum deploy/Caddyfile
./deploy/up.sh exec -T caddy md5sum /etc/caddy/deploy/Caddyfile
```

## Takedown runbook (DMCA / removed sets)

Flipping `beatmapsets.status` alone is NOT the whole takedown; stored artifacts and edge
caches keep serving until you finish all four steps:

1. Flip the status (origin pages/API/media start 404ing immediately):
   ```
   docker exec -it typebeat-web-postgres-1 psql -U typebeat -d typebeat \
     -c "UPDATE beatmapsets SET status = 'removed' WHERE id = <SET_ID>;"
   ```
   Plays made while the map was ranked keep their pp, score and first places, and stay on their players'
   profiles and in the rankings by title, with no link, cover or replay (`taken_down_from`,
   `104_plays_outlive_takedowns.sql`). For a map whose plays should not count, or whose title may not be
   shown either, add this:
   ```
   docker exec -it typebeat-web-postgres-1 psql -U typebeat -d typebeat \
     -c "UPDATE beatmapsets SET taken_down_from = NULL WHERE id = <SET_ID>;"
   ```
2. Delete the set's served artifacts from the appdata volume (covers, preview, assembled
   packages; the content-addressed `files/` blobs stay, they are not directly addressable):
   ```
   docker exec typebeat-web-app-1 sh -c \
     "rm -rf /data/covers/<SET_ID> /data/previews/<SET_ID>.mp3 /data/packages/<SET_ID>"
   ```
   The uploader is the one person who can still download a removed set, and the package is rebuilt
   from the blobs if they do; nobody else can reach it. If a notice requires the files themselves
   gone, see "Deleting one file for good" under "Uploaded files on a private R2 bucket".
3. Purge the Cloudflare cache for the set's media URLs (dashboard → Caching → Purge by URL:
   `https://typebeat.sh/covers/<SET_ID>/*`; the prefixes `typebeat.sh/previews/<SET_ID>.mp3`, whose
   addresses end in the version (`?v=3`), and `typebeat.sh/play/library/<SET_ID>`, where the browser
   game gets the set's song and pictures),
   or purge everything for a single-set site. All of them are served with at most `max-age=86400`, so even
   without a purge every cache ages out within a day; the purge closes that window.
4. If the takedown was a DMCA notice, note the set id + notice reference in the report row
   (`reports` table) so repeat-infringer tracking works.
5. With the R2 bucket configured (see "Large downloads on Cloudflare R2" below), the set's public
   package copies live there too, under unguessable `packages/<SET_ID>/<v>-<hash>.typb` keys that a
   redirect may already have handed out. The status flip stops new redirects at once; delete the
   copies and purge the download host:
   ```
   aws s3 rm --recursive "s3://$R2_BUCKET/packages/<SET_ID>/" \
     --endpoint-url "https://$R2_ACCOUNT_ID.r2.cloudflarestorage.com" --region auto
   docker exec -it typebeat-web-postgres-1 psql -U typebeat -d typebeat \
     -c "UPDATE set_versions SET public_key = NULL WHERE set_id = <SET_ID>;"
   ```
   then purge `https://dl.typebeat.sh/packages/<SET_ID>/*` in Cloudflare (Caching, Purge by URL
   or by prefix). Copies are cached for a day (`public, max-age=86400`), like covers.

Browser caches cannot be purged remotely; the one-day `max-age` bounds them.

## Origin-side ingest (upload dies at the edge)

Since backlog 189, the client submits BSS uploads via the direct-origin host
(`bss.typebeat.sh`, DNS-only, not proxied through Cloudflare) already, so this runbook now
covers the rarer case where even the direct host is unreachable from the user's network (their own
path drops the body mid-flight, not a Cloudflare-edge issue). The triage below (BssUpload log
grep) is unchanged.

When a submission never reaches Kestrel, the user cannot retry their way out of it: nothing on our
side ever saw the request. The workaround is to run the upload from the box itself, straight at
the app container over the compose network, holding a short-lived token that acts AS that user.

**First confirm the request really never arrived.** Every server-side rejection logs under the
`BssUpload` category:

```
./deploy/up.sh logs --since 24h app | grep BssUpload
```

Lines naming the user's set (422 / 413 / missing `beatmapArchive`) mean the app DID receive the
upload and rejected it: that is a normal rejection, fix the package with the user rather than
ingesting around it. **NOTHING** for the window in which the user says they tried, while they
report a transport failure client-side, is this runbook's case.

1. Get the package. Ask the user for the exact `.osz` their client tried to submit, over any
   channel that is not our origin (DM, drive link). Land it on the box, then verify it before
   touching the API:
   ```
   ls -l /root/ingest/package.osz                # at most 100 MiB (PackageValidator cap)
   sha256sum /root/ingest/package.osz            # cross-check against the user's own hash
   unzip -t /root/ingest/package.osz             # archive must be intact
   unzip -p /root/ingest/package.osz '*.osu' | grep -iE 'BeatmapID|BeatmapSetID'
   ```
   The ids from the last line are what the server validates the package against, so they tell
   you which set and difficulty slots this package expects to land in.

2. Check whether those slots already exist. In an edge failure they almost always do: the
   client's JSON step is tiny and succeeds, only the multipart body dies.
   ```
   docker exec -it typebeat-web-postgres-1 psql -U typebeat -d typebeat -c \
     "SELECT bs.id AS set_id, bs.status, b.id AS beatmap_id, b.filename
        FROM beatmapsets bs LEFT JOIN beatmaps b ON b.set_id = bs.id
       WHERE bs.owner_id = (SELECT id FROM users WHERE username = '<USERNAME>')
       ORDER BY bs.id, b.id;"
   ```
   Ids matching the package's embedded ids = slots are allocated, **skip step 4**.

3. Issue a short-lived token for the user. The admin CLI is not in the published app image, so
   run it in a throwaway SDK container (that image is already on the box as the app's build
   stage) joined to the compose network. `mkdir` first: NuGet hard-fails restore when the local
   feed declared in `nuget.config` is absent, and `external/packages` is not in the checkout.
   ```
   mkdir -p /opt/typebeat-web/external/packages
   set -a; . /opt/typebeat-web/deploy/.env; set +a
   docker run --rm --network typebeat-web_default -v /opt/typebeat-web:/repo -w /repo \
     -e TYPEBEAT_DB="Host=postgres;Port=5432;Database=typebeat;Username=typebeat;Password=$POSTGRES_PASSWORD" \
     mcr.microsoft.com/dotnet/sdk:10.0 \
     dotnet run --project tools/admin -- issue-token <USERNAME> 30
   ```
   It prints the bearer token on its own line plus the token id to revoke in step 6. 30 minutes
   is the default and 240 the maximum; take the shortest window that fits the op. Confirm the
   network name with `docker network ls --filter name=typebeat` if the run cannot resolve
   `postgres`. Export the token for the curls below: `TOKEN=<paste>`.

4. **Only if step 2 showed no allocated slots**, create or re-target the set. `app:8080` is the
   app's container-internal address (`ASPNETCORE_URLS` in `compose.prod.yml`, the same target
   `deploy/Caddyfile` proxies to), so this bypasses Cloudflare entirely.
   ```
   docker run --rm --network typebeat-web_default curlimages/curl:latest \
     -sS -i -X PUT http://app:8080/bss/beatmapsets \
     -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
     -d '{"beatmapset_id":null,"beatmaps_to_create":1,"beatmaps_to_keep":[],"target":"Pending","explicit":false,"notify_on_discussion_replies":false}'
   ```
   200 returns `{beatmapset_id, beatmap_ids, files}`. Semantics worth getting right:
   - `beatmapset_id`: `null` creates a fresh set (status `hidden` until the first successful
     upload publishes it); an id re-targets that existing owned set.
   - `beatmaps_to_create`: how many new difficulty ids to allocate.
   - `beatmaps_to_keep`: the existing difficulty ids that stay in the set. Any live difficulty
     NOT listed is dropped from the current version (the row survives for the scores FK, its
     `filename` goes NULL), so an omission silently unpublishes a difficulty. List every id the
     package contains. `keep + create` must land in 1..128.
   - The returned ids must match the `BeatmapID`/`BeatmapSetID` baked into the package's `.osu`
     files or step 5 will 422. That is exactly why this step is normally skipped: the user's
     client already ran it and built the zip around the ids it got back.

5. Upload the full package (`beatmapArchive` is the field name the server looks for):
   ```
   docker run --rm --network typebeat-web_default -v /root/ingest:/pkg:ro curlimages/curl:latest \
     -sS -i -X PUT http://app:8080/bss/beatmapsets/<SET_ID> \
     -H "Authorization: Bearer $TOKEN" \
     -F "beatmapArchive=@/pkg/package.osz"
   ```
   **204 No Content** is success: the version was cut and covers/preview/package artifacts are
   published. A 422 body carries the same message the in-editor wizard would have shown (take it
   back to the user), 403 means the token's user does not own the set, 429 is the rate limit
   below. Then verify:
   ```
   docker exec -it typebeat-web-postgres-1 psql -U typebeat -d typebeat -c \
     "SELECT id, status, updated_at FROM beatmapsets WHERE id = <SET_ID>;"
   curl -sS -o /dev/null -w '%{http_code}\n' https://typebeat.sh/beatmapsets/<SET_ID>
   ```

6. Revoke the token. Do this even if it is about to expire on its own:
   ```
   docker run --rm --network typebeat-web_default -v /opt/typebeat-web:/repo -w /repo \
     -e TYPEBEAT_DB="Host=postgres;Port=5432;Database=typebeat;Username=typebeat;Password=$POSTGRES_PASSWORD" \
     mcr.microsoft.com/dotnet/sdk:10.0 \
     dotnet run --project tools/admin -- revoke-token <TOKEN_ID>
   ```

Caveats:

- **This acts AS the user.** The set is owned by them, the creator field is force-set to their
  username, and nothing records that a maintainer pushed the bytes. Only ever run it on the
  package they sent you, with their say-so.
- **Rate limit: 12 uploads per hour per user** on the two upload routes, in-memory per app
  process. The user's failed attempts never reached the app so they did not count, but ask them
  to stop retrying while you work, and note the window resets when the app container restarts.
- **Body cap: 101 MiB** on the upload routes, with the package itself capped at 100 MiB. Going
  through `app:8080` bypasses Cloudflare's 100 MB proxied-body limit but neither of these.
- The normal gates still apply: an unverified account 422s, a non-owner 403s, and a set already
  taken down (`status = 'removed'`) 422s. The token grants no extra authority.
- The wire contract for these endpoints lives in `docs/m3-spec.md` (iron rule 2, lines 44-56).
  If anything above disagrees with it, that file wins. `PATCH /bss/beatmapsets/{id}` exists for
  delta uploads and is deliberately not used here: for this op the full package is what you have.

## Volumes

Five data volumes (the live names carry the `typebeat-web_` prefix; Caddy keeps two more of its own,
`caddy_data` and `caddy_config`), and since S1-018 each one is mounted only where it is needed:

| Volume | Mounted by | Holds |
| --- | --- | --- |
| `pgdata` | postgres | the database |
| `appdata` | app (`/data`) | packages, covers, previews, replays, upload sessions, downloads |
| `dpkeys` | app (`/dpkeys`, `TYPEBEAT_DPKEYS_DIR`) | the Data Protection keyring: the email challenge and Google sign-in cookies, antiforgery tokens |
| `align_jobs` | app (over `/data/align-jobs`) and aligner (`/data/align-jobs`) | the server aligner's job exchange |
| `align_cache` | aligner (`/data/align-cache`, `TORCH_HOME`) | the aligner's model weights |

The aligner runs third-party ML code on user audio, so it sees only its two volumes: never the
uploads, the replays or the keyring. Until S1-018 it mounted the whole of `appdata` read-write, and
the keyring lived there as `/data/dpkeys`.

**The deploy that carried S1-018** created the three new volumes, and CI's one-time `Move the
keyring off appdata` step copied `/data/dpkeys/key-*.xml` into `dpkeys` before the new app started,
so no cookie or open form was invalidated. A deploy BY HAND (`./deploy/up.sh up -d --build`) does
not run that step; on a box that has never had it, run it first, after the build and before the
swap:

```
./deploy/up.sh build app
./deploy/up.sh run --rm --no-deps -T --entrypoint sh app -c \
  'ls /dpkeys/key-*.xml >/dev/null 2>&1 || cp -p /data/dpkeys/key-*.xml /dpkeys/'
./deploy/up.sh up -d app
```

Skipping it costs a fresh keyring: everyone midway through an email code or a Google sign-in starts
again, and a page left open needs a reload before its form posts. Sessions are not affected (they
are database tokens, not keyring-protected).

The aligner's jobs and model cache start empty on their new volumes: a job in flight across that
deploy was lost (its owner retries), and the worker fetches its weights again on start-up (about
140 MB). The old copies stay on `appdata`, hidden from the app by the new mount. Once the deploy has
settled (no rollback to `:previous` wanted any more, since that image still reads `/data/dpkeys`),
delete them from a throwaway container that mounts `appdata` alone:

```
docker run --rm --entrypoint sh -v typebeat-web_appdata:/data typebeat-web-app \
  -c 'rm -rf /data/dpkeys /data/align-cache && find /data/align-jobs -mindepth 1 -delete'
```

Empty `/data/align-jobs`, never delete the directory itself: it is the MOUNT POINT the running app
puts the `align_jobs` volume on. Removing it (as this command did until 2026-11-30) makes
`/data/align-jobs` vanish inside the live app container until the app is restarted; if that has
happened, `mkdir -p` it from the same throwaway container and `docker restart typebeat-web-app-1`.

## Backups

The backup volume (`/mnt/typebeat-backups`, 100 GB) is watched by the Discord bot and DMed to the
same user as the box's disk alert when it crosses 80 percent (backlog 516; the bot reads it through
a read-only mount, see the `discord-buddybot` README). Resize it in the Hetzner console when that
fires, then `resize2fs /dev/sdb`: the weekly uploads archive aborts once it cannot find ~1.1x the
uploads folder free.

`deploy/backup.sh`, which also copies each finished archive to the backups bucket on R2 when the
`R2_*` keys are in `deploy/.env`:

- `backup.sh db`: compressed `pg_dump`, meant nightly, 14-day retention.
- `backup.sh appdata`: tar of the `/data` uploads volume, meant WEEKLY, newest 2 tars kept
  (count-based, so skipped weeks never age out the only copies). The assembled map downloads
  (`data/packages`), the game's installers and update packages and the song list are left out: the
  app rebuilds the first from the blobs, a client ship uploads the second, and the app fetches the
  third again.
  **Once eviction is on** (`TYPEBEAT_BLOB_CACHE_GB`, "Uploaded files on a private R2 bucket" below)
  the tar holds only the uploaded files this disk still has, so it gets smaller, and it is no longer
  a whole backup by itself: for the rest, the private bucket and its lock ARE the copy. Restoring
  then takes the database dump, the tar, and that bucket with its four keys set.
- Both modes skip (and log) instead of running when the backup filesystem has <10 GB free;
  the 75 GB disk is shared with Postgres, and a skipped backup beats a wedged database.
- Assembled per-version download packages are pruned by the server itself (PackageIngest
  keeps the latest 2 per set; older ones stay reconstructible from the content-addressed
  blobs), so `/data` does not grow ~2x per re-submission forever.

**Nothing installs the schedule automatically; the box's root crontab starts EMPTY.**
After the first M3 deploy is up (the appdata job docker-execs into the app container, which
must mount `/data`), run `crontab -e` as root and add exactly:

```
17 3 * * *  /opt/typebeat-web/deploy/backup.sh db      >> /var/log/typebeat-backup.log 2>&1
47 3 * * 0  /opt/typebeat-web/deploy/backup.sh appdata >> /var/log/typebeat-backup.log 2>&1
```

Verify with `crontab -l`, and after the first scheduled night check
`/var/log/typebeat-backup.log` for `backup ok:` lines.

## Disk

The box has ONE 75 GB disk and everything shares it: Postgres, the `/data` uploads volume, the
docker images and their build cache, and the logs. On 2026-09-04 it reached 100 percent, Postgres
went unhealthy and refused connections, every page 500'd, and nothing anywhere said "disk". The
clean-up was entirely manual. **It filled AGAIN on 2026-09-26**, this time announcing itself as
journald writing "No space left on device" on the console, with the 80 percent Discord alert added
after the first fill never having posted anything. This section is what fills it, what is capped
automatically now, and the parts that still need you.

**What actually filled it, and what holds each one down now:**

| What | On 2026-09-04 | Held down by |
|---|---|---|
| `/data/packages` (assembled map downloads, a copy of what `/data/files` holds) | 18 GB by 2026-12 | a cache capped at `TYPEBEAT_PACKAGE_CACHE_GB`, below |
| `/data/files` (the uploaded files themselves) | 15 GB by 2026-12 | nothing, until `TYPEBEAT_BLOB_CACHE_GB` is set, below |
| `/data/downloads/releases/*.nupkg` (Velopack update feed) | 44 GB | the ship path prunes the box after every upload; with R2 configured the app's releases mirror deletes the pruned files from the bucket (backlog 380) |
| `/data/song-catalogue` (the outside song list) | not there yet | one file of 1.2 GB, plus a second one for the minutes it takes to replace it ("Song list", below) |
| docker build cache | 7 GB | `docker builder prune -af`, last step of every CI deploy |
| dangling `<none>` app images, one per deploy | not measured | `docker image prune -f`, added after the SECOND fill, below |
| container json logs (caddy's alone) | 352 MB | `logging:` caps in `compose.prod.yml`, 10m x 3 per service |
| systemd journal | 488 MB | a ONE-TIME manual cap, below |

`PackageIngest` also keeps only the latest 2 assembled packages per set (see Backups above). That
prune is per SET and about re-submissions; the release prune below is per CHANNEL and about client
builds. They are unrelated, and neither covers the other.

**The assembled packages are a cache** (`Packages/PackageCache.cs`). After the startup sweeps, soon
after each upload or rebuild, and hourly, while `/data/packages` totals more than
`TYPEBEAT_PACKAGE_CACHE_GB` (2 by default; 0 or below keeps everything) the least recently used ones
are deleted. One that is downloaded again is rebuilt from `/data/files`, which costs a second or so
before the download starts. A package is only deleted if it can be rebuilt: a set version names it
and all its files are stored. Nothing is lost when one goes, and most downloads never notice,
because with the R2 bucket configured the bucket serves them and the local copy is not opened at
all. While the disk guard refuses uploads (below) rebuilt packages are not kept.

```
docker logs typebeat-web-app-1 | grep 'Package cache'
```

The first start with this in it deletes whatever is over the cap at once. Packages assembled before
it are not byte for byte what a rebuild makes (the maps inside are), so a download of one that was
paused across that first deletion may have to be started again; later rebuilds are identical.

An app image from before this cannot rebuild a package: rolled back to one, the site answers 404 for
every download whose package has been deleted. To keep that way back open while a new version
settles, set `TYPEBEAT_PACKAGE_CACHE_GB=0` in `deploy/.env` before the deploy that first carries
this, and take it out again later.

**What has NO retention at all**, so it grows with use and no code here will ever shrink it:

- `/data/files/` content-addressed blobs (15 GB by 2026-12). Write-once by design (`IFileStore`:
  "Blobs are write-once and never deleted here"), which is what makes old package versions
  reconstructible. It grows with every distinct uploaded file, forever, and a takedown deliberately
  leaves the blobs behind. This is the one that can be moved off the disk: with a private R2 bucket
  set up and `TYPEBEAT_BLOB_CACHE_GB` set, it becomes a cache of that size ("Uploaded files on a
  private R2 bucket").
- `/data/replays/{scoreId}.osr`, one per score, capped at 5 MB each (`ReplayEndpoints.MaxReplayBytes`).
  Housekeeping's replay retention (below) prunes the ones outside its keep rules (on by default
  since S1-038); the keepers, a player's best plays among them, grow with use like everything else.
- Postgres (`pgdata`). No cap, and it is the component a full disk kills first.
- `/root` release staging from the client ship path, and the systemd journal: both manual, below.

### Release retention (automatic, in the ship path)

`ship-client.ps1` runs `Invoke-ReleasePrune` on the box after it uploads, so `/data/downloads/releases`
can no longer grow without bound (every ship used to add a full package of roughly 200 MB plus a
delta, on every channel, forever). What it keeps, in order of authority:

1. every file advertised by a live feed (`releases.win.json`, `releases.linux.json`,
   `releases.osx.json`, and since backlog 555 the Intel Mac channel's `releases.osx-x64.json`),
   because deleting one breaks an update already in flight. A channel whose feed cannot be fetched
   is skipped entirely.
2. every manifest (`RELEASES`, `RELEASES-<channel>`, `releases.*.json`, `assets.*.json`). Only
   `*.nupkg` is ever deleted.
3. the packages of the **3 newest versions per channel** (win/linux/osx/osx-x64).
4. anything it cannot classify, kept and printed so you can look.

3 is a judgement call from the recovery, not a derived number. Nothing breaks for a client older
than the window: Velopack falls back to the newest Full package when no delta chain reaches it, and
the newest Full is always feed-referenced by rule 1. `-DryRun` prints the exact delete list and
stops, which is the way to sanity-check it after changing `Keep`.

With R2 configured the bucket follows the box by itself (backlog 380, the releases mirror in
"Large downloads on Cloudflare R2" below): a nupkg this prune deletes from `/data/downloads/releases`
is deleted from the bucket's `downloads/releases/` on the mirror's next sweep, so the prune only ever
has to touch the box.

### Container logs (automatic, but NOT retroactive)

Every service in `compose.prod.yml` declares `logging: driver json-file` with `max-size 10m` and
`max-file 3`, so the worst case is 30 MB per container instead of docker's default of unbounded.

**A log cap only applies to a container CREATED after it.** Compose recreates a service when its
definition changes, so:

- `app` picks it up on the next deploy (CI does `up -d app`).
- `caddy` picks it up on the next deploy too (CI does `up -d caddy`).
- **`postgres` does not: CI never touches it.** Recreate it once, by hand, when you are willing to
  take a few seconds of downtime:
  ```
  cd /opt/typebeat-web && ./deploy/up.sh up -d postgres
  ```
  Check it took with `docker inspect --format '{{.HostConfig.LogConfig}}' typebeat-web-postgres-1`.

An existing oversized log file is not truncated by any of this. Delete or truncate it once (find it
with `du -sh /var/lib/docker/containers/*/*-json.log`), or just recreate the container.

### Docker images (automatic, added after the SECOND fill)

Every deploy builds a new app image and MOVES the `typebeat-web-app` tag onto it. The previous image
is not deleted, it just loses its tag and becomes a dangling `<none>`, and until 2026-09-26 nothing
on the box ever collected those: one leaked image per push to `main`, on the root filesystem,
forever. `docker builder prune -af` does not touch images, only the build cache.

Worse, the build-cache prune made each leak BIGGER. With the cache gone, the next deploy re-runs the
Dockerfile's `apt-get install … ffmpeg` from scratch, so the new image's base layers get fresh
digests and stop being shared with the dangling old one, which then holds its own full copy of them
(the apt layer is the bulk of an app image, not the published DLLs).

`.github/workflows/ci.yml` now ends with `docker image prune -f`, right after the build-cache prune.
Dangling only (no `-a`): nothing tagged is removed, and an image still used by a container cannot be
pruned at all. It runs after the health check and the caddy reload, so the image being served is
tagged and in use by then.

One extra image is kept on purpose since backlog 368: before each build the deploy tags the image
the running container uses as `typebeat-web-app:previous` (the automatic rollback's target, see
Update, "Rollback"). Being tagged, it survives `docker image prune -f`; retagging it on the next
deploy leaves the one before it dangling, which that deploy's prune then collects. So a healthy box
holds exactly two app images, `latest` and `previous` (check with `docker image ls
typebeat-web-app`), plus, briefly, a failed deploy's image after a rollback, until the next green
deploy prunes it.

Check what is actually there with `docker system df` (the `RECLAIMABLE` column) and
`docker image ls -f dangling=true`. Old images from BEFORE this step landed are not cleaned by the
deploy: `docker image prune -f` once, by hand, reclaims them.

### Journal (one manual step, once)

The systemd journal is not managed by anything in this repo and had grown to 488 MB. Cap it on the
box:

```
mkdir -p /etc/systemd/journald.conf.d
printf '[Journal]\nSystemMaxUse=100M\n' > /etc/systemd/journald.conf.d/size.conf
systemctl restart systemd-journald
journalctl --vacuum-size=100M
```

Do **not** add that file to the repo. Nothing in the deploy consumes `/etc/systemd/*`: the CI tar
lands in `/opt/typebeat-web` only, so a copy kept here would drift silently and mislead the next
reader into thinking it is deployed.

### Server aligner (backlog 413)

Backlog 287 retired the server-side aligner; backlog 413 brought it back as an OPT-IN on the game's
import screen, for players who cannot run the local aligner. It is the `aligner` service in
`compose.prod.yml`: a Python worker (`deploy/aligner/worker.py`) that runs one job at a time out of
`/data/align-jobs` on its own `align_jobs` volume (see Volumes), with the app's half in
`src/Typebeat.Web/Align/AlignJobStore.cs` and the routes under `/api/v2/typebeat/server-align`.
The old `POST /api/v2/typebeat/align` stays a 410 for clients built before 287.

**Where the aligner script comes from.** Not from this repo: the image runs the aligner the GAME
PIN ships (`external/typebeat-osu/lyriclab/`), so moving the pin (which `ship-website.ps1` does)
is what moves the server's aligner version. The box's build context has no submodules, so the CI
deploy job stages the pinned `lyriclab/` into `deploy/aligner/lyriclab/` (git-ignored) before the
tar, and the Dockerfile copies it. A build without that directory fails at the COPY. A hand build
on the box (`./deploy/up.sh build aligner`) reuses whatever the last CI deploy staged there.

**What CI does.** After the app is healthy, `Build + start aligner worker` hashes
`deploy/aligner/` (Dockerfile, worker.py, the staged script), skips the build when the running
image carries the same hash as its `typebeat.aligner.inputs` label, and then `up -d aligner`. So an
ordinary web deploy costs the worker nothing, a pin bump rebuilds only the image's last layers (the
torch install sits above them), and the container is recreated only when its image or compose
definition changed. A recreate kills the job in flight; the new worker fails it ("restarted while
processing this job") and the player retries.

**Resources (owner, check before the first deploy).**

- RAM and CPU: the service is capped at `mem_limit: 5g` and `cpus: 3`, as before 287. The box must
  have that headroom next to Postgres and the app, or a demucs peak makes them swap. The worker uses
  three torch threads (`ALIGN_THREADS`).
- Disk: the image is roughly 2 GB (CPU torch is the bulk), built once on the box; a pin bump adds a
  small top layer and leaves the old image dangling until the deploy's image prune. The model caches
  live in `/data/align-cache` (`TORCH_HOME`, the `align_cache` volume): the demucs checkpoint (about 80 MB) on the first job
  and the fused path's QMUL weights (57 MB), which the worker fetches at start-up. Jobs are small:
  the worker deletes a job's audio, stems and outputs the moment it ends (a 64 MB upload at most,
  only while queued or running) and the rest of the directory after 48 hours.
- The weekly appdata backup (`backup.sh appdata`) excludes both directories (`align-jobs` is
  still visible to it, mounted into the app's `/data`).

**Limits** (all in `AlignJobStore.cs`; the job timeout, the pending age and the retention are also
in `worker.py` and must stay equal): one active job per player (409), 10 jobs per player per UTC
day (429), 20 pending jobs in all (503), a 64 MB audio and 64 KB lyrics cap (422), a 20 minute
run timeout, a 3 hour pending limit, and a 6 a minute submission speed bump per account. A
submission is also refused with 503 when the worker's heartbeat (`/data/align-jobs/worker.json`,
every 15 s) is older than 2 minutes, and with 507 while the disk guard refuses uploads.

**First deploy.** Nothing by hand is required: the first deploy that carries this builds the image
(several minutes, mostly the torch download) and starts the worker. Watch it come up with
`./deploy/up.sh logs -f aligner`: the first lines name the aligner version, then the QMUL weights
being fetched. If the box still has the pre-287 cleanup left undone (an old `typebeat-web-aligner`
image), the new build simply replaces it. A `/data/align-cache` left on `appdata` is no longer read
since the cache has its own volume; Volumes says how to remove it.

**Turning it off.** `./deploy/up.sh stop aligner`: within two minutes the heartbeat goes stale and
every submission gets the 503 ("not running right now ... use the local aligner"), and any job
still pending is failed when its owner next polls. `./deploy/up.sh start aligner` brings it back,
and so does the next deploy (CI runs `up -d aligner` every time), so a longer outage also needs the
CI step disabled.

### Alerting

`GET /api/v2/ops/disk` (see `src/Typebeat.Web/Endpoints/OpsEndpoints.cs`) reports
`{ totalBytes, freeBytes, usedPercent }` for the filesystem holding `TYPEBEAT_FILE_ROOT`. It is gated
by `TYPEBEAT_BUDDY_KEY` exactly like the bot's score feed (404 when the key is unset, 401 on a wrong
key), and it is a dumb readout: no threshold, no state.

**What that number is, precisely.** A process in the app container cannot run the host's `df` and
cannot see the host mount table. What it CAN see is the filesystem backing the path it measures, and
that is a real filesystem: `appdata` is an ordinary named docker volume, so its data sits under
`/var/lib/docker/volumes/typebeat-web_appdata/_data` on the host and `/data` in the container is a
bind of that directory. Same device, so the answer equals `df /` on the host.

**THE PINNED ASSUMPTION: the docker data root and `/` are one device.** Point `appdata` at a separate
disk (the box already has one, the 100 GB backup volume at `/mnt/typebeat-backups`) and this endpoint
silently starts describing THAT device while `/` goes unwatched, which is where the images, the build
cache, the journal and `/root` staging all live. No code can detect the swap. If you ever move the
volume, move the measurement with it.

Two smaller honesty notes:

- `usedPercent` divides by the TOTAL size while `freeBytes` is what a non-root writer can have, so on
  ext4's 5 percent root reserve it reads a few points above `df`'s `Use%`. That direction is
  deliberate: it fires early, not late.
- A probe that fails answers **503**, and since the second fill a readout of "zero-size filesystem"
  is treated as a failed probe too, for the same reason: `0.00 percent used` is the most reassuring
  number this endpoint could possibly emit, and it would mute the alert permanently.

**The boot line, which needs nothing but a deploy.** Every app start logs the reading once:

```
docker logs typebeat-web-app-1 | grep 'Disk:'
Disk: 61.4 percent used on the filesystem holding '/data' (28.9 GiB free of 75.0 GiB). ...
```

That exists because the alert chain below has five independent ways to be silent and all five are
silent by construction. The boot line has none of them.

**The alert chain, and every way it goes quiet.** The Discord bot polls the endpoint and sends a
direct message when usage crosses 80 percent, edge-triggered on its side so a full disk does not
spam. Its keys (`BUDDY_DISK_DM_USER_ID`, the recipient's Discord user id, and its threshold/interval
siblings) live in the bot's own `.env` next
to `BUDDY_API_KEY`, which must equal this box's `TYPEBEAT_BUDDY_KEY`. The `discord-buddybot` README is
the authority on the key names. Nothing posts, with no error visible anywhere, when any of these is
true:

1. `TYPEBEAT_BUDDY_KEY` is unset on the app: the endpoint 404s by design, and the bot logs "feed
   returned 404" as a retry warning, forever.
2. `BUDDY_DISK_DM_USER_ID` is blank or unreadable in the bot's `.env`: the disk poller never starts
   at all (the score poller keeps working, so the bot LOOKS healthy in its channel). The old
   `BUDDY_DISK_CHANNEL_ID` is no longer read; the bot logs a warning if it is still set.
3. The bot's container is not running, or is running an image built before the disk poller existed.
   The bot is a separate stack from this one and is not deployed by this repo's CI.
4. The endpoint answers 503, or the bot cannot reach the site: every failure is a warning line in the
   bot's log and the next tick retries. Nothing is posted.
5. Discord refuses the DM: the recipient left every server the bot is in, or turned off DMs from
   server members. The bot logs `disk alert NOT sent: Discord refused the DM` and retries next tick.

So the alert firing is never evidence the guard works; only a test crossing or a deliberate check is.
Quick manual check, from anywhere:

```
curl -sS -H "X-Buddy-Key: $TYPEBEAT_BUDDY_KEY" https://typebeat.sh/api/v2/ops/disk
```

### Disk guard and housekeeping (automatic, backlog 365)

The alerting above only TELLS you. Since backlog 365 the app also defends itself, so a fill degrades
uploads instead of taking Postgres (and with it every page) down.

**The disk guard** (`src/Typebeat.Web/Storage/DiskGuard.cs`) classifies the same statvfs reading the
ops endpoint takes, cached for `TYPEBEAT_DISK_PROBE_SECONDS` (15):

| Level | When | Effect |
|---|---|---|
| `normal` | above every threshold | nothing |
| `low` | under `TYPEBEAT_DISK_LOW_GB` (10 GiB) free | report only; `/health` says `ok disk-low ...` |
| `uploads_refused` | the file root under `TYPEBEAT_DISK_UPLOAD_FLOOR_GB` (5 GiB) | replay PUT and every BSS write answer 507, avatar/banner uploads show a form error, `/health` says `degraded: ...` |
| `critical` | the Postgres filesystem under `TYPEBEAT_DISK_CRITICAL_GB` (2 GiB, WAL headroom) | all of the above, plus new score TOKENS answer 503, so a player is told before playing |
| `unknown` | a probe failed or read a zero-size filesystem | nothing is refused; `/health` says `ok disk-unknown` |

Score SUBMISSION is never refused: a play that already holds a token is one row and is accepted. A
refused replay upload is not lost either: the game re-uploads its own best replays from the
leaderboard once space is back. Every level change logs a `Disk: level A -> B` warning, and the boot
line now has a second half, `Disk: guard level ...`, with the thresholds and which filesystem the
critical level watches.

**The Postgres probe.** With `TYPEBEAT_PG_PROBE_PATH` empty the critical level reads the file root,
which is right while pgdata and appdata share the root disk. Once pgdata moves to its own device,
mount it read-only into the app (`pgdata:/pgdata-probe:ro` under `app.volumes` in
`compose.prod.yml`) and set `TYPEBEAT_PG_PROBE_PATH=/pgdata-probe` in `deploy/.env`. Tradeoff to
approve first: the app container can then read the database files (it already holds the password).
Keep `/` watched by at least one probe after that move, see the pinned assumption above.

**`GET /api/v2/ops/disk` gained four additive fields**: `level` (the classification above, of THIS
reading, a pure function of the numbers and not an edge, so the "no server-side state" rule holds),
`pgFreeBytes` (only when the Postgres probe is distinct, otherwise null), `replayBytes` (the sum of
stored replay sizes, null if the database cannot answer) and `lastSweepAt` (the last completed
housekeeping pass, null before the first). The bot reads with `.get`, so it ignores them until it is
taught a second edge on `level`. `blobs` came later ("Uploaded files on a private R2 bucket").

**Housekeeping** (`src/Typebeat.Web/Ops/Housekeeping.cs`), the app's first background service, on
when `TYPEBEAT_HOUSEKEEPING=true` (compose's default), first pass two minutes after boot, then
hourly, under a Postgres advisory lock. Each pass deletes, in batches of 5000:

- `oauth_tokens` revoked, or with both halves expired, more than 7 days ago (every refresh and every
  website session inserts one, so this table only grew);
- `email_tokens` expired more than 7 days ago;
- `score_tokens` NEVER CONSUMED and older than 7 days (a consumed token is read by the refund and
  played-version rules and is never touched);
- `beatmapset_downloads` rows older than 365 days (the per-set `download_count` is a separate
  column, so counts do not move);
- expired chunked upload sessions;
- cover jpegs of set versions below latest - 1, except the version `cover_key` names. The ingest now
  also prunes the version that just left the window, so after the first pass this is a catch-up only.

The first pass of each UTC day also takes two snapshots, both kept for good: every player's rank
(`rank_history`) and the WPM their profile shows (`wpm_history`, a row per change; nothing reads it yet).

The database itself records two more things, whoever makes the change (triggers, migration 090): username
changes (`username_history`) and restrictions made and lifted (`restriction_history`). The admin tool's
`restrict-user <username> [reason]` and `unrestrict-user <username> [reason]` store the reason. For a change
made by hand, run `SET typebeat.reason = '...';` first in the same psql session.

Housekeeping never deletes content-addressed blobs under `/data/files/`. The pass never runs VACUUM:
after the FIRST pass on the box, run `VACUUM (ANALYZE) oauth_tokens, score_tokens, email_tokens;`
by hand, and keep `VACUUM FULL` for a maintenance window.

**Replay retention**, `TYPEBEAT_REPLAY_SWEEP=off|dryrun|on`, **on by default** (S1-038; it shipped as
dryrun, and an unrecognised value still means dryrun, never on). A stored replay is
KEPT when any of these holds: it is among the player's top `TYPEBEAT_REPLAY_KEEP_TOP_N` (3) plays on
that beatmap on its board (ranked and unranked separately, passed plays first, then the board
order); it is the player's best pp play on that beatmap; it is pinned; it was uploaded within `TYPEBEAT_REPLAY_KEEP_DAYS` (30); someone else watched
it within `TYPEBEAT_REPLAY_KEEP_VIEWED_DAYS` (90). Everything else is pruned: the object is deleted,
`replay_key` nulled and `scores.replay_pruned_at` stamped (migration 042); the score row itself is
untouched and a later re-upload clears the stamp. `TYPEBEAT_REPLAY_SOFT_CAP_GB` (10) only warns; a
keeper is never deleted to meet it. Keep `TYPEBEAT_REPLAY_KEEP_TOP_N` at 1 or more: 0 would drop the
top-N rule entirely, a player's best ranked play included. Each pass logs:

```
docker logs typebeat-web-app-1 | grep 'replay sweep'
Housekeeping: replay sweep pruned N replays, B bytes (x GiB); y GiB of replays stored.
Housekeeping: replay sweep dryrun, would prune N replays, B bytes (x GiB); y GiB of replays stored.
```

The first is `on`, the second `dryrun` (set `TYPEBEAT_REPLAY_SWEEP=dryrun` in `deploy/.env` to go
back to counting only, `off` to skip the sweep). **Pruning is permanent:** a pruned replay can no
longer be watched or re-derived, and the first pass after the switch (two minutes after boot) prunes
the whole backlog at once, so the deploy that turns it on is announced and preceded by a fresh
appdata tar (or ships with `TYPEBEAT_REPLAY_SWEEP=dryrun` in `deploy/.env` until both are done).
Note that `tools/score-recalc` reports pruned rows as their own case, `pruned`, which a bare
`--unreplayable keep|unrank` does NOT decide: a supersede run that hits one needs
`--unreplayable pruned=keep` (recommended) or `pruned=unrank`. The same goes for `replay-not-served`
and `beatmap-withdrawn`.

### Diagnosing a fill (owner, on the box)

In order. This is the 2026-09-26 sequence: it finds where the space went before touching anything,
then answers why the alert was silent.

```
df -h /                                                   # the number that matters, host side
docker system df                                          # images / containers / volumes / cache, with RECLAIMABLE
docker image ls -f dangling=true                          # leaked per-deploy app images
journalctl --disk-usage                                   # has the SystemMaxUse cap been applied?
du -sh /var/lib/docker/volumes/typebeat-web_appdata/_data/*   # which /data subtree grew
du -sh /root/* 2>/dev/null                                # leftover release staging from the client ship path
du -sh /var/lib/docker/containers/*/*-json.log            # container logs, in case a cap never took
```

Then the two checks for why nothing warned:

```
docker ps --filter name=buddy                             # is the bot even running?
docker exec typebeat-web-app-1 printenv TYPEBEAT_BUDDY_KEY   # empty = the endpoint 404s by design
grep BUDDY_DISK_DM_USER_ID /path/to/buddybot/.env         # blank = the disk poller never started
docker logs --tail 200 <buddy container> | grep -i disk   # 'disk feed error' = it polled and failed
```

`docker logs typebeat-web-app-1 | grep 'Disk:'` is the cross-check that does not depend on any of
that. Reclaim, in the order that is safest: `docker image prune -f`, then `docker builder prune -af`,
then `journalctl --vacuum-size=100M`, then the one-time cleanups above (`/root`
staging), and only then look at `/data` itself. Free space FIRST, restart Postgres, then fix the
cause: a wedged Postgres is the symptom, never the cause.

## Monitoring

- Uptime: UptimeRobot keyword monitor on `https://typebeat.sh/health` (keyword `ok`,
  5-min interval). Public status page: <https://stats.uptimerobot.com/E7XRJ7vfer>.
- `/health` answers 200 with one of: `ok`; `ok disk-low <n> GiB free`; `ok disk-unknown`; or, once
  the disk guard refuses writes, `degraded: disk <n> GiB free, writes refused` (plus
  `, scores paused` at the critical level). The degraded body never contains the substring `ok`,
  so the keyword monitor alerts on it by itself, independently of the Discord bot. CI's post-deploy
  check accepts `^(ok|degraded)`, so a deploy onto a nearly full disk is not marked failed. A
  database outage is still a 500.
- `GET /api/v2/realtime/status` (public, anonymous, no database, `Cache-Control: no-store`) says
  what a deploy would end right now, in counts only:
  `{"open_rooms":1,"users_in_rooms":2,"users_in_gameplay":2,"live_spectator_sessions":3,"watched_spectator_sessions":1}`.
  The hubs' rooms and sessions are memory, so swapping the container ends every match in progress
  and cuts off every watcher. `users_in_gameplay` (room users loading or playing) is the number to
  wait for; `live_spectator_sessions` counts every streamed play, solo ones included, which survive
  a deploy. `/health` stays plain text for its keyword monitor and CI.
- **Failure signature: if EVERYTHING 500s and Postgres looks unhealthy, check `df -h` first.** A
  full disk presents as a database fault, not a disk fault: Postgres logs
  `57P03 the database system is in recovery mode` (or refuses to start at all), the app's every
  query fails, and the site returns 500 on all pages while `/health` also goes red. The database is
  the victim, not the cause. Free space, then restart Postgres, then read the Disk section above
  for what to stop it recurring.

## Enabling the game-download CTA

The `/download` page shows "coming soon" until both of these are true:

1. The release zip exists in the uploads volume:
   ```
   docker cp typebeat-win-x64.zip typebeat-web-app-1:/data/downloads/typebeat-win-x64.zip
   ```
   (create the `downloads/` directory first if needed).
2. `deploy/.env` on the box sets `TYPEBEAT_GAME_DOWNLOAD=typebeat-win-x64.zip`, then
   `./deploy/up.sh up -d app` recreates the app container so the
   variable (forwarded by compose.prod.yml's environment block) reaches the app.

Each platform card is independent and has its own key; a platform with no key set (or no file
stored) just shows "coming soon" rather than a dead link. The Linux, macOS and Android artifacts are
published by the game repo's `build-linux.yml` / `build-macos.yml` / `build-android.yml` workflows
under stable, un-versioned names, so their keys are set once and never change:

| Key | Card | Value the workflow publishes |
|-----|------|------------------------------|
| `TYPEBEAT_GAME_DOWNLOAD` | Windows | (whatever the Windows installer is named) |
| `TYPEBEAT_GAME_DOWNLOAD_LINUX` | Linux | `typebeat-linux.AppImage` |
| `TYPEBEAT_GAME_DOWNLOAD_MACOS` | macOS (Apple Silicon) | `typebeat-macos.pkg` |
| `TYPEBEAT_GAME_DOWNLOAD_MACOS_INTEL` | macOS (Intel), no `.env` line needed | `typebeat-macos-intel.pkg` |
| `TYPEBEAT_GAME_DOWNLOAD_ANDROID` | Android, no `.env` line needed | `typebeat-android.apk` |

All of them must be declared in `compose.prod.yml`'s `environment:` block: compose does not forward
undeclared host env vars, so an `.env` entry with no matching declaration is silently ignored.

The Intel Mac key (backlog 555) and the Android one are the exceptions to "set it once in `.env`":
`compose.prod.yml` defaults them to `typebeat-macos-intel.pkg` and `typebeat-android.apk`, the names
`build-macos.yml` and `build-android.yml` always deploy, and the page offers each only once its file
exists. The Intel Mac build has no card of its own. Every Mac browser's User-Agent says
"Intel Mac OS X", Apple Silicon included, so the macOS card links the Apple Silicon installer and
`wwwroot/js/download-arch.js` moves its button and mirror link onto `/download/game-macos-intel`
when the browser shows an Intel Mac (the architecture client hint in Chromium browsers; the WebGL
renderer, or the GPU's texture formats in Safari). Unsure means Apple Silicon.

With R2 configured the app's releases mirror ALSO copies the installers to the bucket
(`downloads/<name>`, Cache-Control `no-cache` because the names are stable, so the edge revalidates
by ETag). The card then takes its
size from the bucket's copy (cached about a minute) and `/download/game*` on the Cloudflare hosts
302s there; the box keeps its copy for the direct mirror link and as the fallback when the bucket
has none. The keys above still decide which cards exist.

## Large downloads on Cloudflare R2 (dual-home, backlog 364)

Off until ALL five of `TYPEBEAT_R2_ENDPOINT`, `TYPEBEAT_R2_BUCKET`, `TYPEBEAT_R2_ACCESS_KEY_ID`,
`TYPEBEAT_R2_SECRET_ACCESS_KEY` and `TYPEBEAT_R2_PUBLIC_BASE_URL` are set; with any one missing the
app logs `Public object store: disabled (...)` at startup and every route behaves exactly as before.
On, a request on a Cloudflare-proxied host (`typebeat.sh`, `typebeat.mingda.sh`) for one of these
gets a `302` (Cache-Control `no-store`) to the bucket's custom domain, AFTER the visibility gate and
the download counter:

| Route | Redirects when | Bucket key |
|---|---|---|
| `/download/game`, `-linux`, `-macos`, `-macos-intel`, `-android` | the bucket holds the installer | `downloads/<name>` |
| `/releases/*.nupkg` | the bucket holds the file (since backlog 380; a stat cached about a minute) | `downloads/releases/<name>` |
| `/beatmapsets/<id>/download` and the `/api/v2` alias | the set is published and `set_versions.public_key` is set; with `?noVideo=1` only when the map has no video to leave out | `packages/<id>/<v>-<hash16>.typb` |

The direct-origin hosts (`bss.typebeat.sh`, `bss.typebeat.mingda.sh`, override with
`TYPEBEAT_R2_DIRECT_HOSTS`) never redirect: they exist for players whose transfers stall on the
Cloudflare path, which the bucket's domain is on too. Manifests (`RELEASES`, `releases.*.json`,
`assets.*.json`), `bundled-*.typb`, covers, previews and `/play` audio always stay on the box. The
bucket only holds COPIES and is not a backup: the box can rebuild every package from its own files.

Packages reach the bucket from `PackageIngest` after each commit (a failure is logged and the
download streams locally), the ingest's prune deletes the bucket copies of versions it prunes, and a
background backfill copies the latest package of every published set that has none yet (it starts
with the app, is never awaited, and resumes on the next boot).

Installers and nupkgs reach it from the BOX, not from the ship paths (backlog 380): the app's
releases mirror (`Storage/ReleasesMirror.cs`) owns the bucket's `downloads/` prefix. It sweeps at
start, on every change under `/data/downloads` (a file watcher, debounced 10 s) and every 5 minutes
regardless. Each sweep uploads every file in `/data/downloads/releases` except the manifests
(`RELEASES`, `releases.*.json`, `assets.*.json`, never mirrored) and dot-named temps, plus the
configured installers, whenever the bucket's object is missing, a different size, or (for an object
it wrote itself, whose ETag is the MD5) different content; and it deletes every object under
`downloads/` whose box file is gone, except when the box holds nothing mirrorable at all (an
unmounted root must not empty the bucket). It never touches `packages/`. Each upload or delete is
tried three times; whatever still fails is retried on the next sweep. One log line per sweep
(`docker logs typebeat-web-app-1 | grep "Releases mirror"`), and `GET /api/v2/ops/mirror` (the
`X-Buddy-Key` gate, 404 when `TYPEBEAT_BUDDY_KEY` is unset) returns the last sweep's counts and
`error`, and every failing key with when it first failed. Because a nupkg only redirects once the
bucket holds it, a mirror that is behind or down means updates stream from the box, never a 404 at
the edge. Objects the 364 backfill uploaded multipart carry an ETag that is not the MD5, so for those
a size match is accepted (counted as `unverified`) rather than re-uploading every package once.

**Turning it on, in order:**

1. Cloudflare: create the bucket; connect a custom domain in the same zone (for example
   `dl.typebeat.sh`) and DISABLE the `r2.dev` URL; add a Cache Rule for that host, "Eligible for
   cache", Edge TTL "use cache-control header", and do not cache 404s (`.nupkg`, `.typb` and
   `.AppImage` are not cached by default); make sure WAF and Bot Fight Mode do not challenge the
   Velopack or osu.Framework user agents there. Free plan: files over 512 MB are not edge-cached.
   Bucket CORS is only needed where a page has to read a download by script, which nothing on the
   site does since the browser game takes its maps from `/play/library`. For that, the bucket's CORS
   policy must allow the site's origin, `GET` and `HEAD`, and the headers the script sends, and the
   download host's cached copies must be purged once, since they hold answers without the header:
   ```
   [{"AllowedOrigins": ["https://typebeat.sh"], "AllowedMethods": ["GET", "HEAD"],
     "AllowedHeaders": ["x-api-version", "x-typebeat-user-agent", "x-client-instance", "x-client-device"],
     "MaxAgeSeconds": 7200}]
   ```
2. One bucket-scoped R2 API token with Object Read and Write, for the server. Never the
   account-wide token. (CI and `ship-client.ps1` no longer need one since backlog 380.)
3. Optional since backlog 380 (the mirror's first sweep uploads everything the bucket lacks, and
   the nupkg redirect waits for it): backfill the release feed and the installers from the box by
   hand, then verify:
   ```
   docker run --rm -v typebeat-web_appdata:/data \
     -e RCLONE_CONFIG_R2_TYPE=s3 -e RCLONE_CONFIG_R2_PROVIDER=Cloudflare \
     -e RCLONE_CONFIG_R2_ACCESS_KEY_ID=... -e RCLONE_CONFIG_R2_SECRET_ACCESS_KEY=... \
     -e RCLONE_CONFIG_R2_ENDPOINT=https://<ACCOUNT_ID>.r2.cloudflarestorage.com \
     rclone/rclone copy /data/downloads/releases r2:<BUCKET>/downloads/releases \
       --include '*.nupkg' --header-upload 'Cache-Control: public, max-age=86400'
   ```
   plus the same for the three installers into `r2:<BUCKET>/downloads/` with
   `--header-upload 'Cache-Control: no-cache'`, then `rclone check` both. Confirm the volume name
   with `docker volume ls` first. Every nupkg a live manifest names must be there: a delta that
   404s fails the update.
4. `deploy/.env`: the five `TYPEBEAT_R2_*` values (the server's token), then
   `./deploy/up.sh up -d app`, and check the startup log line names the bucket.
5. Rolling back is emptying one of the five and recreating the app container.

The game polls `bss.typebeat.sh/releases` FIRST and `typebeat.sh/releases` only as a fallback, so
update egress only moves to R2 once a client release swaps that order (a separate client change).

## Uploaded files on a private R2 bucket

Every file of every uploaded map lives once in `/data/files`, named by its hash, and nothing ever
deletes one. This section moves the bulk of them off the box, in two steps that are switched on
separately:

1. **Mirror.** A private R2 bucket gets a copy of every file. The box still keeps them all, so this
   step changes nothing anyone can see and can be undone by emptying one key.
2. **Evict.** The box then keeps only the most recently used ones, up to a size you choose, and
   fetches any other from the bucket when somebody needs it. This is the step that frees the disk.

Off until all four of `TYPEBEAT_BLOBS_R2_ENDPOINT`, `TYPEBEAT_BLOBS_R2_BUCKET`,
`TYPEBEAT_BLOBS_R2_ACCESS_KEY_ID` and `TYPEBEAT_BLOBS_R2_SECRET_ACCESS_KEY` are set. Covers,
previews, replays, avatars and the game's own downloads are not part of it and stay on the box.

### Read this before step 2

**With eviction on, an evicted file exists only in that one R2 bucket.** Not on the box, and not in
the weekly tar, which can only hold what the box has. If the object is deleted there, by a leaked
token, a wrong click, or the account being closed, the map it belongs to is broken for good. So:

- **Do not turn eviction on before the bucket lock is in place.** The lock is what stops
  an object being deleted or overwritten, by anyone, the app's own token included. The app never
  deletes from this bucket and expects to be refused.
- The lock does not cover Cloudflare itself: losing access to the account loses the files. The way
  to be covered for that too is a **second copy of `files/` outside Cloudflare** (another provider's
  object storage, or a storage box), kept up by something like a weekly `rclone copy` from the
  bucket. Files never change once written, so each run only copies the new ones. This repo does not
  set one up.

Turning eviction on, and whether to keep a second copy first, is the owner's decision. Mirroring
(step 1) needs no such decision and can stay on by itself for as long as you like.

### Step 1: mirror

1. **The bucket.** Cloudflare dashboard, R2 object storage, Create bucket, for example
   `typebeat-files`. Leave it private: no custom domain, and the `r2.dev` URL off. It has to be a
   bucket of its own. The app refuses the public downloads bucket (`TYPEBEAT_R2_BUCKET`), and the
   backups bucket has lifecycle rules that would delete the files.
2. **The lock.** In the bucket's Settings, Bucket lock rules, Add rule: prefix `files/` (or every
   object), retention Indefinite. No lifecycle rules on this bucket, ever.
3. **The token.** R2, Manage API tokens, Create: permission **Object Read & Write**, and apply it to
   **this bucket only**. Keep the Access Key ID, the Secret Access Key, and the S3 endpoint it shows
   (`https://<ACCOUNT_ID>.r2.cloudflarestorage.com`).
4. **The keys.** In `deploy/.env` on the box, then `./deploy/up.sh up -d app`:
   ```
   TYPEBEAT_BLOBS_R2_ENDPOINT=https://<ACCOUNT_ID>.r2.cloudflarestorage.com
   TYPEBEAT_BLOBS_R2_BUCKET=typebeat-files
   TYPEBEAT_BLOBS_R2_ACCESS_KEY_ID=...
   TYPEBEAT_BLOBS_R2_SECRET_ACCESS_KEY=...
   ```
   And `TYPEBEAT_BLOB_CACHE_GB=0` for now: left out, it is 4 (`compose.prod.yml`), which is step 2.
5. **Check it is on.** The first line says where the files are kept, the second counts them once the
   startup sweeps are through:
   ```
   docker logs typebeat-web-app-1 | grep -E 'Stored files:|Blob mirror:'
   ```
6. **Wait for the first copy.** Until `pending` is 0:
   ```
   curl -sS -H "X-Buddy-Key: $TYPEBEAT_BUDDY_KEY" https://typebeat.sh/api/v2/ops/disk
   ```
   `blobs` in the answer is `mode` (`off`, `mirror` or `evict`), how many files are on this disk
   (`local`), in the bucket (`mirrored`) and still to upload (`pending`), when the two were last
   compared (`lastFullCheckAt`), and the last thing that failed (`lastError`, `lastErrorAt`; it stays
   after it stops failing, so read it with its time). `pending` is null, not 0, until the first
   comparison: null means not checked yet.

New uploads are copied within moments of arriving, and the two are compared in full every six hours.
The bucket being down never fails or slows an upload to the site; the copy waits and is tried again
every few minutes. A `pending` that stays above 0 for a day is a file that cannot be copied, and the
log (`grep 'Blob mirror'`) names it.

### Step 2: evict

On in production since 2026-12-11, at the 4 GiB `compose.prod.yml` defaults to. Only with the lock in
place (see "Read this before step 2"). To choose another size, in `deploy/.env`, then
`./deploy/up.sh up -d app`:

```
TYPEBEAT_BLOB_CACHE_GB=8
```

Hourly, while `/data/files` is larger than that, the least recently used files are deleted from the
box. Each one is first looked up in the bucket, and only deleted if it is there at the same size. Not
touched at all: files under 1 MiB, the maps' `.osu` files, and anything uploaded in the last 24
hours. So the folder can stay somewhat above the number. `docker logs typebeat-web-app-1 | grep
'Blob cache'` says what each pass did.

The first listen, download or edit of a map whose files are gone waits for the fetch, a second or
so. While R2 is down those maps fail (a 500, never a wrong "not found") and the rest of the site is
unaffected. An app image from before all this cannot fetch anything, so once files have been
evicted, do not roll back to one without pulling them back first (below).

### Going back

**Stop evicting:** set `TYPEBEAT_BLOB_CACHE_GB=0` and `./deploy/up.sh up -d app`. Nothing more is
deleted, and files come back one by one as they are used.

**Back to the disk alone.** Never remove the four keys while files are missing from the box: those
maps would be broken until the keys are back. First set `TYPEBEAT_BLOB_CACHE_GB=0` as above, make
sure the disk has room for all of them, and pull the rest back:

```
docker run --rm -v typebeat-web_appdata:/data \
  -e RCLONE_CONFIG_R2_TYPE=s3 -e RCLONE_CONFIG_R2_PROVIDER=Cloudflare \
  -e RCLONE_CONFIG_R2_ACCESS_KEY_ID=... -e RCLONE_CONFIG_R2_SECRET_ACCESS_KEY=... \
  -e RCLONE_CONFIG_R2_ENDPOINT=https://<ACCOUNT_ID>.r2.cloudflarestorage.com \
  -e RCLONE_CONFIG_R2_NO_CHECK_BUCKET=true \
  rclone/rclone:1.68.2 copy r2:<BUCKET>/files /data/files --size-only
```

Then the same command with `check` for `copy` and `--one-way` added, which must report 0
differences. Only then empty the four keys and `./deploy/up.sh up -d app`. The bucket can stay as it
is; the lock keeps it.

### Deleting one file for good

If a file has to be destroyed (a legal notice, say), deleting it from `/data/files` is not enough
while the mirror is on: the next request for it fetches it back. Remove the lock rule, delete
`files/<sha256>` from the bucket and from `/data/files`, and put the lock rule back. Check first that
no other map uses the same file (`SELECT version_id, filename FROM version_files WHERE sha256 =
decode('<sha256>', 'hex')`).

## Song list

The song choice in the editor's submission wizard, and the one reviewers have on a map's page, also
offer songs the game has no map of yet. They come from an outside list of 31 million songs, made from
MusicBrainz's core data (CC0: free for any use, no credit needed). It refreshes itself:

- `.github/workflows/song-catalogue.yml` builds it every Sunday, and whenever a push changes how it is
  made, and puts it on this repository's release `song-list` (about 660 MB).
- The app looks there when it starts and once a day, and fetches it if it changed
  (`Songs/SongCatalogueService.cs`). It keeps it in `/data/song-catalogue`: 1.2 GB, and twice that
  while a new one replaces it. Nothing is fetched while the disk guard says the disk is low.
- The file is read where it lies, so it takes no memory that Postgres could need.

```
docker logs typebeat-web-app-1 | grep 'Song list'
```

Without a list everything works, but only songs the game has maps of are offered. That is how it is
for the first hour or so after the deploy that first carries it, while the first list is being built.
`TYPEBEAT_SONG_LIST_URL=` (set, but empty) in `deploy/.env` stops the fetching; delete
`/data/song-catalogue` as well to stop using the list that is there. GitHub stops the weekly run of a
repository nobody has pushed to for 60 days; the list then only gets older.

## Enabling "Continue with Google"

Google sign-in is off until both `TYPEBEAT_GOOGLE_CLIENT_ID` and `TYPEBEAT_GOOGLE_CLIENT_SECRET`
are set; with either missing, no Google button renders anywhere and every `/auth/google` route
returns 404. To turn it on:

1. In the [Google Cloud console](https://console.cloud.google.com/), pick (or create) a project,
   then **APIs & Services > OAuth consent screen**: user type **External**, app name `type!beat`,
   a support email, the authorised domain `typebeat.sh`, and the scopes `openid`, `email` and
   `profile` (all three are non-sensitive, so no Google verification review is needed). Publish the
   app ("In production"); while it is in "Testing" only the listed test users can sign in.
2. **APIs & Services > Credentials > Create credentials > OAuth client ID**, application type
   **Web application**. Leave "Authorised JavaScript origins" empty (the flow is server side) and
   add exactly one **Authorised redirect URI**:
   ```
   https://typebeat.sh/auth/google/callback
   ```
   The app builds the redirect URI from the host the visitor is on, so it must match that host
   exactly, scheme and all. A local dev run would need `http://localhost:5089/auth/google/callback`
   added to the same client (or a separate dev client).
3. Copy the client ID and client secret into `deploy/.env` on the box:
   ```
   TYPEBEAT_GOOGLE_CLIENT_ID=1234567890-abc123.apps.googleusercontent.com
   TYPEBEAT_GOOGLE_CLIENT_SECRET=GOCSPX-...
   ```
   then `./deploy/up.sh up -d app` to recreate the app container. Both keys
   are declared in `compose.prod.yml`'s `environment:` block (compose ignores undeclared ones).

What it does once on: a Google sign-in whose Google account is already linked signs straight in
(it replaces both the password and the emailed code); one whose Google email matches an existing
account with a CONFIRMED email links that account and signs in; otherwise the visitor picks a
username and gets a new account with no password. The game client only signs in with a password,
so those accounts set one in Settings (confirmed by an emailed code). An existing account whose
email was never confirmed is not auto-linked (anyone can register an unconfirmed address from the
game client); its owner signs in with the password once, or resets it, then links Google from
Settings.

## Enabling "Link Discord account"

Players can link a Discord account in Settings, and it shows on their profile. The button is hidden
until both `TYPEBEAT_DISCORD_CLIENT_ID` and `TYPEBEAT_DISCORD_CLIENT_SECRET` are set:

1. In the [Discord developer portal](https://discord.com/developers/applications), create an
   application named `type!beat` (its name and icon are what players see on the consent screen). No
   bot is needed.
2. On its **OAuth2** page, add exactly one redirect, then copy the client ID and client secret:
   ```
   https://typebeat.sh/auth/discord/callback
   ```
   A local dev run would need `http://localhost:5089/auth/discord/callback` added as well.
3. Put both in `deploy/.env` on the box, then `./deploy/up.sh up -d app`:
   ```
   TYPEBEAT_DISCORD_CLIENT_ID=...
   TYPEBEAT_DISCORD_CLIENT_SECRET=...
   ```

Only the Discord account id and username are kept (scope `identify`, no email); the access token is
used once and dropped. It is never a way to sign in. A Discord account stays with the first account it
was linked to, even after unlinking: the admin tool's `discord-links <username>` lists an account's, and
`free-discord <discord_id>` lets one move. Clearing the two keys stops new links; accounts
already linked stay shown and can still be unlinked.

`TYPEBEAT_REQUIRE_DISCORD=on` makes a linked Discord account a requirement: without one an account can
still sign in to the website, browse and download, but cannot sign in to the game, upload maps, comment,
chat or play multiplayer, and its plays are held unranked. The first start with it on signs every game
install out, once (`Auth/GameSignOut.cs`); website sessions without "Remember me" end with them. A linked
Google account meets the requirement too, except for uploading maps and profile pictures. Linking ranks the held plays of the last 7 days. The admin tool's
`discord-exempt <username> on` lets one account off, and `off` ends that. Unset is off.

While it is on, housekeeping also deletes, once a day, accounts with no linked Discord or Google account, under 20 pp
and with no score in the last 30 days (`Ops/InactiveAccounts.cs`). Deletions start 30 days after the
requirement was turned on; until then the log says each day how many accounts match. Staff, restricted
and exempted accounts and the owners of published maps are never deleted. Turning the requirement off
stops the deletions, and turning it on again starts the 30 days over.

## Notes

- The app auto-migrates (`Data/Migrations/*.sql`) and auto-creates the `citext` extension on
  startup, so a fresh Postgres volume needs no manual bootstrapping.
- `TYPEBEAT_BEHIND_PROXY=true` makes the app trust Caddy's `X-Forwarded-*` headers (correct
  client IPs for rate limits, `https`/`wss` scheme in emitted URLs).
