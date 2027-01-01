# Waypoint Web вЂ” working plan and state

This file is the working plan for the fork branch `feat/web-panel` (`helamingo/Waypoint`). It is not an upstream
announcement and must be removed or replaced with user-facing docs before an upstream PR is opened.

## Working agreement

- Work only in the fork (`fork` remote = `https://github.com/helamingo/Waypoint.git`).
- Do **not** open upstream issues, PRs, comments or push branches to `LocalExile/Waypoint` until the user asks.
- Desktop and web use the same shared logic and behaviour. Shared launcher-core/desktop changes live on the
  `feat/shared-core` base branch; `feat/web-panel` builds on it and adds only the web host, web tests, docs, packaging,
  and web interface translation entries. Do not reintroduce web-only changes into shared/desktop files.
- Support both Windows and Linux server hosts.
- Security is mandatory: local admin only, loopback HTTP by default, HTTPS for LAN, server-side confirmations for
  destructive actions, no arbitrary filesystem or command endpoints.
- All changes stay in the fork until the user decides otherwise.
- `B:\proj\localExile\LocalExile` is a real checkout used for read-only smoke tests. Do not save settings, create backups
  or change accounts there without explicit permission or a disposable copy.

## Current state

Branch stack in the fork:
- `feat/shared-core` (based on `origin/main`): shared `Launcher.Core` logic and the desktop `Waypoint` / `Waypoint.Linux`
  adaptations that use it, so desktop and web execute the same behavior. It contains no `src/Waypoint.Web` files.
- `feat/web-panel` (based on `feat/shared-core`): the web panel, its tests, docs, packaging, solution entries and the
  web interface entries in the shared translation catalogs. `git diff feat/shared-core..feat/web-panel` is web-only.

New project: `src/Waypoint.Web` (`net10.0`, ASP.NET Core + Blazor Server). It references `src/Launcher.Core`; the
desktop projects consume the shared core from the base branch without referencing the web project.

Implemented:

- CLI:
  - `Waypoint.Web --repo <LocalExile> [--data <folder>] [--listen <url>] [--allow-insecure-http]`
  - `Waypoint.Web user add|remove <name> [--data <folder>] [--password-stdin]`
  - `Waypoint.Web cert [--data <folder>]`
- Default data folder: `%LOCALAPPDATA%\Waypoint-Web` on Windows, `~/.local/share/Waypoint-Web` on Linux (or `WAYPOINT_WEB_HOME`).
- Local admin store (`auth/users.json`), password hashing with ASP.NET Core `PasswordHasher`, security stamps,
  cookie authentication (`HttpOnly`, `SameSite=Strict`, 8h sliding expiration).
- First-run administrator in the browser: when no administrator exists, startup prints a one-time code from the process
  memory to the console; `/Setup` (anonymous only while empty) creates the first admin with the code (throttled, code
  not stored/logged, one-time); after that `/Setup` redirects to `/Login`. CLI `user add/remove` remains.
- Empty/new `--repo` folder accepted for in-browser installation; non-empty non-LocalExile folders refused.
- Local private CA and server certificate (`pki/`): generated with .NET `CertificateRequest`, SANs for localhost,
  hostname and local IPs; `cert` prints paths/fingerprints. HTTPS via `--listen https://...`.
- Loopback HTTP default; non-loopback plain HTTP refused unless `--allow-insecure-http` is explicit.
- Security headers (CSP, X-Frame-Options, nosniff, Referrer-Policy, Permissions-Policy, HSTS on HTTPS),
  Razor Pages antiforgery, authenticated Blazor hub/fallback.
- Pages:
  - `/install` Install & setup (release installs): folder status; LocalExile release list/install/update from GitHub
    (SHA-256 checked, saves backed up, forward-only, confirmation, live progress/Stop); game client (server folder path,
    bounded server search, Steam download via DepotDownloader QR sign-in/progress/Stop, confirmed remove); release setup
    wizard (`LocalExile setup --json`, client copy, first account over stdin, progress/Stop, needs-input handling);
    server-only mode (import prepared files without a game client, turn on/off). `/install/upload` streams prepared files
    from the browser for server-only mode (admin only, 600 MB limit).
  - `/connect` Players & network: remote address/ports saved into `Config/localexile.conf` (`Login.BindAddress`,
    `Gateway.BindAddress`, `Gateway.PublicAddress`, `Login.Port`, `Gateway.Port`, `Patch.Port`); hosts/firewall hints;
    opt-in Patch relay (raw TCP from `0.0.0.0:<relay port>` to loopback Patch port); player pack zip
    (`Game.patched.exe`, UTF-16LE `gateway_list.txt`, Steam `Bundles2/gateway_list.txt`, `README.txt` with launch and
    hosts steps).
  - `/tools` Tools & dependencies: checks PowerShell 7, Node.js, Python 3 and Git; on 64-bit Linux installs PowerShell 7
    and Node.js into `<data>/tools` from their official releases with published SHA-256 verification before extraction
    (no root, no PATH/system change), uses them immediately and again at each panel start; Python/Git only shown with
    package-manager hints. Missing `pwsh` is detected before adapter operations and produces a clear message instead of
    a raw process-start error (Overview links to the Tools page); direct server-only Start/Stop works without it.
  - `/` Overview & control: snapshot, services, requirements, conflicts, Refresh, Start/restart servers, Stop all,
    operation output.
  - `/logs`: live log sources, Clear, Clear all, Download, logs follow via `LogHub`.
  - `/modules`: module catalog, module details, shared settings form, save/reset via adapter `SaveContentSettings`.
  - `/leagues`: league list, visibility action, module choices via `SaveLeagueModules`, per-league settings.
  - `/mods`: installed mods, enable/disable, build, build all, reload, mod settings via `SaveModSettings`.
  - `/backups`: backup list, Back up now, restore saves, restore mod choices, delete вЂ” with server-side confirmation
    tokens (`PendingConfirmations`, one-time, 2 minute lifetime, bound to user/action/target).
  - `/accounts`: account/character list, create, rename, set password, delete вЂ” with confirmation tokens and
    read-only while servers/game run.
- Shared `SettingsForm.razor`: bool/text/number/choice/choices controls, raw JSON textarea for list/map/group/range.
- `WebRuntime`: serializes operations through one gate (one mutating operation at a time), invokes `RuntimeClient`
  adapter or `live.ps1` / release launcher, emits `Changed`/`Output`; `WebLogHub` tails server/launcher/client logs.
- Browser smoke test (Edge headless + CDP, temporary script `C:\Users\DF\AppData\Local\Temp\opencode\e2e-web.mjs`)
  verified after security changes: login with Cyrillic password, cookie flags, Refresh interaction/Blazor circuit,
  Modules (39, Core game rules 2 setting cards), Leagues selection + draft toggle enabling Save, Logs/Backups/Accounts/
  Mods pages render, logout redirect; no console errors. Login throttle and audit JSONL verified separately.

How to run locally:

```powershell
cd B:\proj\localExile\Waypoint
dotnet build src/Waypoint.Web/Waypoint.Web.csproj -c Debug
# create/update admin (asks password, min 12 chars)
dotnet run --project src/Waypoint.Web -c Debug -- user add admin
# start server (keep window open or run detached)
dotnet run --project src/Waypoint.Web -c Debug -- --repo B:\proj\localExile\LocalExile --listen http://127.0.0.1:8787
```

Local state currently has administrator `admin`; password is the user's chosen password (not stored in this file).
The web server may be running on `http://127.0.0.1:8787`; check with:

```powershell
Get-NetTCPConnection -LocalPort 8787 -State Listen -ErrorAction SilentlyContinue
```

If a background server started by the agent is gone after a session timeout, start it detached:

```powershell
$exe = 'B:\proj\localExile\Waypoint\src\Waypoint.Web\bin\Debug\net10.0\Waypoint.Web.exe'
Start-Process $exe -ArgumentList '--repo','B:\proj\localExile\LocalExile','--listen','http://127.0.0.1:8787' `
  -WorkingDirectory 'B:\proj\localExile\Waypoint' -WindowStyle Hidden
```

## Next phases (priority order)

### Phase A вЂ” Security hardening (in progress)

- [x] Login throttle/lockout: per remote IP + user, 5 failures -> 5 minutes, prunes expired entries; generic error
      while locked. Verified: 5 wrong attempts for `locktest`, 6th got "Too many failed attempts. Try again in 300 seconds."
- [x] Audit log: append-only JSON lines under `<data>/audit/audit-yyyy-MM.jsonl`, 0600/0700 on Linux; login
      success/failure/lockout, logout and WebRuntime operations recorded with the acting admin user (fallback `web`),
      action, result and title. Never log passwords. Verified operation audit entries show `"user":"admin"`.
- [x] Audit log viewing and retention: `/audit` lists the newest 1,000 entries with search, result and date filters;
      retention previews and prunes entries older than a chosen day count (1-3650, last day always kept) after a
      server-side one-time confirmation, deletes empty monthly files and audits `audit:prune`. Middleware captures the
      request client IP in an ambient context; `AuditLog.Write` uses it when callers pass null, so WebRuntime operations
      from circuits now include the remote IP alongside login/logout/setup. Unit tests and local browser E2E cover
      reading, filters, preview/cancel/confirm, file deletion and IP capture; the lab browser smoke loaded `/audit`
      (300+ entries), search/reset and retention controls without errors.
- [x] Change logout from GET `/Logout` to POST form (antiforgery); GET shows a confirmation form and POST signs out.
- [x] Server-side confirmation for `Stop all` via `PendingConfirmations` (pending UI prompt; not executed in smoke test).
- [x] Clean `WebLogHub` log directory creation (no one-shot flag / race).
- [x] Validate `Origin` on `/_blazor` requests: cross-origin hub handshake gets 403; browser same-origin circuit works.
- [x] Review `Referer`/Origin behavior for reverse proxies: origin check compares `Origin` authority with Host;
      forwarded headers trust only loopback proxies by default; Razor Pages forms use antiforgery; hub requires auth.
- [x] Trusted proxy handling documented in `docs/web.md` (reverse proxy section).
- [x] Reviewed endpoints/DTOs: no arbitrary file-write/command endpoints, log download restricted to known sources,
      account/settings DTOs exclude hashes/passwords, secrets never logged.
- [x] Make sure `Secure` cookie policy works correctly behind HTTPS/reverse proxy: verified HTTPS login sets
      `waypoint-web.auth` with `Path=/; Secure; SameSite=Strict; HttpOnly`; HTTP loopback keeps Secure off.
- [x] Maybe add rate limiting middleware for login endpoint and global circuit limits: login throttle covers credential
      attempts; circuit limits remain optional.

### Phase B вЂ” Tests and CI

- [x] Add `tests/Waypoint.Web.Tests` (xUnit) covering: `AdminUserStore` add/verify/remove/overwrite/validation;
      `LoginThrottle` 5 failures lock/expiry/window/key independence/success clear; `PendingConfirmations` binding,
      single use, expiry, null target; `AuditLog` JSONL fields; `WebOptions` parsing/validation; local certificate
      generation/reuse/fingerprint; `CheckoutLock` exclusion; empty-folder status, web settings store, first-run setup,
      release extraction Unix modes; LocalExile config editing, gateway-list encoding, host/port validation, Patch relay
      forwarding/stop and player-pack contents. 35 tests pass.
- [x] Add integration tests for login form/hub authorization/lockout/CSRF/header middleware. `WebHost.Build`
      was extracted so tests start the real middleware/endpoints on a loopback ephemeral port: anonymous redirects,
      security headers, missing antiforgery -> 400, wrong and correct login, cookie flags, protected download,
      cross-origin `/_blazor` -> 403 and same-origin -> 200, logout confirmation page and POST, first-run `/Setup`
      creates the first administrator with the console code once, anonymous player-pack/upload downloads redirect. 35 tests pass.
- [x] `WebRuntime` operation serialization/cancellation tests: the operation gate rejects a concurrent switch with
  `Another operation is running.`, a running switch blocks a second operation through the checkout lock and clears
  `IsBusy`/`BusyWith`/`CanCancel` afterwards, `CancelCurrent` cancels a switch in its adapter stage and leaves the
  branch unchanged while auditing `versions:switch` cancelled, and an externally held `CheckoutLock` rejects a switch
  before it enters the gate or changes git state.
- [x] Move/adapt the Edge CDP browser smoke test into `tests/web-e2e.mjs` (env password, no secret in repo).
- [x] Add `Waypoint.Web` and `Waypoint.Web.Tests` to `Waypoint.slnx` and `Waypoint.Linux.slnx`; `dotnet build` and
      `dotnet test Waypoint.slnx` pass on Windows (923 existing + 35 Web tests, 2 existing skips); `Waypoint.Linux.slnx` builds.
- [x] Check `dotnet publish -c Release -r win-x64 --self-contained false` and `-r linux-x64`: both succeed and carry
      app.css and blazor.server.js under `wwwroot`. The published Windows exe served Login/CSS/Blazor JS and allowed
      login on a temp data folder. The Linux publish was later executed on the lab host (HTTPS panel, browser E2E, release
      install, server-only start/stop).
- [x] CI coverage: the existing Windows and Linux workflows build both solutions and run the Web tests through
  `Waypoint.slnx` / `Waypoint.Linux.slnx`; the Windows job also runs `missing-translations.py` and
  `check-razor-translations.py`. (A dedicated fork-branch CI trigger is still only configured for `main`/PRs.)
- [x] Run existing desktop checks after shared changes (`CheckoutLock` in `Launcher.Core`, `Shared`): `dotnet build
      Waypoint.slnx`, `dotnet test Waypoint.slnx` (923 existing + 35 Web, 2 existing skips), `dotnet build
      Waypoint.Linux.slnx`, `Launcher.Checks` (331 checks) all pass. Adapter PowerShell suite was not rerun because
      no adapter script changed.

### Phase C вЂ” Functional completeness / write tests

- [x] Verified writes on a disposable `git archive HEAD` copy of LocalExile (no real checkout changes): Modules ->
      Core game rules -> `aiTimingMode` changed `base` -> `budgeted` -> Save `SaveContentSettings` wrote
      `data/modules/Game.json`; Leagues -> Standard -> untoggled one module -> Save `SaveLeagueModules` wrote
      `data/league-modules.json` (`remove: ["Core/Content/Abyss"]`). UI showed success messages; adapter auto-backups
      as usual.
- [x] Verified mods on the disposable copy with a temporary script mod fixture (`webtest` with `settings.json`):
      Mods -> Web Test Mod -> enabled bool + count 7 -> Save wrote `data/mods/webtest.json`
      (`{"countTest":7,"enabledTest":true}`); Disable/Enable wrote `Mods/Binaries/mod-state.txt` (`webtest off` / `webtest on`).
- [x] Verified Backups on the disposable copy with dummy SQLite `characters.db` + `auth.db`: Back up now created a backup
      under the web data `backups/<key>/` folder (including `backup.json` and DB files), selected backup showed metadata,
      DeleteвЂ¦ -> confirmation -> Delete backup removed the folder; Restore mod choices restored
      `Mods/Binaries/mod-state.txt` to `webtest on`; Restore saves restored `characters.db` to its backed-up content.
      No browser exceptions.
- [x] Found and fixed missing native helper hook: `Waypoint.Web` now calls `SqliteHelperCli.TryRun(args)` before CLI/UI
      startup, so adapter SQLite backups/account helper commands (`--waypoint-helper save-backup`, etc.) work.
- [x] Verified Accounts end-to-end on the disposable copy (real schema generated by `GameServer.Host`): Create account
      via the Web DevHost path (temporary host stopped afterwards, port 7000 free, account listed and writable);
      Rename; Set password; Delete with exact-name confirmation removed the account and `Accounts (0)` remained.
      Success messages persist after reload. Requires no prepared game client.
- [ ] Verify mod build/reload against a live Gateway (needs a running Gateway/game client).
- [x] Adapter staging files are created under `SettingsStore.DataDirectory/mod-downloads/<guid>` and cleaned up;
      no write-path issues remained after the helper fix.
- [x] Add Create League UI (`GameSystems.PlanCreate` + `CreateLeague`). Verified in the disposable copy: "New leagueвЂ¦"
      в†’ template, name, description, module checkboxes в†’ Create league created `Leagues/WebTestLeague/` with
      `.waypoint-league.json`, `league.json`, `modules.json`, `Source`; UI showed "League created. It becomes available
      after the next server start."; no browser exceptions.
- [x] Release-install control code fixed: `LocalExile.exe run --no-client --no-update-check --json` stays alive, so
      start now runs it as a tracked background process, waits for the `ready` JSON event (streams output), and Stop all
      calls `LocalExile stop` and waits up to 15 s for the launcher to exit; Start/restart stops a running launcher first.
      Later verified live on the Linux lab release install and the Windows server-only fixture.
- [x] SettingsForm: "Show advanced settings" toggle; `When` conditions evaluated against current inputs before
      showing a setting; shared read/validation path used by save. Re-verified module/league save after the change,
      mod settings save on fixture mod.
- [x] Structured editors for composite settings (`StructuredSetting.razor`): range min/max inputs, recursive groups
      with nested labels/`When` visibility, lists with add/edit/remove typed items, and maps with key/value rows
      (fixed-option selects or free keys, duplicate/empty key protection). Primitive nested fields use the shared
      validation rules; inline errors block Save; fallback JSON remains for option-less `choices`. Browser E2E with
      temporary composite declarations on the Game module verified rendering without complex textareas, invalid range
      blocking save, add/edit/remove list and map rows, nested group edits, saved `data/modules/Game.json` values and
      restored the fixture afterwards.
- [ ] Check source checkout `live.ps1` start/stop/restart behavior on a real prepared setup (the disposable
      `LocalExile-copy` has no client/keys and the lab repo is a release, so source-server startup cannot complete);
      port handling/confirmations are covered by code/tests.
- [x] Cross-platform verification: Windows and Linux solutions build warning-free and run their tests; the published
      Linux `Waypoint.Web` binary, release install and server-only start/stop were executed on the lab host.
- [ ] Optional: add `--no-client`/server start behavior test fixture once a prepared checkout is available.
- [x] Cross-process checkout lock: `Launcher.Core.CheckoutLock` (hashed temp lock file, FileShare.None) acquired by
      desktop `Shared.RunLiveAsync`/`RunExclusiveAsync` and by `WebRuntime.OperateAsync`/`RunLiveAsync`; read-only
      inspection stays lock-free. Added `CheckoutLockTests` (35 Web tests pass after installer/first-run/connect/server-only additions).
- [x] Browser provisioning from an empty folder (`--repo` new/empty): verified on Windows with fresh temp repo/data:
      first-run `/Setup` with console code -> created admin -> signed in; `/install` listed GitHub releases
      (`v0.10.0-beta`), installed the win-x64 release zip (SHA-256 checked) into the empty folder, status showed
      `release 0.10.0-beta`, supported builds `3.29.3c, 3.29.3d` and `release.json` present; no browser exceptions.
- [x] `/install` validation and client flow: password mismatch, missing client folder, unsupported client layout and
      bounded server client search (`ClientLocator.Find`) verified through the browser; Steam download prepared
      DepotDownloader (fetched, SHA-256 checked), showed the QR code (442 SVG modules) and Stop cancelled it with the
      process ended; `web-settings.json` stays absent until a sign-in completes. Actual Steam account sign-in/fetch not
      performed here (no Steam account/approval in this environment).
- [x] `/install` release setup error path verified through the browser with a fake standalone client folder: the run
      invoked `LocalExile.exe setup --json`, streamed `checking the client ...`, showed LocalExile's build error, kept
      audit `release:setup failed` with actor `admin`, and logged no passwords. Real full setup needs a real 3.29.3c/d
      client (~70 GB), not available here.
- [x] `/install` remove game client with server-side confirmation: removed a fake `Client/` folder, kept the message
      and restored the download/choose-client UI.
- [x] Linux release zip inspected: Unix external attributes present (`LocalExile` and `app/GameServer.Gateway` 0755,
      `release.json` 0644); extraction now applies safe rwx bits (`LocalExileReleases.UnixModeFor`/`SetUnixFileMode`)
      on non-Windows and falls back to making the launcher executable when a zip has no Unix modes. Required for Linux
      release installs to run `LocalExile`/`builds`/`setup` and servers.
- [x] Players & network (`/connect`) verified through the browser on the temp release install with a fake standalone client:
      saved remote on with `localexile.lan` + `10.10.0.50`, ports 21493/16112/13995/relay 13996; Config keys updated while
      comments stayed; hosts snippet shown; relay listened on `0.0.0.0:13996 -> 127.0.0.1:13995`; player pack downloaded
      (zip entries `Game.patched.exe`, BOM/CRLF `gateway_list.txt`, `README.txt` with launch + hosts + standalone steps,
      no `Bundles2` for standalone); temp zip removed after download; turning remote off restored loopback binds and
      stopped the relay. Unit tests cover UTF-16 gateway list, config update, relay byte forwarding/stop and Steam/Standalone
      pack contents.
- [x] Server-only mode without Client on the server (`/install` card + `/install/upload`): import prepared
      `game-files.zip`, login keys or `Game.exe` (release Auth tool generates keys and a Steam-layout patched exe),
      optional Steam `Game.patched.exe`; writes `data/client-constants.json` with zero GGPK root hash (HNC mask from file
      or release SQL), enables marker `data/server-only/mode.json`. Verified on a release copy with `Client/` removed:
      Enable API/UI -> Start servers started `app/GameServer.Patch`, `Gateway`, `Auth` directly (Patch 0 s, Gateway 15вЂ“25 s
      building client.db from 337 MB SQL, Auth 0 s); services showed Ready in Inspect without client, Inspect requirements
      listed missing client (ignored by server-only mode), Stop all with confirmation closed all three ports. Fake data
      used (dummy `game-files.zip`, fake login keys and fake patched exe); real `Auth keygen/patch` with a real client exe
      not run here.
- [x] Dark theme: `wwwroot/css/theme.css` tokens (light defaults, `data-theme="dark"` and `prefers-color-scheme: dark`
      overrides), `wwwroot/css/app.css` rewritten on variables, standalone Login/Setup/Logout/ServerOnlyUpload pages use the
      same tokens, `wwwroot/js/theme.js` applies the saved choice (`localStorage` `waypoint-theme`, default Auto) and the
      sidebar `#theme-toggle` button cycles Auto → Dark → Light using delegated clicks + label refresh (survives Blazor
      hydration). Verified from Edge on the Linux panel: Login page dark/light under emulated media, overview card/body
      colors dark, toggle Dark/Light/Auto persisted across reload, no exceptions.
- [x] Linux runtime prerequisite: the adapter needs PowerShell 7 (`pwsh`); Ubuntu VM had none, which surfaced as
      "An error occurred trying to start process 'pwsh'". Installed PowerShell 7.7.1 into
      `/home/vl/waypoint-web-lab/pwsh` (own folder), launched the panel through `run-panel.sh` with that folder on PATH;
      Overview now shows the snapshot and Patch/Gateway/Auth Ready. Code now detects missing pwsh and returns a clear
      message with install hints instead of a raw process error for adapter operations (server-only Start/Stop still works).
- [x] Tools & dependencies page (`/tools`) verified on the Linux lab (Ubuntu 22.04 x64) with the panel started with no
      `pwsh`/`node` on PATH and an empty `<data>/tools`: Overview showed the friendly missing-PowerShell message and
      Tools link; **Install all missing tools** downloaded and installed PowerShell 7.7.1 (77 MB, SHA-256 checked) and
      Node.js v24.24.0 (SHA-256 checked) into `/home/vl/waypoint-web-lab/data/tools/{pwsh,node}`, table changed to
      ready, Overview Refresh worked with Patch/Gateway/Auth Ready; after restarting the panel the same way (no
      PATH additions) both tools were still ready and Overview worked. Fixed two installer bugs found in the test:
      the PowerShell download reused the 30 s API client (now 15-minute tool client), and the Linux PowerShell tarball
      has no top-level folder (only Node's tarball is extracted with `--strip-components=1`). Added 3 `ToolDownloads`
      unit tests (Web tests now 38). Python 3.10.12 and Git 2.34.1 were already system-installed and shown as ready.
- [x] Mod catalog in the web UI: `/mods` now lists the official LocalExile-Mods catalog with Install buttons (the newest
      release is downloaded with SHA-256 verification, the official publisher is checked, and the adapter's InstallMod
      installs it into `Mods/Binaries/<id>/`), shows installed/update/compatibility state, and adds Uninstall… with a
      server-side confirmation token. Russian/Chinese labels added; `missing-translations.py` passes. Verified in Edge on
      the Linux lab: catalog showed 30 official mods, installed `zoom` 1.2.3 through the browser, Gateway logged `loaded zoom
      1.2.3` live, then uninstalled it through the confirmation dialog (`Мод Масштаб камеры удалён.`), Gateway logged
      `unloaded zoom`, `Mods/Binaries/` clean again. Audit records `mod:install` and `UninstallMod`. Follow-up layout:
      mod offers use fixed right-hand action column (`.mod-offer`/`.mod-offer-text`/`.mod-offer-action`) so long
      descriptions like Death Recap wrap in the text column and the Install button stays at the right; verified in Edge
      (`buttonTop=7`, button left after text right). Installed mod list/detail now show the raw manifest `Title` and
      `Description` (same English names as the catalog, e.g. `Zoom`, `Death Recap`) instead of translated desktop names.
- [x] Server-only Overview checks: Python showed `missing` in Setup checks while Tools & dependencies showed Python 3
      ready. `LinuxBridge.ps1` aliases `python` to `python3`; `Test-Python` read the alias and skipped it instead of the
      application. It now uses `Get-Command -CommandType Application`, so `Inspect` reports Python True on the Linux lab.
      The Overview also replaces the client-oriented Setup checks with a **Server-only mode checks** table (game data,
      login keys, patched executable, client constants, app tools) when server-only mode is enabled, so irrelevant
      client/live.ps1 checks no longer show as missing. Verified: direct Inspect reports Python True and Edge Overview
      shows the server-only checks card in Russian.
- [x] Full client pack for players: `/connect` now also offers **Download full client pack (.zip)**
      (`/connect/client-pack.zip`, authenticated, built per download and deleted afterwards). It adds LECE
      (downloaded once from the official GitHub release with SHA-256 verification into `<data>/data/lece-cache`) and
      the client halves of enabled installed mods that declare `nativeClient`. Mods are deployed through
      `WaypointModInstaller` into a temporary synthetic root (`DeployServerFiles=false`, loose overlays normalized to
      UTF-16LE BOM CRLF, client assembly + manifest, `PackClientBundle=false`), so the pack matches desktop Waypoint's
      client layout; server-only mods and disabled mods are excluded, and skipped mods are listed in the README. The
      zip also carries `Install-ClientAddons.cmd`/`.ps1` (verifies the target client layout, replaces only packed mod
      folders, clears `.merged-cache`, copies LECE/Game.patched.exe/gateway lists/`Play-LocalExile.cmd`) and
      `Play-LocalExile.cmd` (sets both `LECE_*` and `NATIVEMODS_*` paths and `--patching-server`). LECE auto-rebuilds
      `.merged-cache` at client startup. The installer also supports extracting the zip directly into the client copy:
      when the target folder already has the layout marker, it installs in place (prompt skipped, LECE copied out of
      `lece\`, `.merged-cache` cleared) instead of rejecting the pack folder. Verified on the Linux lab with the real installed mods: the pack included
      `deathrecap` 1.2.3 and `mercenaries326` 1.2.5 client halves (82.2 MB, 238 entries), `mercenaries326` `.ui` was
      UTF-16LE BOM, raw-access flag shown in README, LECE 1.9.0 files present; `Install-ClientAddons.ps1` ran in Windows
      PowerShell against a fake Steam client folder (copied exe/LECE/mods/Play cmd, removed stale packed mod files and
      `.merged-cache`, kept an unrelated mod, rejected a wrong-layout folder); Edge UI check in Russian showed the
      section/button and link without exceptions; audit recorded `players:client-pack ok`. Web tests now 39.
- [x] Mods browser parity with desktop Waypoint: `/mods` now loads both the official `LocalExile/LocalExile-Mods`
      catalogue and the community `LocalExile/Archives` catalogue (`CommunityCatalogue.FetchAsync`), returning each
      source's error separately so one failed source does not hide the other. `WebModOffer` carries source/repository,
      downloads, LECE/required-LECE flags, project flag and update-available state. UI adds a source selector
      (All/Official/Community; All hides community rows whose ID the official catalogue lists), token search by
      name/ID/author/description/LECE, sort by name/downloads/author, accurate counts, source/LECE/download badges and
      update badges, plus a search box for installed mods. `WebModQuery` implements the pure filtering/sorting/installed
      search and has unit tests. Community installs ask for a server-side one-time confirmation token, re-read the
      community feed live, verify the release SHA-256 via `ModRepository.DownloadReleaseAsync`, and reject packages that
      do not match their listing (`HasNativeClientManifest` and `HasDisallowedCommunityClientPayload`, including only
      safe LECE payloads and no raw access). Audit detail records `community:<repository>` versus `official:...`.
      Verified in Edge on the Linux lab: catalog showed `All mods (78)`, `Official (25)`, `Community (55)`; badges both
      sources; search `backpack` found only `Extra Backpack`, `harvest` found `Classic Harvest Crafts` and
      `Heart of the Grove`, nonsense showed the localized empty message; Community filter showed 55 rows; downloads
      sort reordered rows and displayed `Загрузок: N`; installed search `death` narrowed six mods to `Death Recap`;
      community confirmation warned about `amx2142/fullstackdrops`, installed `Full Stack Drops 1.2.1`, audit logged
      `fullstackdrops 1.2.1 (community:amx2142/fullstackdrops)`, then UI uninstall restored the original six mods; no
      browser exceptions. Web tests now 44. `missing-translations.py` passes; ru/zh-CN translations added.
- [x] Incompatible mod override (desktop Waypoint parity): `WebModOffer` now carries the mod's declared
      `ClientVersions`; `Runtime.ServerVersion` exposes the installed LocalExile release. Incompatible catalog rows show
      the warning badge plus **Install anyway** (`Установить всё равно`). Clicking it opens a server-side one-time
      confirmation naming the mod's declared versions and the server's version, warning that it may fail to load or
      cause server errors; the backend still refuses incompatible mods unless `allowIncompatible` is passed, and the
      audit detail records `incompatible override` (e.g.
      `quest-gems-all-classes 1.1.0 (community:wuxiangjinxing/PersonalModsForLocalExile, incompatible override)`).
      Verified in Edge on the Linux lab: `Quest Gems: All Classes` 1.1.0 (declared `0.9.1-beta`, server
      `0.10.0-beta`) showed the warning, cancel did not install it, confirming installed it, audit logged the override,
      then UI uninstall restored the original six mods; no browser exceptions. ru/zh-CN translations added;
      `missing-translations.py` passes. Desktop Tools reviewed for future web work: map viewer (source checkout with
      extracted map data), item/unique crafters (Gateway `crafter`/`unique` + Waypoint Tools mod), Path of Building
      importer (`data/client.db`), lab layout (Gateway `labyrinth`), loot filter editor (local game filter folder),
      Console commands (client control bridge / release copies commands) are desktop-only for now and need larger
      interactive pages or the local Windows client/data; see `docs/web.md` limits.
- [x] Tools and performance parity: added three pages to the sidebar.
      **Performance** (`/performance`) polls `WebRuntime.SamplePerformanceAsync` every second for the PIDs in the
      inspected `RuntimeSnapshot.Services`, shows CPU %, working set MB, threads, uptime and ports in a table, and draws
      CPU and memory SVG line charts for the selected service with 1/5/15-minute windows (CPU is the share between
      consecutive samples). **Console commands** (`/commands`) runs the built Gateway's `commands` listing mode after
      checking `CommandUsages` in its assembly and launcher hooks, caches the list until the Gateway build changes,
      searches by name/usage/args and copies a command with a small `clipboard.js` helper (navigator.clipboard with a
      textarea fallback). **Lab layout** (`/lab`) runs the `labyrinth <date>` listing mode after checking
      `LabyrinthDay.Listing`, parses `WebLabDay`, and draws rooms/links as SVG with shortest-way and Izaro highlighting,
      date controls (UTC today, previous/next, load), tier selector, fight mechanics, feature notes and a room table.
      `GatewayToolsTests` cover command parsing, Labyrinth numbering/shortest path/features/mechanics. Verified in Edge
      on the Linux lab: Console commands showed 150 commands (first load took ~34 s on the VM), search `lab` showed 5
      matching commands; Lab showed today's 10-room layout, `2026-12-27` seed `20814` with 10 rooms, tier 4 switched to
      16 rooms/labels, invalid date showed the localized validation message; Performance with servers started from
      the panel showed Patch/Gateway/Auth running with PIDs, CPU %, memory (e.g. Gateway 708 MB), threads, uptime and
      two SVG charts with 4 points, then stopping them restored the original stopped state; no browser exceptions.
      Web tests now 47. `missing-translations.py` passes; ru/zh-CN translations added (several existing desktop
      translations were also aligned in wording).
- [x] Path of Building importer (desktop parity): `/pob` sidebar page wraps `Launcher.Core/Pob` (`PobBuildImporter`,
      `PobSaveApplier`, `PobUrlFetcher`). `WebRuntime.PobStatusAsync` checks `data/client.db`/`data/world.db` and lists
      save accounts/leagues; `PreviewPobAsync` converts a share code, XML/text file up to 2 MB or supported HTTPS
      sharing URL offline and returns the preview without touching saves; `ImportPobAsync` re-validates, requires the
      game and all servers stopped (checked before and after backup), makes a save backup (adapter Backup with direct
      SQLite fallback), creates or overwrites the target character and audits `pob:import`. The page shows preview
      metadata, warnings/errors and item/gem tables, strict 3.29 tree mode, new/existing character targets, league
      selection and a server-side one-time confirmation bound to the target and SHA-256 of the previewed input; the
      imported source and strict flag are pinned to the previewed build. Verified in Edge on the Linux lab (Russian UI):
      nav link `Импорт из Path of Building`; invalid input and a strict `3_30` build showed errors without a target
      card; a 3_29 Witch level 90 XML previewed with zero items/passives and suggested `Witch`; cancel kept the preview;
      confirming created `test1/PobWebTest` on Standard, showed the success alert and audit `pob:import ok detail
      test1/PobWebTest as new level 90 Witch, 0 items, 0 gems`, and added a backup. Restored that backup via Backups
      (`PobWebTest` gone, `YoloName` kept) and deleted both test backups; servers left stopped; no browser exceptions.
      Web tests 47 (added anonymous `/pob` redirect check). `missing-translations.py` passes; 52 ru/zh-CN translations
      added; docs updated.
- [x] Item & unique crafter (desktop parity core): `/crafter` sidebar page with two tabs. `WebRuntime` checks the
      Gateway assembly for `ItemCrafter`, runs `GameServer.Gateway crafter` through the isolated listing-mode runner and
      caches the parsed catalog per Gateway build; the parser/models (`CrafterCatalog`, `ModText`, `UniqueCrafting`,
      `CraftedItem.Spec`) are shared in `src/Waypoint.Web/Crafting` and covered by unit tests (catalog parse, second
      message formatting, volatile range/roll, `item_give` spec contract and validation). The page shows catalog counts
      (1475 uniques, 1692 bases on the lab release), search/class filters, Waypoint Tools installed/loaded status and a
      link to Mods. **Unique items** supports rolling pools, Vaal corruption implicits, Volatile Vaal Orb, Foulborn
      replacements (max two, give requires one), value editing, live preview and `/item_give` copy with the 175-character
      chat warning. **Rare / magic items** supports base search/class, rarity, item level, quality/type, sockets with
      validation and colored sockets, states/influences, rare-name picks/random, modifier kinds (prefix/suffix/crafted/
      influence/enchant/corruption/eldritch/sources/any), search, best-tier and level filters, tier switching, cluster
      jewel sockets/themes, value editing, affix/family warnings, preview and command copy. Giving validates the spec
      (white-listed fields, bounds), requires a server-side one-time confirmation bound to the spec SHA-256, uses
      `WaypointToolsMod.GiveItemAsync`, refuses when Waypoint Tools is not installed/loaded, and audits `item:give`.
      Verified in Edge on the Linux lab (Russian UI): catalog loaded; unique Abberath's Hooves rolled with 7 mods,
      volatile mode marked it corrupted and rolled values, Vaal corruption added/replaced/removed an implicit, stat edit
      updated preview, copy showed the chat-length warning; cancel kept the confirmation, confirm failed with the
      Waypoint Tools missing message and audited `item:give failed`; Vaal Regalia item tab validated sockets (`X` error,
      `R-R G` showed 6 sockets/4 links), best-tier prefix search added a life prefix, stat edit 174→77 updated preview,
      clear removed it, copy succeeded. With a temporary fake Waypoint Tools responder (file protocol) the status became
      `Waypoint Tools ready`, Mageblood confirmed and gave successfully, the request JSON matched the catalog item, and
      the audit recorded `item:give ok detail Mageblood (86, Belts)`; fake files/process removed afterwards. Servers left
      stopped; no browser exceptions. Web tests 51. `missing-translations.py` and the Razor-string check pass; 72
      ru/zh-CN translations added; docs updated.
- [x] Crafter saved items, clipboard import and localized catalog display: saved items persist per tab in
      `<data>/data/crafted-items.json` and `unique-crafted-items.json` (`WebRuntime.CraftedItemsAsync`,
      `SaveCraftedItemAsync`, `DeleteCraftedItemAsync`; atomic writes, 500-item cap, spec validation, audit `item:save`
      and `item:delete`). Both tabs have a label field, Save item/New item buttons and a saved-items list that reopens an
      item into its editor; deleting asks for a server-side one-time confirmation. The item tab's **Import item** panel
      wraps the desktop `ItemImport` parser (`ItemImport.Read`), with clipboard read (`waypointReadClipboard` JS helper)
      and manual paste, a line-by-line status preview and Add to crafter. The bundled `crafter.zh-CN.jsonl` is embedded
      as `WithCulture=false` and `CrafterLanguage` is used for class/base/mod/word names, mod lines, theme lines and stat
      labels. Added unit tests for PoB-format item import (matched mod ids/values, unmatched line), language overrides
      and bundled zh-CN availability; Web tests 53. Verified in Edge on the Linux lab (Russian UI): saved Mageblood with
      label `Мой Mageblood`, opened Abberath's Hooves, reopened the saved Mageblood with its label, cancelled then
      confirmed saved-item deletion (`Сохранённый предмет удалён.`); bad import text showed the localized unique-item
      error and one unmatched line; pasted `Rarity: MAGIC / Iron Ring / +130 to maximum Life` from the clipboard,
      previewed `Fecund · IncreasedLife9` and `Iron Ring: свойств: 1, все строки найдены.`, added it (preview
      `Fecund Iron Ring ... +130 to maximum Life`), saved `Импорт Iron Ring`, reloaded `/crafter` and saw it persisted,
      then deleted it. Switched the panel to zh-CN and confirmed `/crafter` showed Chinese class/base/item level and stat
      labels (`重革腰带`, `腰带`, `力量 +(25-35)`), then switched back to ru. Audit contained `item:save`/`item:delete`
      ok entries; no browser exceptions; servers stopped. `missing-translations.py` and the Razor-string check pass; 20
      ru/zh-CN translations added; docs updated.
- [x] Custom item catalog translation import on `/crafter`: `WebRuntime.ImportCrafterTranslationsAsync` streams an
      uploaded `.jsonl` into a temporary file in `<data>/data/localization` with a 64 MB limit, validates it with
      `CrafterLanguage.ImportFile` for the current panel language and stores `crafter.<tag>.jsonl` atomically;
      `RemoveCrafterTranslationsAsync` deletes it, and both audit `crafter:translations-import` /
      `crafter:translations-reset`. The page shows an **Item catalog translations** card with a file picker, current
      language and *Custom translations loaded* badge, and reloads `_display` after import/reset; base names in the selector
      and editor title now also go through `BaseName`. Added a unit test for translation-file validation, override and
      bad/empty rejection (Web tests 54). Verified in Edge on the Linux lab (Russian UI): custom class/base/mod names
      appeared (`Тест-Кольца`, `Тест-Железное кольцо`), the imported file persisted across the panel deploy and showed the
      badge, an invalid catalog upload kept the previous file and showed the localized error, and **Удалить
      пользовательские переводы** removed the file, cleared the badge and restored `Iron Ring` / `Rings`; audit entries
      were `ru: 4 entries`, failed invalid file and `reset ok detail ru`; localization folder left empty; no browser
      exceptions; servers stopped. `missing-translations.py` and the Razor-string check pass; 10 ru/zh-CN translations
      added; docs updated.
- [x] Sidebar tools sub-tabs and Lab map feature markers: moved Console commands, Lab layout, Item & unique crafter and
      Path of Building importer out of the top-level sidebar into a shared `ToolsTabs` sub-tab bar under **Tools**;
      **Tools & dependencies** is the first sub-tab. `MainLayout` keeps Tools highlighted for `/tools`, `/commands`,
      `/lab`, `/crafter` and `/pob`; each tool page renders `<ToolsTabs />` below its title. On `/lab`, the SVG map now
      draws a row of letter badges above every room for its secrets and Izaro: Argus (`A`, red), Darkshrine (`S`,
      green), gauntlets/puzzles (blue), keys/caches/doors/reliquary (gold/gray), secret passage, plus `!` for Izaro,
      each with a localized hover title, and the legend lists every feature glyph and label. Map Y was shifted to leave
      room for markers; the room table and Notes keep their text. Added `Argus` feature-mapping assertion in
      `GatewayToolsTests`. Verified in Edge on the Linux lab (Russian UI): sidebar had 11 links (no `/commands`, `/lab`,
      `/crafter`, `/pob`; one `/tools`), `/tools` showed 5 sub-tabs with **Инструменты и зависимости** active and
      **Инструменты** highlighted; `/lab` kept the sidebar Tools highlight and **Схема Лабиринта** active; fixed date
      2026-12-27 tier 1 showed 3 green `S` Darkshrine markers and legend `A Аргус` / `S Тёмная святыня`; tier 3 showed
      13 rooms with 1 red `A` Argus marker (`Аргус`, visible bounding box) and 2 green Darkshrine markers; hover titles
      and room table contained `Аргус` and `Тёмная святыня`; no browser exceptions. Web tests 54; build warning-free;
      `missing-translations.py` and all Razor-string checks pass (no new strings needed); docs updated.
- [x] Performance monitoring quality upgrade: `/performance` now shows four summary cards (running services / snapshot
      count, total CPU, total memory, last sample time), proportional CPU/memory bars in the service table (CPU bar red
      at 80%+), 30-minute and 1-hour windows, and rebuilt CPU/memory charts with labelled 4-step grids (CPU fixed
      0–100%; memory on a nice auto-scaled axis), filled areas, average/peak/sample-count stats, start/now x-axis labels
      and a selected-service detail strip. Added `PerformanceMetrics` (pure chart polyline/area math, nice memory axis,
      memory/uptime formatting) with `PerformanceMetricsTests` covering scaling, clamping, axis steps and formatting
      (also fixing day+hour uptime formatting); Web tests 61. Verified in Edge on the Linux lab (Russian UI): stopped
      state showed `0 / 4` running, `0 MB`, no charts, five window options and the history note; started servers from
      Overview (hydration wait added), then `/performance` showed 3 running services (Patch 60 MB, Gateway 708 MB,
      Auth 66 MB), memory bars, 2 charts with 5-point lines/areas, 16 grid lines, CPU axis `100%…0%`, memory axis
      `80 MB…0 MB`, stats `сред. … · пик … · замеров: 5`, and the selected-service strip; switching window to `1 ч` and
      clicking Gateway moved the selection, headings (`CPU: 0.0%`, `Память: 708 MB`) and detail strip; no browser
      exceptions. Servers were left running as they had been before the check. Build warning-free; `missing-translations.py`
      and Razor-string checks pass; 17 ru/zh-CN translations added; docs updated.
- [x] Server timings under Monitoring: sidebar **Performance** became **Monitoring** with sub-tabs **Performance**
      (`/performance`) and **Server timings** (`/timings`), keeping one sidebar entry. Ported the desktop operation-timing
      model (`OperationTimings`, tags/quantiles parsing, rolling window, per-operation series) and added
      `GatewayTimingsSession`, which attaches a `Microsoft.Diagnostics.NETCore.Client` EventPipe session to the running
      Gateway PID from the service snapshot, reads the `System.Diagnostics.Metrics` `LocalExile.Gateway` /
      `localexile.gateway.duration` histogram (`HistogramValuePublished`/error events) and feeds the model; the runtime
      restarts the session when the Gateway PID changes and disposes it with the panel. `WebRuntime.ServerTimingsAsync`
      returns the busiest-first operation rows plus normalized p95/server-time series for the five busiest operations for
      the selected window (30 s/1 min/5 min/15 min/30 min/1 h) and kind filter; the page renders two grid/legend charts
      and the operations table with calls/s, average, p95, p99 and ms/s, plus state/empty/error messages. Added
      `WebTimingsChartBuilder` with pure path/label/legend building; `ServerTimingsTests` cover tag/quantile parsing,
      window aggregation/rate/percentile ordering/series gaps and chart paths/labels (Web tests 64). Verified in Edge on
      the Linux lab (Russian UI): sidebar shows **Мониторинг** active on `/timings`, sub-tabs **Производительность** /
      **Тайминги сервера** with the latter active; the page attached to the running Gateway (`Gateway, PID 110521`) and
      stated that no Gateway operations were recorded yet in this window (idle server with no client connections), no
      browser exceptions; servers left running as they were before the check. Build warning-free;
      `missing-translations.py` and Razor-string checks pass; 5 ru/zh-CN translations added; docs updated.
- [x] Lab layout drawn like the desktop app: replaced the temporary letter badges with Material Design SVG icon
      paths from the desktop icon set (`LabIcons`: ShieldSword Argus, Candle Darkshrine, RunFast/Cart/Puzzle for
      gauntlets/puzzles, KeyVariant, TreasureChest, DoorClosedLock, DiamondStone, Gate, Skull, DoorOpen) placed in a
      row above each room with localized hover titles and a matching icon legend; added desktop `DoorSides()` geometry
      to `WebLabTier` so connections run door-to-door and each room circle gets 13 px door dots at the correct clock
      side (accent on the shortest way, tooltips naming the room and door), section dividers, and the way in from the
      Aspirants' Plaza with an open-door icon. Added a `DoorSides` unit test (Web tests 65). Verified in Edge on the
      Linux lab (Russian UI): tier 1 map `1390×352`, 10 rooms, 26 door dots all within 0.003 px of the 22 px circle
      radius (no bad dots), 16 feature icons with SVG paths (3 Darkshrines, 2 Reliquaries, 3 Izaro skulls), plaza-door
      icon, 12 legend icons, no old letter markers; first room's plaza door at 6 o'clock and last room's Izaro way out
      at 3 o'clock; tier 3 had 13 rooms, 36 dots, 1 Argus shield-sword icon (`Аргус`) and 2 Darkshrine candle icons;
      no browser exceptions. Servers left running as they were before the check. Build warning-free;
      `missing-translations.py` and Razor-string checks pass (all labels already in catalogs); docs updated.
- [x] Full web UI localization: moved all remaining page text (Accounts, Backups, Connect, Index, Install, Leagues, Logs,
      Mods, Modules, Tools, SettingsForm, `_Host`, confirmations and status labels) through `L.Text`; added 400+ Russian
      translations to `Strings.ru.resx` (English fallback for the new web-only strings in `Strings.zh-CN.resx` until
      translated). Verified in Edge in Russian across all pages (`/`, `/install`, `/connect`, `/tools`, `/logs`, `/mods`,
      `/modules`, `/leagues`, `/backups`, `/accounts`, `/install/upload`, `/Logout`): Russian UI present, no `вЂ`/replacement
      character mojibake, no exceptions; panel left in Russian (`Language: "ru"`). `missing-translations.py` passes.
- [x] Localization and mojibake fix: removed all double-encoded UTF-8 (`вЂ¦`, `В·`, `вЂ“`, `вЂ”`) from the web
      Razor pages (Accounts, Leagues, Mods, Modules) and added a sidebar **Language** selector persisted as `Language` in
      `web-settings.json`; `WebRuntime` applies the saved language with `L.Current.SetLanguage`. Moved the sidebar/
      navigation, theme/language controls, App.razor, Login, first-run Setup, Logout, server-only Upload and the affected
      Accounts/Leagues labels through `L.Text`; added 64 Russian and Simplified Chinese translations with
      `tools/add-translations.py` (59 new entries per catalog; `missing-translations.py` passes) and documented how to add
      more in `docs/web.md`. Verified in Edge on the redeployed Linux panel: EN Accounts buttons show `Rename…` etc. with
      no mojibake; switching to RU changes sidebar/Accounts buttons/upload page; switching back to EN restores English;
      unit test covers Language round-trip (Web tests 38).
- [x] Release install progress bar made monotonic: download maps to the first 50% and extraction to the second 50%
      (it previously hit 100% after download and restarted at extraction's low percent, visibly jumping back). Accounts page
      now loads once after the interactive circuit starts (no prerender query followed by a second query and `Loading…`
      flash), shows "Reading accounts from the save database…" while the adapter runs, and no longer prints `Accounts (0)`
      before the list arrives. Verified in Edge on the redeployed Linux panel: account `test1` lists as `Accounts (1)`,
      a temporary account created through the confirm dialog appeared as `Accounts (2)` and was then deleted through the
      UI back to `Accounts (1)`; no browser exceptions.
- [x] Server-only mode enabled UI: the **Add or replace prepared files** card on `/install` now links to `/install/upload`
      (`Open the upload page`) instead of only showing server-path fields; previously the browser-upload link was shown
      only while server-only mode was off. Verified in Edge on the redeployed Linux panel: link present on `/install`,
      upload page renders all four file fields, no exceptions.
- [x] Server-only upload page verified over HTTP: anonymous `/install/upload` -> 302 Login; signed-in multipart upload
      of a zip -> 302 `/install`, `data/game-files.zip` replaced byte-for-byte, temporary upload removed; unit tests cover
      invalid zip/keys rejection, partial import missing list, enable/disable, zero-root constants, Steam server-only pack.
      Web tests now 35.
- [x] Linux host test (`vl@192.168.1.8`, Ubuntu 22.04.5 x86_64, i7-2670QM 4c/8t, 15 GiB RAM, .NET SDK 10.0.114, no
      pwsh/node/umu): deployed the linux-x64 publish to `/home/vl/waypoint-web-lab/web`, data in `.../data`, release in
      `.../repo` (`--listen https://0.0.0.0:8796`). TLS chain verified from Windows with `waypoint-web-root-ca.pem`
      (SAN includes 192.168.1.8). In Edge headless from Windows: `/Setup` with the console code created admin, login, `/install`
      installed `v0.10.0-beta` from GitHub on Linux (Linux launcher/Gateway/Auth executable bits worked), server-only
      import of prepared older `game-files.zip` + `login-keys.json` (incomplete -> dummy `Game.patched.steam.exe` -> enable),
      `/connect` remote settings saved (`192.168.1.8`, relay 12996), relay reachable from Windows, player pack zip
      downloaded; Start servers ran Patch/Gateway/Auth directly without `Client/` (Gateway up in 208 s on first DB build),
      Patch relay returned welcome 0x02 with 32 zero root bytes, login/gateway ports reachable from Windows; Stop all closed
      them. No secrets in logs; login-keys mode 0600, DataProtection key under `<data>/dataprotection` mode 0600. Gateway
      warned the reused older `game-files.zip` lacks 15 newer files; platform binaries/versions in lab only.
- [ ] Verify server-only mode with a real Path of Exile `Game.exe`: release `GameServer.Auth keygen/patch` output,
      real Steam-layout player pack, player login through Patch relay, and Linux direct server startup (sh exec, PATH,
      logs, Stop). (Linux direct startup with prepared data is now verified; real Game.exe/Auth generation is not.)
- [ ] Verify a real remote player end-to-end: another PC with a real 3.29.3c/d client, hosts line, patched exe,
      `--patching-server <player>:<relay>` through the panel relay, gateway list pointed at the server, login and join.
      Also verify LocalExile's Patch welcome/web root behavior with real client data; a mismatch is expected to fail
      safely (no CDN passthrough).
- [ ] Verify Steam sign-in/fetch end-to-end on a real Steam account (QR approval + ~70 GB download) and full
      `LocalExile setup` with a real client (needs a prepared server with the client).
- [x] Verify Linux runtime of the published `Waypoint.Web` binary and release extraction/run under Linux on the lab host.
- [ ] Verify the sample systemd unit (`packaging/web/waypoint-web.service`) on a real Linux host.

### Phase D вЂ” Docs, packaging, localization

- [x] `docs/web.md`: install/run (Windows/Linux), local CA trust steps (`certutil -user -addstore Root ...`), reverse
      proxy/SSH tunnel, systemd unit, Windows Task Scheduler guidance, security notes, limitations, build/test/publish.
- [x] `packaging/web/waypoint-web.service` sample systemd unit.
- [x] Add a repeatable browser smoke script under `tests/web-e2e.mjs` (Edge headless/CDP, env
      `WAYPOINT_WEB_URL`/`WAYPOINT_WEB_USER`/`WAYPOINT_WEB_PASSWORD`, no secrets in repo). Runs login, Blazor Refresh,
      main pages and logout; verified against the local panel.
- [ ] Update `docs/launcher.md` section map when adding Web project and docs/roadmap if upstreaming later.
- [x] Localization: Web pages, runtime messages and confirmations use `L.Text` with English, Russian and Simplified
      Chinese catalogs; both `tools/missing-translations.py` and `tools/check-razor-translations.py` pass and run in CI.
- [ ] README/docs links; no secrets/logs/binaries in git.

### Phase E вЂ” LAN HTTPS verification

- [x] Generated local CA/server certificate verified with Python OpenSSL (`ssl.create_default_context(cafile=.../waypoint-web-root-ca.pem)`):
      GET `https://127.0.0.1:<port>/Login` returned 200 with full chain verification after adding Authority Key Identifier
      to the leaf certificate. DER `.crt` remains for Windows `certutil`, PEM for OpenSSL/Python.
- [ ] Start with `--listen https://0.0.0.0:8787`, open from Windows browser on another machine:
      copy `pki/waypoint-web-root-ca.crt`, import to Trusted Root, verify no warning and login works.
- [ ] Check Windows Firewall/Linux firewall and document; verify SSH tunnel alternative
      (`ssh -N -L 8787:127.0.0.1:8787 user@linux`).
- [x] Regenerate leaf cert when local names/IPs change: leaf SAN names are fingerprinted in
      `pki/waypoint-web-server.names`; a changed set regenerates only the leaf signed by the stored CA (verified by
      regenerating an older leaf and rebuilding the chain with the same trusted root CA). Clients trusting the CA do
      not re-import it.

### Later / optional

- [x] Custom mod repositories, mod-zip/folder upload, true in-place mod updates, mod commands/changelog/versions UI,
      source-checkout Versions management with guarded switching/build/reload, and shared Logs/Bug reports/Settings.
- [x] Multi-user roles and TOTP 2FA: `/users` (Admin only) adds/removes local users and changes Admin/Viewer roles
  with self/last-admin protection, session invalidation on role change and `users:*` audit entries; `/security` lets
  any signed-in user enable/disable RFC 6238 TOTP (secret key, otpauth link, 8 hashed one-time recovery codes, replay
  protection, password-confirmed disable); login adds a data-protected 5-minute second-factor challenge, shares the
  per-IP throttle and issues role claims. Viewer accounts see monitoring, read-only Tools and Security only; control
  pages/endpoints enforce Admin server-side and render an access-denied page. Unit tests cover RFC vectors, base32,
  roles/last-admin guard, TOTP replay/recovery/disable, two-factor login and viewer restrictions; local browser E2E
  verifies `/users` add/role change, viewer nav/access-denied/security and TOTP setup/wrong-code/valid login.
- [x] Backup download and upload: `/backups/download/{id}` streams a zip (`backup.json` + save DBs) with temporary
  cleanup and `backups:download` audit; `/backups/upload` validates a confirmed archive (root-only whitelist, size caps,
  SQLite integrity, metadata rewrite for the target installation), atomically adds it under a new backup ID without
  touching current saves, audits `backups:upload`, and redirects back to the selected backup. Unit tests cover valid
  split-database import/rewrite, download+reimport, and invalid/extra/traversal/layout/metadata/SQLite rejection;
  local browser E2E downloads a real backup and uploads/downloads a portable fixture archive.
- [x] Kept game client management on `/install`: lists `Clients/` whole and half-way copies with version/name,
  layout/size and warning; Admin can use a whole kept client (swap into `Client/`, current one set aside) or delete a
  kept copy with a one-time confirmation, refused while game/servers run, audited `client:kept-use`/`client:kept-delete`.
  Browser E2E on the release fixture verified swap/delete, filesystem state and audit entries.
- [x] Steam client build selection/download with existing clients: Install & setup lists offered builds from
  `LocalExile builds` (excluding builds held in use or kept, showing build names for duplicate versions), downloads the
  selected version/hash while preserving the current client in `Clients/` and existing kept copies, and refuses linked
  or half-way clients. Browser E2E verified the offered selector (3 builds for the fixture) and enabled Download button.
- [x] Source-checkout setup guidance on `/install` for an empty folder: enter a new/empty server folder outside the
  current checkout/data folder, clone LocalExile via `SetupSequence.CloneAsync` with progress/cancel and audit
  `source:clone`, and show prerequisites plus the restart command with `--repo <folder>` (no automatic folder switch).
  Unit test clones from a local bare git upstream and verifies non-empty/inside-path refusals; browser E2E verifies the
  guidance card and validation messages.
- [x] Per-server control on `/` for source checkouts: the Services table adds Patch/Auth/Gateway actions **Start** (stopped)
  and **Restart** / **Stop** (running, after a one-time confirmation with Gateway graceful-shutdown warning). The runtime
  calls the adapter's `Start`/`Restart`/`Stop` with `-Service <name>` through `OperateAsync` (`service`/audit overrides),
  updates the snapshot and audits `server:start`/`server:restart`/`server:stop` with the server name; release installs
  refuse the API and show no Actions column. Unit tests cover action/service dispatch, snapshot update, audit entries,
  unknown servers, failures and release/empty-folder refusals; browser E2E verifies the Actions column and Start buttons
  on a source checkout and their absence on a release fixture.
- [x] Sending console commands to the game on `/commands` (source checkouts, Admin only): shared
  `Launcher.Core.ClientControlBridge` (moved from desktop `ClientBridge`, desktop Console updated to use it) runs the
  checkout's `scripts/dev/client_control.py --stdio` persistent process; `WebRuntime.SendGameCommandAsync` and
  `GameStatusAsync` send `/command` or chat lines and read replies/status, audit `console:send`, refuse other folders or
  a checkout without the script, and dispose the bridge with the runtime. The page adds **Send to game** (input, Send,
  Game status, Clear, transcript) for admins on source checkouts; releases keep copy-only and Viewers see read-only
  commands. Unit tests run a fake Python bridge on source/missing/release cases (shared bridge tests run on Windows and
  Linux); browser E2E against a fake bridge checkout sends `/item`, reads `game:status` and handles `/fail`/hint/clear,
  and verifies no send card on a release fixture.
- [x] Password management for panel accounts: `AdminUserStore.ChangeOwnPassword` (verifies the current password,
  enforces 12+ characters, bumps the security stamp) and `SetPassword` (administrator reset, also bumps the stamp).
  `/security` adds **Change password** which redirects to `/Login?changed=1` with a notice, so the old cookie is
  invalidated and the user signs in again with the new password; `/users` adds **Set password…** for other users and
  refuses adding an existing user name, with audit `account:password` / `users:password`. Unit tests cover wrong
  current password, password policy, reset, stamp/session invalidation, roles and no plaintext in `users.json`; browser
  E2E verifies wrong current password, self change + old password rejection + new login, duplicate add refusal, admin
  reset, and viewer old/new password with the read-only landing page.
- [x] Persisted launch and backup options on `/settings`: `WebSettingsStore` stores `UseLocalProfile`, `AutomaticBackups`,
  `HotReload`, `NoBuild`, `NoExtract` and `CaptureAreaLayouts` in `web-settings.json` (older files default to the previous
  values); `WebRuntime` loads them into `LauncherSettings`, saves them with audit `settings:launch`, applies adapter
  switches through `RuntimeClient`, and feeds `SourceLiveArguments` (`-NoBuild`, `-NoExtract`, `-NoHotReload` only when
  declared, `-Walkmaps` only when declared) to `live.ps1`; `RunLiveAsync` defaults to the saved `NoBuild`/`NoExtract` and
  the page shows **Launch options** (automatic backups for every install, source-checkout switches only on checkouts).
  Unit tests cover defaults, JSON round-trip, older files, reload after restart, audit and the pure argument builder;
  browser E2E toggles and saves the switches on a source checkout, verifies `web-settings.json` and reloaded UI, and
  verifies the source-only switches are hidden on a release fixture.
- [x] Log search and level filter on `/logs`: `WebLogQuery.Filter`/`SeverityMatches` (case-insensitive space-separated
  tokens, All/Warnings and errors/Errors only) filter the selected source's buffer, render the newest 1000 matches with
  `Showing N of M lines`, Reset and empty/empty-filter messages, while live `WebLogHub` appends keep the active filter and
  Clear/Clear all refresh the view. Unit tests cover tokens, severity thresholds and aliases; browser E2E on a fixture
  log verifies initial lines/severity styling, search, level filter, combined empty result, reset, and live appended
  lines staying filtered.
- [x] Audit log export: `/audit` adds **Export CSV** and **Export JSONL** links carrying the current search, result and
  From/To filters; the Admin-only `/audit/export` endpoint reads all monthly audit files via `AuditLog.ReadAll`, filters
  with shared `WebAuditExport.Filter` (also used by the page), writes CSV (UTF-8 BOM, ISO-8601 UTC, quoting and
  formula neutralising) or JSONL in the audit file shape, rejects bad format/date with 400, audits `audit:export` and
  never exposes a generic file endpoint. Unit tests cover filtering, CSV escaping/formula neutralisation and JSONL;
  host tests cover anonymous/viewer refusal, admin downloads and invalid requests; browser E2E verifies filtered CSV
  and date-filtered CSV/JSONL exports and the `audit:export` entry.
- [x] Backup retention on `/backups`: `WebBackupRetention.Plan` keeps the newest 1-1000 backups and lists older ones
  and bytes to free; `WebRuntime.PlanBackupRetention`/`PruneBackupsAsync` verify the previewed ID list, delete each
  backup through the adapter's validated `DeleteBackup` under one busy/locked operation, stop and audit
  `backups:prune` on failure/cancel, and refuse when the catalog changed since preview. The page shows **Backup
  retention** with keep count, preview alert (IDs/sizes) and one-time confirmation. Unit tests cover planning/order/
  validation, expected-ID mismatch, success/failure/cancel orchestration and audit; browser E2E on a fixture with four
  backups verifies preview, file removal keeping newest two, audit entry and the nothing-to-remove message.
- [x] Scheduled backups: `WebSettingsStore` persists `AutoBackupEnabled`/`AutoBackupIntervalHours` (default off/24h,
  1-720 validated and audited `settings:auto-backup`); `WebRuntime.CheckDueAutoBackupAsync` runs the adapter `Backup`
  when enabled, the newest catalog backup is older than the interval (or none exists), and the panel is not busy,
  skipping while busy and recording `backups:auto` with user `auto-backup`; failed attempts wait a full interval before
  retrying. A hosted `AutoBackupService` checks every five seconds; `/backups` adds **Scheduled backups** with the
  enable checkbox, interval and **Save schedule**. Unit tests cover persistence/validation, due/not-due intervals,
  disabled/busy/failure paths and audit; browser E2E on a live panel with `LocalExile-copy` enables the schedule,
  waits for the real adapter backup, checks `backup.json`, audit and that no second backup runs before the interval.
- [x] Loot filter editor on `/lootfilter` (Admin, Tools sub-tab): `WebLootFilter.cs` owns a shared `FilterEditor` with
  panel-data library `<data>/loot-filter/filters`, export folder `<data>/loot-filter/export` and pinned source cache
  `<data>/loot-filter/`, serialized by a semaphore; the page supports filter new/copy/rename/delete (one-time
  confirmation), strictness, temporary beams, section selection and rule search, rule actions/reset, font size, colors,
  sound/volume, minimap icon, beam/temporary beam, numeric conditions, tier item add/remove with validation, **Own
  rules** (add/edit/remove custom text above the edited filter, validated on write), drop preview presets/area level,
  **Check item** (pasted copied item shows drop/facts/notes/rule chain/uncertain rules with links into the editor),
  **Import filter** (paste or upload `.filter` up to 8 MB through `ImportLootFilterTextAsync`; NeverSink-based files open
  as library filters, others convert into export when checkout client tables exist), **Save to file** and Admin-only
  `/lootfilter/download` (plain `.filter` in export folder, audited `lootfilter:download`); the Blazor circuit accepts
  messages up to 9 MB for large pasted filters. Unit tests cover download path validation, editor serialization and
  empty/oversized import text; browser E2E on fresh data downloads the pinned sources, renames/switches strictness,
  edits and resets a rule action, edits font size, previews drops, writes and downloads the generated filter,
  adds/removes an own rule with re-write, checks a copied Divine Orb item and verifies its S Tier rule chain, then
  copies and deletes a filter with confirmation. A second E2E on `LocalExile-copy` verifies invalid filter rejection,
  custom filter conversion/export, and re-importing a generated NeverSink-based filter as a second editable library
  filter.
- [x] Loot filter sound preview: **Play** on a rule posts to Admin-only `/lootfilter/sound?id=...`, which uses shared
  `FilterEditor.SoundAsync`/`FilterSounds` to decode the checkout's `Client/FMOD/Desktop/ItemFilter.bank` once with the
  pinned vgmstream build into `<data>/loot-filter/` and returns `audio/wav`; invalid ids give 404, missing checkout/bank
  or download errors give 400, and the page plays the WAV at the rule's volume with `waypointPlaySound` (errors shown
  under the rule). Unit tests cover invalid sound ids; host tests cover anonymous/viewer refusal; browser E2E with a
  disposable checkout holding the bank verifies the WAV endpoint, 404, direct JS playback and the Play button.
- [x] Loot filter custom sound files: `/lootfilter` **Custom sounds** uploads `.mp3`/`.wav` (10 MB cap) through
  `UploadLootFilterSoundAsync` into the export folder, lists them with Admin-only `/lootfilter/sound-file?name=...`
  download/playback and deletes them after a one-time confirmation (`lootfilter:sound-upload`/`lootfilter:sound-delete`
  audit); rules can select `file:<name>` as their own sound, **Play** handles game and own sounds, and a missing own
  sound is written as `CustomAlertSoundOptional` with a warning. Unit tests cover name/traversal/extension/size checks,
  duplicate refusal, upload bytes, delete and audit; browser E2E uploads a WAV via `InputFile`, checks the endpoint and
  playback, selects it on a rule, deletes it with confirmation and verifies the missing sound warning on write.
- [x] Map viewer on `/map` (Admin, Tools sub-tab): `WebMapViewer.cs` reads `WorldAreas.json` for area status/search/sort,
  builds and starts the same shared `MapViewerHelper`/`scripts/map-viewer` helper as desktop inside the panel's
  `map-viewer` data folder, and parses the helper's map JSON into `WebMapData` (tiles, walkability, catalog, exits,
  entrances, objects, points, pack anchors/monster packs, encounters, warnings, checkout head). `WebMapPresentation.cs`
  mirrors desktop marker creation, details, tile/object lists, area natural sorting and map details text;
  `map-viewer.js` draws the 45-degree canvas with pan/zoom/fit, walkability/grid/teleport links/markers, highlight and
  selection, overlapping-marker picker and JS callbacks into the Blazor page. The page adds area search/sort, seed and
  level inputs, **Generate map**, layers persisted as `MapLayers` in `web-settings.json`, tile/object filter lists,
  marker details with **Copy ID** and **Open connected area**, **Previous map** history, **Copy map details**,
  warnings/seed-replacement notices, an unavailable message on release/unprepared checkouts and a busy overlay.
  Unit tests cover status/area filtering/sorting, helper response parsing/URL/errors/cancellation, markers/details/
  lists/details text, layer settings round-trip and anonymous `/map` redirect; browser E2E with a prepared fixture
  verifies area search/sort, layer persistence across reload, canvas drawing via synthetic map data and the helper
  build error path, while an unavailable fixture verifies the clear message. Live helper generation against real
  extracted game data still needs a prepared checkout (this environment has no `data/game-files.zip`/tables).
- [ ] Remaining optional/future features: none in the current Web parity scope.
- [ ] Upstream preparation only after user asks: sync with upstream, split commits into small PRs, add docs/tests/
      localization/CI, follow `AGENTS.md`/`CONTRIBUTING.md`, do not create releases/tags.

## Known issues / notes

- `Waypoint.Web` uses `Launcher.Core` + its own host code; the large desktop engine (`live.ps1` runner, log tail,
  `Workspace`-like wrapper) is still not shared. Pure logic needed by both (crafting, lab layout, timings, command and
  lab listing, Gateway stop/metadata, PoB URL hardening, checkout lock) now lives in `Launcher.Core` on the
  `feat/shared-core` base branch.
- `LoginModel` returns the same generic error for wrong credentials and displays remaining lockout time; audit log
  records failed and locked attempts without passwords.
- `SettingsForm` validates per declaration and renders structured controls for range/group/list/map; option-less
  `choices` still fall back to a JSON textarea. `WebRuntime.RegisterAccountAsync` creates accounts through GameServer.Host on source checkouts and stops
  the temporary host after registration; release installs use `LocalExile account create` via the adapter.
- `WebLogHub.Write` writes `logs/waypoint-web.log` relative to repo root; directory creation is repeated each write.
- `RunLiveAsync` for source `live.ps1` supports Start servers (`-NoClient`) and Stop all (`-Stop`), passes
  `-NoBuild`/`-NoExtract`/`-NoHotReload` based on settings; per-server Start/Restart/Stop on source checkouts uses the
  adapter's `Start`/`Restart`/`Stop` with `-Service` (`ServerActionAsync`) so the other servers keep running and Gateway
  stops gracefully. Release installs keep whole-group Start/Stop.
- `WebOptions` default listen is `http://127.0.0.1:8787`; HTTPS certificate leaf is regenerated when SAN names/IPs or
  expiry require it (CA stays trusted).
- `WebOptions` accepts an empty/new `--repo` folder for browser installation, or one holding only the panel's own
  `logs/waypoint-web.log` from an earlier start before LocalExile was installed, and refuses a non-empty folder that is
  neither a source checkout nor a release install. DataProtection keys for panel cookies are persisted in
  `<data>/dataprotection/` instead of the user profile. Release zips with Unix modes extract with those rwx bits on Linux;
  the launcher falls back to executable when a zip carries no modes.
- Integration details for the installer: GitHubs API is read with `Waypoint-Web` user agent; optional
  `WAYPOINT_GITHUB_TOKEN` is captured at startup/removed from children; DepotDownloader lives under
  `<data>/tools/DepotDownloader` (fetched from its pinned release unless embedded at build time) and keeps its own Steam
  token; `web-settings.json` stores only the Steam account name; Steam client download and `/Setup`/release install are
  release-install features, not source-checkout setup.
- `Install & setup` loads the release list on the first interactive render (not during SSR prerender) to avoid duplicate
  GitHub requests; source checkouts show an explanatory card and keep the existing checkout pages.
- Players & network: `LocalExileConfig` edits only six address/port keys in `Config/localexile.conf` (comments and other
  keys preserved; missing keys default). Remote mode writes binds `0.0.0.0` and `Gateway.PublicAddress`; local mode writes
  `127.0.0.1`. `WebSettingsStore` adds `PlayerHost`, `GatewayHost`, `RemotePlayers`, `PatchRelayPort`.
- Server-only mode: `data/server-only/mode.json` switches release start/stop from `LocalExile.exe run --no-client` to
  `app/GameServer.Patch` + `app/GameServer.Gateway` + `app/GameServer.Auth serve` started directly, with stdout/stderr
  redirected to `logs/live-*.log`/`.err` (Windows `cmd.exe /c`, Linux `/bin/sh -c exec`). This intentionally bypasses the
  release launcher only in this mode because `LocalExile.exe` always calls `ClientInstall.Ensure`/`SelectLocalLogin`;
  servers read `data/` only. Prerequisites: `data/game-files.zip`, `data/login-keys.json`, `data/server-only/Game.patched.steam.exe`
  (Steam variant), generated `data/client-constants.json` zero root hash; release `app/` and `sql/` must be present.
  `ImportServerOnlyAsync` invokes release `GameServer.Auth` (`build`, `keygen`, `patch`, `verify-patch`) for validation
  and generation; never logs key contents. Upload page `/install/upload` is admin-only, 600 MB cap, temp folder cleaned.
  Player pack in this mode uses the Steam variant and README warns Steam layout only. `EnsureSteamClientConstants` takes
  HncMask from an existing constants file or SQL `*client_constants*.sql`, otherwise zeros.
- `PatchRelay` is an opt-in raw TCP forwarder bound to `0.0.0.0:<PatchRelayPort>` to `127.0.0.1:<Patch.Port>` because
  LocalExile 0.10.0-beta's `GameServer.Patch` binds its protocol to loopback. It is started at panel startup only when
  `RemotePlayers` was saved true, stopped when disabled, and has a 64-connection cap; it does not parse/rewrite the
  protocol. LocalExile's patch web root (`127.0.0.1:8080`) stays loopback; clients must have matching data (root hash) or
  patching fails safely. Patch web root remote access is a possible upstream improvement (Patch bind address / public
  root), not implemented in the fork.
- Player pack is release/any-local-install based on `Client/Game.patched.exe`; it works only with the server's client
  layout and data build. Steam layout gets loose `gateway_list.txt` and `Bundles2/gateway_list.txt`; standalone needs the
  player's `Content.ggpk` gateway list patched with LocalExile's `GameServer.Patch` tool (included instructions only, not
  the tool). No game data or `login-keys.json` is put in the pack. The full client pack adds LECE and the client halves
  of enabled installed mods; it still needs the player's own compatible client data and, for Standalone layout, the same
  manual `Content.ggpk` gateway patch.
- Background process started by tooling may be killed by tool timeout; run detached with `Start-Process` if needed.

## Review fixes after `0d1ec96`

- **Shared code (architecture)**: moved crafter model/parsing/import/translations (`CrafterCatalog`, `CraftedItem`/
  `CraftedMod`, `UniqueCrafting`, `ItemImport`, `CrafterLanguage`), lab layout models/parser/door geometry
  (`LabLayout.cs`: `LabSecret`, `LabRoom`, `LabTier`, `LabFeature(s)`, `LabLayoutParser`) and operation timings
  (`TimingSeries`, `OperationRow`, `OperationTimings`) from `src/Waypoint.Web` / `src/Waypoint` copies into
  `Launcher.Core` (namespace `Waypoint`). Desktop `LabyrinthDay` keeps its Gateway loader/cache, desktop
  `CrafterCatalogLoader` owns `LoadAsync`, desktop `CraftedItems` keeps the saved-file store, and `TimeSeries` is now a
  coloured `TimingSeries` subclass. `Launcher.Core` embeds `Localization/crafter.*.jsonl` once (removed duplicate
  resources from desktop/Linux/web csproj); `Waypoint.Linux.csproj` no longer links the moved files. Web tests/desktop
  tests compile against the shared types. The shared part now lives on the `feat/shared-core` base branch; desktop and
  web follow the same metadata checks, listing fallbacks and Gateway stop behaviour.
- **Server-only stop/restart**: first review made `StopServerOnlyAsync` call release `LocalExile stop`; the second
  review found that `LocalExile stop` (`Servers.StopInstall`) calls `Process.Kill(entireProcessTree: true)` itself, so
  the final implementation sends the Gateway's same-user stop pipe (`LocalExile.Gateway.Stop.<pid>`,
  `GatewayControl.ListenForStopAsync`) and waits up to 20 s for a graceful save/exit, then runs `LocalExile stop` for
  Auth/Patch/leftovers and kills only processes still alive after another 10 s; failed startup uses the same graceful
  Gateway signal before cleanup. `GatewayStopSignal` is unit-tested.
- **Localization**: every UI-visible runtime result message, `BusyWith`/title, progress detail, `PackProblem`, tool
  hint/error, validation message, Patch relay error and PoB URL fetch error now goes through `L.Text`; 150 new catalog
  entries added to `Strings*.resx` (ru, zh-CN) via `tools/add-translations.py`/`update-translation.py`, plus
  `PowerShellMissingMessage` is computed via `L.Text`. Added `tools/check-razor-translations.py` for `.razor`/`.cshtml`
  since `missing-translations.py` covers `.cs` only.
- **PoB**: preview returns `ResolvedInput` (the raw code/XML fetched from a sharing URL); the confirmation key and import
  use that exact content and `ImportPobAsync` refuses URL inputs, so a URL cannot change content between preview and
  import. Sharing-URL redirects are followed manually (`AllowAutoRedirect=false`) with HTTPS + supported-host allowlist,
  default HTTPS port only, 5-hop cap and credential-in-URL rejection. `ImportPobAsync` rejects URL inputs before any
  other work (unit-tested).
- **Timings retry**: `GatewayTimingsSession` exposes `NeedsRetry` (attach failed or reader ended);
  `ServerTimingsAsync` retries attachment for the same PID after a 15-second backoff and reports the failure while
  waiting instead of staying stuck on the first error.
- **Login throttle**: keyed by client IP only (`LoginThrottle.Key(RemoteIp, null)`), bounded to 4096 entries with
  once-a-minute expired sweep and LRU eviction; added tests for bounded eviction and IP-only lockout across user names.
- **Live operations**: `RunLiveAsync` now registers `_activeCancel` (cancellable from Overview), returns a
  `WebLiveResult(Code, Cancelled)` so the Index page shows "Operation cancelled." instead of a failed exit code -1, and
  audit/logs cancellation separately. `StartInstallAsync` waits for `ready` with a 5-minute timeout, cancels and
  disposes the timeout delay when ready/exited wins, terminates the launcher it timed out, and disposes finished
  launchers; Index shows Stop/progress while busy.
- **Confirmation sessions**: `PendingConfirmations` is a scoped service per Blazor circuit; removed the singleton
  `WebRuntime.Confirmations`; pages inject `Confirmations`. Tokens can no longer be consumed by another session of the
  same admin account.
- **CSP/auth**: `connect-src 'self'` only; `/logs/download/{source}` has explicit `.RequireAuthorization()`.
- **Crafter translations**: language tags canonicalized through `L.Supported` everywhere (e.g. `ru-RU` -> `ru`,
  `zh-SG` -> `zh-CN` in `CrafterLanguage.LocalPath`/`HasBundledCatalog` and runtime methods). `CrafterLanguage.Load`
  has an overload returning a custom-file load error; the page shows a warning while using the bundled fallback.
- **Logs clear**: per-browser clear using a monotonic `LogLine.Sequence` assigned by `WebLogHub` (no same-tick
  timestamp race), shared `LogSource.Lines` untouched.
- **Client pack/LECE**: client mods are stored under `client-mods/<id>/` in the zip and the installer replaces
  `Mods/<id>/` in the target (works in-place too, no stale mod files) before removing the staging folder. LECE cache
  metadata lives beside the cached bundle (`lece-cache.version` + `lece-cache.checked`): once per 24 h it checks the
  latest release, refreshes on version change (atomic directory swap), and falls back to a valid cache when GitHub is
  unreachable; tests seed `lece-cache.checked`, and client packs exclude metadata entries.
- **Setup/admin store**: `AdminUserStore.Add/Remove` roll back in-memory changes if saving throws; `FirstRunSetup`
  releases a claim when saving the first admin fails so setup can be retried (`ReleaseClaim`).
- **Tests**: Web tests 74 pass (throttle eviction, PoB redirect/default-port/import-URL refusal, canonical
  translation/error loading, setup claim release, WebHost CSP + IP lockout + scoped confirmation services, Gateway
  stop-pipe signal); desktop/full suites checked after the refactor.

## Second review fixes (final pass)

- **Audit log language stability**: `OperateAsync`/`StageAndRun` take an optional localized `displayTitle` for
  `BusyWith`; audit entries and operation logs keep stable English titles (`Back up now`, `Install mod <id>`,
  `Install LocalExile <tag>`, etc.) independent of the selected UI language.
- **Cancelled live runs**: `RunLiveAsync` returns `WebLiveResult(Code, Cancelled)`; Overview reports "Operation
  cancelled." instead of "live.ps1 exited with code -1." `StartInstallAsync` cancels its infinite delay CTS when the
  launcher reports ready or exits.
- **PoB redirect hardening**: manual redirects now also require the default HTTPS port
  (`PobUrlFetcher.IsAllowedRedirect`), with a unit test; compatibility of real provider redirects remains to be checked
  against live sample links.
- **Logs clear edge**: replaced timestamps with `LogLine.Sequence` from `WebLogHub` so a line read in the same clock
  tick as Clear view is not lost.
- **Localized diagnostics**: `LabLayoutParser` JSON errors and the account-service build failure prefix use `L.Text`;
  five new catalog entries added.
- **Shared command listing**: moved `ChatCommand` and the Gateway `commands` JSON-line parser to
  `Launcher.Core/CommandListing.cs` (`GatewayCommandListing`, `SearchText`); desktop `CommandCatalog.Parse` and web
  Console commands use it (web still sorts by name for its list).
- **Tests added**: `GatewayStopSignalTests` (same-user pipe connects; missing pipe returns false),
  `PobUrlFetcherTests` (non-default port rejected; `ImportPobAsync` refuses a URL), `WebHostTests` scoped
  `PendingConfirmations` check; Web tests 74 pass, Waypoint 923 (+2 skip), Linux 62 (+2 skip), Launcher.Checks 331,
  `missing-translations.py` and `check-razor-translations.py` clean.
- **Live verification (Linux lab, server-only release)**: panel redeployed (PID 117948), `Stop all` log showed
  `Gateway PID 116910: asked to stop gracefully.` / `stopped gracefully.` with no forced stop, then `Start / restart
  servers` brought Patch/Gateway/Auth back (PIDs 118066/118089/118127) with no browser exceptions; `e2e-lab-draw`,
  `e2e-timings` (Gateway attached), and `e2e-performance2` passed.

## Scope split and desktop/web parity

- **Separate branches**: `feat/shared-core` (from `origin/main`) holds only shared/desktop changes: `Launcher.Core`
  shared logic (`Crafting/`, `Lab/LabLayout.cs`, `Diagnostics/OperationTimings.cs`, `CommandListing.cs`,
  `GatewayMetadata.cs`, `GatewayStopSignal.cs`, `CheckoutLock.cs`, PoB redirect hardening, release Unix modes),
  `RuntimeBridge.ps1` Python lookup, desktop `Waypoint`/`Waypoint.Linux` adaptations, and shared non-web translation
  entries. `feat/web-panel` is stacked on it and adds only `src/Waypoint.Web`, Web tests, Web docs/packaging/tools,
  solution entries, and Web interface translation entries. Shared checks (`CheckoutLock`, Gateway stop pipe, Gateway
  metadata, PoB redirects) live in `tests/Launcher.Checks/SharedChecks.cs` on the base branch.
- **Parity before splitting**: desktop and web now both send the Gateway graceful stop pipe (including regular release
  `LocalExile stop`, not only server-only mode), use the same Gateway metadata checks for `commands`/`crafter`/
  `labyrinth`, and use the same dated `/lab_layout` fallback when an older Gateway has no assembly listing mode.
  Shared/desktop checks after merging `origin/main`: `Waypoint.slnx` 1026 passed + 2 skipped, `Waypoint.Linux.slnx`
  113 passed + 2 skipped, `Launcher.Checks` 346 checks, `missing-translations.py` clean; `feat/web-panel` adds its 67
  Web tests, `check-razor-translations.py` and the merged catalog entries (Web account page mirrors the upstream
  reserved-name validation and delete warning).

## Web verification after the upstream merge

- Browser E2E (local published host against a disposable release fixture) opened every sidebar page, refreshed the
  overview, loaded 43 Gateway console commands and the full item crafter catalog (1475 uniques / 1692 bases), showed the
  merged account validation for reserved names, and checked PoB URL refusal without browser exceptions or server circuit
  errors.
- Fixed `/performance` and `/timings` disposing their poll cancellation token while the first refresh was still
  running; navigating away could otherwise throw `ObjectDisposedException` and kill the Blazor circuit.
- Fixed Windows server-only startup: servers are now launched directly as the tracked processes (logs still streamed to
  `logs/live-*.log`/`.err`) instead of through `cmd.exe`, so the Gateway stop pipe is sent to the real Gateway PID and
  graceful stop now works on Windows too. Verified live through the web UI: Start servers → Gateway/Auth/Patch up, Stop
  all with confirmation → `asked to stop gracefully` → `stopped gracefully`, no browser exceptions.

## Web UI review fixes (all Web-scope findings)

- **Fail-closed inspection**: `InspectWithinGateAsync` now returns an explicit `Ok/Snapshot/Error` result, propagates
  requested cancellation and never returns a stale snapshot as a successful check. Every stop-gated operation
  (release update, setup, remove/client download, server-only import/enable/disable, PoB import and mod installs) rejects
  when inspection fails or is cancelled, and also checks `_directServers`.
- **Transactional server-only import**: file replacements keep same-folder rollback backups and restore the previous
  game data, keys, executables, client constants and mode marker on any failure/cancellation; partial successful imports
  still commit as before. Regression test covers failed replacement after new keys are staged.
- **Account dev host**: registration now starts its own host on a free loopback port (`Game_DEV_PORT`), waits for its
  exact `[host] listening on 127.0.0.1:<port>` line, verifies the process and never reuses an unknown listener on port
  7000; build stdout/stderr are read in parallel. Live source-checkout account creation verified through the panel.
- **Mods dependency parity**: Web catalog offers expose required dependencies/status; installs reject unavailable,
  outdated or unbuilt required dependencies and install missing available dependencies (at the required version) and
  enable disabled ones first; enabling a mod enables disabled required dependencies; disabling a mod with enabled
  dependents asks for one-time confirmation and disables dependents first. Mod details show version constraints.
- **Server-only stop/start safety**: graceful server-only fallback finds Gateway processes via
  `GatewayStopSignal.RunningIn` even after a panel restart/stale snapshot; server start checks ports are free and waits
  for process/listener stability after the port opens.
- **LECE cache metadata** moved outside the cached bundle (`lece-cache.version` / `.checked`) so client packs contain
  only actual LECE files; test asserts no metadata entries in the zip. Tool HTTP client uses the shared
  `GitHubHttp.CreateClient` (token/rate-limit/cache); tar output is drained concurrently.
- **Give item** acquires the shared checkout lock; **pack builds** are cancellable through the panel Stop button.
- **Server-only confirmations**: Install page requires one-time `PendingConfirmations` tokens for import, enable and
  disable; the Razor upload page issues/consumes a one-time confirmation token, shows the replacement warning, and
  stores temporary upload files/folders owner-only on Linux.
- **Polling guards**: Performance/Timings poll loops check disposal before every UI update/catch.
- **Tests**: Web tests now 69 pass (dependency-state/dependent tests and LECE metadata assertions added); Waypoint
  `.slnx` 1026 passed + 2 skipped, Linux 113 + 2 skipped, Launcher.Checks 346, missing/razor translation checks clean.
  Live browser E2E on Windows verified server-only confirmations, mod catalog loading (80 offers), start/stop with
  graceful Gateway stop, and source-checkout account registration through the new dev host.

## In-place mod updates (Web parity with desktop)

- Web catalog rows for installed mods now show an **Update** button (or **Update anyway** for incompatible releases),
  the installed mod details show **update X available** + **Update to X**, and the page header has **Update all** with
  the number of outdated mods. Updates use the same one-time confirmation flow as installs when dependencies need
  action, the mod is community-published, or it is incompatible; **Update all** shows a confirmation listing updates,
  skipped updates (unavailable or incompatible required dependencies), community/incompatible warnings, then runs
  each update in turn and reports successes/failures.
- `WebRuntime.InstallCatalogModAsync` now updates an installed mod in place when the catalog release is newer (no-op
  "up to date" for an equal version; older releases are refused). Required dependencies that need an update are
  updated before the target and enabled when needed (a disabled mod's update does not enable disabled dependencies),
  matching desktop `BuildDependencyInstallSteps` semantics. `WebModDependency.UpdateAvailable` is actionable rather
  than blocked.
- Update provenance uses the shared `ModOrigins.Stage` / `ModOrigins` receipts and the adapter's `.waypoint-install.json`
  plan for both fresh installs and updates, so `.waypoint-origin` markers and receipts are written and desktop Waypoint
  recognizes them. An installed mod without a verified publisher origin (including mods installed by earlier Web builds
  without origin recording) first records the selected catalog source through the adapter's `InstallMod` `Origin`
  target, then updates; existing publisher/branch conflicts remain refused by `ModOrigins.Stage`. Audit actions are
  `mod:update`, `mod:choose-source` and the existing `mod:install`.
- Unit tests cover dependency update semantics and `CanUpdate`; 17 new ru/zh-CN strings were added through
  `tools/add-translations.py`. Linux lab browser E2E verified updating an origin-less installed mod from its details
  (`zoom` 1.2.3 -> 1.3.1; source recorded, version and enabled state updated), **Update all** updating the remaining
  mods (`survivors` 1.2.3 -> 1.3.1, `serverfilters` 0.1.1 -> 0.2.0) with confirmation and community warning, and a
  fresh catalog install (`killcounter`) writing its `.waypoint-origin` marker; no browser exceptions.

## Web mod compatibility and relationships parity

- `/mods` now shows the shared `ModCompatibilityCoordinator`/`ModLoadoutChecker` loadout compatibility bar (checking
  state, clean/warning/error headline, error/warning badge, expandable details, **Re-check**), per-mod finding badges
  and summary lines on installed rows, and full findings in the selected mod details. The selected mod also shows a
  **Relationships** card from shared `ModCompatibilityResolver` (required, recommended/optional, used by,
  incompatibilities, overlaps) using installed metadata and the latest loaded catalog offers.
- `WebModCompatibility` centralizes the presentation (localized labels and relationship status/note text) with unit
  tests; `WebRuntime.CheckModCompatibilityAsync` passes installed mods, mod folder, server version and cached catalog
  listings to the shared coordinator. `WebRuntime.ModRelationships` resolves a mod against installed mods and cached
  `ModCatalogOffer`s. The lab install is scanned by the checker without browser exceptions.
- Custom third-party repositories were added to `/mods`: canonical `owner/name[/tree/branch]` entries in
  `web-settings.json`, one-time confirmation before adding, per-repository read errors, Custom badges/source filter,
  removal confirmation keeping installed mods, origin/publisher staging and community-style payload checks on install.
  `WebRuntime.AddModRepository`/`RemoveModRepository` audit `mod:repository-add`/`mod:repository-remove`; tests cover
  canonical add/remove and source filtering, and the Linux lab browser E2E adds, filters and removes a real repository
  and installs/uninstalls a mod from it (with the custom-repository and incompatible-version confirmations).
- Local mod installs were added (`/mods/upload`): browser `.zip` upload (64 MB cap, safe expansion with traversal/top-
  folder handling in `WebModArchive`, temporary folder cleanup) or a server folder path; fresh install only with a
  one-time confirmation/trust warning, local-folder origin staging and `mod:install` audit. Unit tests cover archive
  extraction/unsafe paths and the lab E2E uploaded `/namesmith-2.0.0.zip`, verified it in `/mods`, and uninstalled it.
- Optional/recommended dependency selection and install-time conflict disabling were added to `/mods`:
  `WebModOffer` carries recommended entries plus active conflicts/overlaps from `ModCompatibilityResolver`; the install
  confirmation renders selectable optional checkboxes and a disable-conflicts checkbox; `InstallCatalogModAsync` takes
  `optionalIds`/`disableConflicts`, installs/enables selected optionals with their required dependencies after the
  target, and disables chosen active conflicts after install (`DisableMod`, audited). Live lab smoke shows the new
  compatibility findings and UI renders without browser errors.
- Advanced mod UI was added to the selected installed mod on `/mods`: `Commands` (combined from installed manifest and
  catalog listing via `ModCommandParser`, searchable, clipboard copy) and `Versions` (update summary via
  `ModChangelog.UpdatesSinceInstalled`, release rows with Latest/Installed badges and dates, expandable notes resolved
  from release notes or `CHANGELOG.md`, loaded on demand from installed folder or official/custom repository).
  `WebRuntime.ModCommandsFor`/`ModChangelogMarkdownAsync` back the UI; lab E2E verified commands/search/copy on QoL and
  expandable changelog details with no browser errors.
- **Gem crafter and enchanting parity** was added to `/crafter`: a third **Gems** tab with the Gateway gem catalog
  (kind/search list, level/quality limits, auto-corruption, mirrored state, imbued support pane, live preview, save/copy/
  give, reset confirmation, `gem-crafted-items.json` saved list), and Gateway `enchanting` methods for both unique and
  rare/magic crafters (method picker, outcomes/passive rows, add/replace rules, passive stat lines, remove/move
  renumbering, base-change enchantment rules via `ModsOnBase`). `GemCrafting` moved into `Launcher.Core/Crafting` so the
  Web and desktop crafters share it; `WebRuntime` validates gem specs (quality 0–23, unsupported field rejection) and
  stored crafted items by `WebCraftedStore` (`Item`/`Unique`/`Gem`). Lab E2E verified gem selection, quality-23
  auto-corruption, saved gem save/delete, imbue pane, item Instilling Orb addition and unique anointment addition with no
  browser exceptions.
- **Bug reports page** was added at `/bugs` (`BugReports.razor`/`.razor.cs`, `WebBugReports.cs`): lists local
  `bug-reports/*.json` reports, composes new reports with environment details, edits drafts, previews exact PoB code and
  redacted diagnostics, confirms upload and deletion with server-side one-time tokens, shows validated GitHub issue
  links with copy/open actions, and lets administrators edit the relay URL (`web-settings.json` `BugRelayUrl`, `off`
  disables uploads; env `LOCALEXILE_BUG_RELAY_URL` takes precedence). `WebRuntime` wraps the shared `BugReportStore`/
  `BugReportRelayClient`/`BugReportRedactor`, remembers account/character names for redaction from accounts and PoB
  loads, and audits `bug:create`/`bug:save`/`bug:delete`/`bug:send`/`bug:relay`. Unit tests cover report creation,
  labels/submission banners, redaction previews, relay URL persistence and lifecycle validation/relay settings; lab E2E
  with a local mock relay created, saved, sent (`GitHub issue #42`), read-only reported view, deleted the report and
  restored the default relay with no browser exceptions.
- **Logs clear / Clear all parity** was added to `/logs`: **Clear** clears the selected log source in the shared
  `WebLogHub` in-memory view, and **Clear all** asks for a server-side one-time confirmation before clearing every
  source. Both leave log files on disk untouched, raise `WebLogHub.Cleared` so every open panel session refreshes, and
  replace the earlier browser-local Clear view. `WebLogHub` gained `HasAnyLines`/`ClearAll`/`Cleared`; unit test covers
  clear, clear all and files staying intact, and browser E2E on the lab verifies Clear/Clear all and confirmation.
- **Settings and GitHub token parity** was added at `/settings` (`Settings.razor`/`.razor.cs`, `WebSettings.cs`):
  shared `GitHubTokenStore` status with observed `GitHubRateLimit` quota and tone, password token field with
  Save/Test/Clear, validation against `api.github.com/rate_limit` before saving, typed-token vs saved-token testing,
  clear of saved token file, `settings:github-token` audit without secret material, bug-report relay URL setting (also
  available on `/bugs`), and managed LocalExile/panel data folder info. `WebRuntime` gained
  `GetGitHubStatus`/`SaveGitHubTokenAsync`/`TestGitHubTokenAsync`/`ClearGitHubTokenAsync` with an internal tester hook
  for tests; `WebSettingsPresentation` mirrors desktop quota/status wording. Unit tests cover status/tones, validation,
  save/test/clear lifecycle, audit redaction and rate-limit reset; lab E2E verified Settings page load, panel paths,
  empty/invalid token validation on Save/Test (no network/token write), and relay URL off/default save.
- **Source-checkout Versions management parity** was added at `/versions` (`Versions.razor`/`.razor.cs`,
  `WebVersions.cs`): the page reads the git checkout's current branch/PR, comparison with LocalExile, uncommitted
  changes, launcher stashes, branches and open GitHub pull requests (search, Fetch, Update, Back to main, branch/PR
  switching, switch-by-number). Shared `Git`/`PullRequests` (moved into `Launcher.Core`) run all git operations under
  the checkout lock. Switch/update use server-side `PendingConfirmations` one-time tokens for uncommitted changes
  (stashed and restorable, with a desktop-style prompt to restore them when switching back), running servers/game
  (stopped first), and fork pull requests or pull requests whose origin
  could not be read from GitHub (trusted once and stored in `WebSettingsStore.TrustedPullRequests`; fork consent does
  not bypass an unverified-origin prompt); the backend backs up saves first, rolls back a fresh stash when git refuses,
  optionally starts fresh saves after switching (a fresh-saves failure is returned separately so the switch stays
  reported as done while the page keeps the checkbox selected and shows the error), and audits
  `versions:fetch`/`versions:switch`/`versions:restore-stash`/`versions:cleanup`. The page also offers closed-PR branch
  cleanup, **Build checkout**, **Reload game data**,
  build identity, clearable git output and live **Recent output**/busy banner with progress and **Stop** for running
  operations (`Runtime.Output` subscription); the nav entry appears only for source checkouts and release installs show a
  clear unsupported message. Unit tests cover git-backed branch listing, guard confirmations, stash/restore, backup/stop/
  fresh-saves orchestration, trusted fork PR switching, stale branch cleanup, settings round-trip and unsupported
  release paths; a browser E2E against a disposable source checkout verifies the page end to end, including a live
  **Build checkout** run (the real `dotnet build` completed, the busy banner and live output appeared while building,
  the final output stayed and the button re-enabled). **Reload game data** eligibility
  is covered in the page/E2E (disabled unless the game runs and Gateway is Ready); its adapter helper path was not
  executed because this environment has no prepared in-game client with Python + Frida. No open parity items
  remain; desktop-only by design for the remote panel: launching the local game client, local LECE proxy/import-patch/
  depot-asset client tooling and local client folder linking/Steam region-lock dialogs.

## Useful commands

```powershell
# build new project
dotnet build src/Waypoint.Web/Waypoint.Web.csproj -c Debug

# run web panel
dotnet run --project src/Waypoint.Web -c Debug -- --repo B:\proj\localExile\LocalExile --listen http://127.0.0.1:8787

# admin user management (default data folder)
dotnet run --project src/Waypoint.Web -c Debug -- user add admin
dotnet run --project src/Waypoint.Web -c Debug -- user remove admin

# certificate info (creates local CA/leaf if missing)
dotnet run --project src/Waypoint.Web -c Debug -- cert
```
