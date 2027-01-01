# Waypoint Web

`Waypoint.Web` is an optional browser control panel for a LocalExile release install or source checkout. It is a separate
ASP.NET Core / Blazor Server host that uses the same adapter, `live.ps1` hooks, shared `Launcher.Core` logic and save rules
as the desktop Waypoint. It does not replace the Windows or Linux desktop applications; the fork's `feat/shared-core`
base branch keeps desktop and web behaviour aligned through shared code, and `Waypoint.Web` opens no ports unless started
explicitly.

A fresh machine can be taken from an empty folder to running servers in the browser: create the first administrator on
`/Setup`, install a LocalExile release on **Install & setup**, then either download the Path of Exile client from Steam
(or use a client folder uploaded to the server) and run LocalExile's setup, or use **server-only mode**: import
`game-files.zip`, login keys and a patched executable prepared on another PC and run the release's servers directly
without any game client on the server. Start the servers on Overview & control.

## Requirements

- Windows 10/11 x64 or a 64-bit Linux host for `Waypoint.Web` itself (.NET 10 runtime, or the SDK when building from
  source);
- an empty or new folder for the release install (the panel can create and fill it), or an existing LocalExile release
  install or source checkout;
- for the full client setup: a Path of Exile client folder on the server, or the Steam download (64-bit Windows or Linux,
  a Steam account with Path of Exile in its library (free) and the Steam mobile app for the QR sign-in);
- for server-only mode: no game client on the server; instead, prepared `game-files.zip`, login keys (or the original
  `Game.exe`) and a patched executable from a PC that prepared the same LocalExile release with a client;
- on Linux: PowerShell 7 (`pwsh`) for LocalExile's adapter, which Overview, Accounts, Backups, Modules, Leagues and Mods
  use, and optionally Node.js for adapter checks/bundle extraction. On a 64-bit Linux server the panel can install both
  itself: sign in, open **Tools & dependencies** and press **Install all missing tools** (or install each one). They are
  fetched from the official PowerShell / Node.js releases, checked against the published SHA-256, unpacked into
  `<data>/tools` (no root needed, the panel uses them immediately and after every restart without changing `PATH` or the
  system). Without `pwsh`, server-only Start/Stop and Install & setup still work, and the adapter pages show a clear
  message pointing to the Tools page. Alternatively install `pwsh` with `dotnet tool install --global PowerShell`
  (found in `~/.dotnet/tools` even when that folder is not on PATH) or unpack the official
  `powershell-<version>-linux-x64.tar.gz` into a folder on PATH. Python 3 and Git are system packages; the Tools page
  shows the `apt` command when one is missing;
- for a source checkout only: the same tools the checkout's `live.ps1` / adapter need (Git, Python, Node.js as
  applicable);
- permissions to read and write the LocalExile folder and run its processes under the service account.

## CLI

```text
Waypoint.Web --repo <LocalExile folder> [options]
Waypoint.Web user add|remove <name> [--data <folder>] [--password-stdin]
Waypoint.Web cert [--data <folder>]
```

Options:

| Option | Meaning |
|---|---|
| `--repo <folder>` | LocalExile release install or source checkout to manage. An empty folder, or a path that does not exist yet, is accepted and created for installation on **Install & setup**. Also `WAYPOINT_REPO` env var. |
| `--data <folder>` | Web panel data directory (admin users, audit log, locks/CA). Default: `%LOCALAPPDATA%\Waypoint-Web` on Windows, `~/.local/share/Waypoint-Web` on Linux; `WAYPOINT_WEB_HOME` overrides. |
| `--listen <url>` | Listen URL. Default `http://127.0.0.1:8787` (loopback only). For LAN use `https://0.0.0.0:8787` or put it behind a TLS reverse proxy. |
| `--allow-insecure-http` | Explicitly allow plain HTTP on a non-loopback address. Not recommended. |

One `Waypoint.Web` process manages one LocalExile folder. Run separate instances (different `--listen` ports and data
folders) for multiple checkouts.

## First start

### First-run administrator in the browser

When the panel starts and no local administrator exists yet, it prints a one-time code to its console:

```text
waypoint-web: no local administrator exists yet.
waypoint-web: open http://127.0.0.1:8787/Setup in a browser and enter this one-time first-run setup code: XXXXX-XXXXX
```

Open `/Setup` in the browser, enter that code and choose the administrator's name and password (at least 12 characters).
After the administrator is created the code cannot be used again and `/Setup` only redirects to `/Login`; sign in with the
new account. The code exists only in the running process's memory, is never written to the data folder, logs or audit
trail, and wrong guesses are throttled per IP. If you prefer to create the administrator on the server machine instead,
use the CLI below; when the panel is already running, restart it afterwards.

### Creating an administrator from the CLI

There is no default account and no external registration:

```powershell
dotnet run --project src/Waypoint.Web -c Release -- user add admin
```

The command asks for a password of at least 12 characters twice and creates an **Admin**. To remove an administrator:

```powershell
dotnet run --project src/Waypoint.Web -c Release -- user remove admin
```

Additional local users and their roles (**Admin** or read-only **Viewer**) are managed on **Users** (`/users`, Admin
only). Each user can enable optional TOTP two-factor authentication on **Security** (`/security`).

Start the panel:

```powershell
dotnet run --project src/Waypoint.Web -c Release -- --repo B:\proj\localExile\LocalExile --listen http://127.0.0.1:8787
```

Open `http://127.0.0.1:8787` in a browser on the same machine and sign in. Keep the process running; `Ctrl+C` stops the
web host (it does not necessarily stop servers started by `live.ps1`). The panel starts one `live.ps1`/adapter operation
at a time; the busy state is shown in the header of every page.

The default data folder contains:

- `auth/users.json` – local panel users (PBKDF2 password/recovery hashes, roles, security stamps, optional TOTP secret;
  owner-only file mode on Linux);
- `audit/audit-YYYY-MM.jsonl` - append-only audit log (login success/failure/lockout, logout, first-run setup, operations
  with the client IP when available); viewable and manually prunable from **Audit log**;
- `pki/` – local CA and server certificate when HTTPS is enabled;
- `data/` and `backups/` – adapter operation logs, staged operations and save backups;
- `dataprotection/` – ASP.NET Core DataProtection keys for panel session cookies, kept in the panel data folder;
- `web-settings.json` — panel preferences (remembered Steam account name, network overrides, language, custom mod
  repositories, bug relay URL, trusted fork pull requests; no tokens or passwords; an optional GitHub token is stored
  separately by the shared `GitHubTokenStore` outside the checkout);
- `tools/DepotDownloader/` – the official Steam download tool, fetched and checked by SHA-256 when a build does not
  carry it.

## Fresh server from the browser (Install & setup)

The panel can be restarted against a still-empty folder: the only thing it leaves there before LocalExile is installed is
its own `logs/waypoint-web.log`, and that is accepted as an empty folder again.

1. Copy the published `Waypoint.Web` folder to the server and start it against an empty or new folder, for example
   `Waypoint.Web --repo /srv/LocalExile --data /var/lib/waypoint-web --listen https://0.0.0.0:8787`. The folder is created
   when missing; a non-empty folder that is not a LocalExile folder is refused.
2. Create the first administrator on `/Setup` with the one-time code printed by the command (or use `user add` above).
3. Open **Install & setup**:
   - **LocalExile release** lists releases from GitHub. **Install LocalExile <version>** downloads the zip for this
     server's system into the empty folder, checks its SHA-256 and extracts it. Updates are forward-only, need a
     confirmation, refuse while the game or any server runs, and back up the saves first. On Linux the extracted release
     keeps its Unix permission bits, so the launcher and server programs are executable.
   - **Game client** is needed before setup can run. Either upload a Path of Exile client folder to the server and enter
     its path (or use **Search this server** to find one), or use **Download from Steam**. The Steam download shows
     DepotDownloader's sign-in QR code (approve it in the Steam mobile app), checks free space, downloads into `Client/`
     and can be stopped and resumed. LocalExile later copies the chosen folder; your original folder is only read. An
     existing client can be removed with a confirmation (saves, accounts, keys and data stay) to replace it.
   - **Prepare LocalExile** runs `LocalExile setup` in JSON mode, with progress and the option to stop. For a new folder
     enter the first account name and password (LocalExile's limits: name 3–32 ASCII letters/digits/`_`/`-`, password at
     least 4 ASCII characters, typed in the game's Email field). Passwords are sent over standard input and never logged.
   - Go to **Overview & control** and press **Start / restart servers**. All other pages work on the installed release.
4. Stop long operations with **Stop**; a stopped release download leaves the previous install untouched, while an
   interrupted Steam download or setup keeps completed work and continues when run again.

A local source checkout is still supported for the other pages, but the in-browser installer/setup wizard handles release
installs; it refuses to run over a source checkout.

## Server-only mode (no game client on the server)

LocalExile's servers (`GameServer.Auth`, `GameServer.Gateway`, `GameServer.Patch`) do not open the game client at runtime;
they read `data/` (extracted game files, databases, login keys, constants). A fresh install normally needs a client once
to extract `data/game-files.zip`, create `data/login-keys.json` from `Game.exe` and build `Game.patched.exe`, and the
release launcher `LocalExile.exe` insists on a complete `Client/` folder on every start. **Server-only mode** avoids that
on the server: prepare the release once on a PC with Path of Exile, upload the prepared files, and let the panel start the
release's `app/GameServer.*` programs directly. Nothing under `Client/` is needed on the server.

1. Install only the LocalExile release on the server (Install & setup → **LocalExile release**; no Steam download, no
   client folder).
2. On a PC that has a Path of Exile 3.29.3c/d client, set up the same LocalExile release normally (desktop Waypoint, or
   the same **Install & setup** flow on that PC; using the Steam-layout client is recommended for remote players). From
   that prepared folder collect:
   - `data/game-files.zip` (~121 MB, required);
   - `data/login-keys.json` (required unless `Game.exe` is supplied);
   - `Client/Game.exe` (the original client executable; optional, lets the panel generate keys and the patched exe) or
     `Client/Game.patched.exe` from a Steam-layout client (optional).
3. On the server's **Install & setup** page, use **Server-only mode** to upload the files in the browser
   (`/install/upload`, streamed to a temporary folder) or copy them with `scp`/`rsync` and enter their paths on the server.
   The panel copies them into `data/` and `data/server-only/`, validates the zip and login keys, checks or builds the
   patched executable with the release's `GameServer.Auth` tool, and writes `data/client-constants.json` with a zero GGPK
   root hash (Steam-layout players have no GGPK; the HNC mask is kept from an existing file or the release's SQL). When
   everything is present, server-only mode is enabled. The same panel can import a new `game-files.zip` or new files
   later; **Turn off server-only mode** keeps the prepared files and returns to the normal setup path.
4. **Overview & control → Start / restart servers** now starts `app/GameServer.Patch`, `app/GameServer.Gateway` and
   `app/GameServer.Auth serve` directly (same order and logs `logs/live-*.log` / `.err` as LocalExile), and **Stop all**
   first connects to the Gateway's same-user stop pipe (`LocalExile.Gateway.Stop.&lt;pid&gt;`, the GatewayControl
   listener) and waits up to 20 seconds for it to save unsaved progress and exit. Only after that does LocalExile's own
   `stop` command stop Auth/Patch and any remaining old processes; a Gateway that did not exit in time is reported as
   needing a forced stop. Services, mods, modules, leagues, backups and accounts pages work the same; the first Gateway start builds
   `data/client.db`/`world.db` from the release's `sql/` and can take a little while.
5. **Players & network** works unchanged: the Patch relay forwards remote players to the local Patch port, and the player
   pack uses `data/server-only/Game.patched.steam.exe` with the Steam-layout instructions. Server-only mode's player pack
   targets Steam-layout clients; standalone remote clients still need their own GGPK gateway list patched and a matching
   client data root hash and are not the supported handoff in this mode.

Prepared files must come from the same LocalExile release version and an allowed client build; the panel does not
distribute game data. Login keys are stored owner-only on Linux and never shown or logged. The upload page requires the
signed-in administrator and a one-time confirmation token issued with the form (with the replacement warning shown
before submitting), has a 600 MB request limit, stores temporary upload folders/files owner-only on Linux and removes
them after the import attempt. On Install & setup, importing prepared files and turning server-only mode on or off also
require one-time confirmation tokens. This mode starts the release's own server executables directly instead of
`LocalExile.exe run --no-client` (which would require `Client/`); the rest of Waypoint's rules stay as they are.

> Server-only mode was verified on Windows and Linux. On Linux (Ubuntu 22.04, .NET 10, release v0.10.0-beta installed by
> the panel from GitHub into an empty folder) the browser first-run `/Setup`, release install, server-only import of
> `game-files.zip` and `login-keys.json`, enabling remote play, downloading the Steam-layout pack, and direct starting and
> stopping of `app/GameServer.Patch`, `Gateway` and `Auth` worked without `Client/`. The Gateway's first start built
> `client.db`/`world.db` and took about 3.5 minutes on the VM; later starts use those databases. The prepared
> `game-files.zip` reused from an older checkout was missing 15 files newer modules expect, so Gateway logged a missing-game-
> data warning; use `game-files.zip` prepared by the same release/client. Generating keys and the patched executable with
> `GameServer.Auth` was only exercised with release tool calls in unit tests, not with a real Path of Exile `Game.exe`.

## Players on other computers (Players & network)

LocalExile normally binds its Login and Gateway servers to `127.0.0.1`. To let players connect from other PCs:

1. On **Players & network** tick **Accept players from other machines**, enter the player address (an IPv4 address, or a
   name for which players add a hosts entry), the Gateway public address (the server's **IPv4 address** that players can
   reach; LocalExile parses `Gateway.PublicAddress` with `IPAddress.Parse` when sending a character into the game, so a
   hostname there disconnects players after character selection), and the ports. Saving writes only these keys in
   `Config/localexile.conf`: `Login.BindAddress = 0.0.0.0`, `Gateway.BindAddress = 0.0.0.0`, `Gateway.PublicAddress`,
   `Login.Port`, `Gateway.Port`, `Patch.Port`. Restart the game and LocalExile servers to apply address/port changes.
2. Open the listed TCP ports on the server firewall (and forward them on the router/VPN when needed): Login, Gateway and
   the **Patch relay** port. The panel's browser port is separate; keep it behind HTTPS, a reverse proxy or an SSH tunnel.
3. Create an account per player on **Accounts** (the account name is typed in the game's Email field).
4. Download the **player pack** from the same page and send it to the player. The pack is built when downloaded and
   removed afterwards; it contains `Game.patched.exe` (the server's patched executable that trusts this server's login
   keys), `gateway_list.txt` (UTF-16LE list pointing at the server's player address and Login port), `Bundles2/gateway_list.txt`
   for a Steam-layout client and `README.txt` with steps. It never contains `data/login-keys.json` or game data.
5. For the simplest handoff, download the **full client pack** instead. On top of the player pack it contains LECE
   (LocalExile Client Extender), the client-side parts of the enabled installed mods that declare `nativeClient`
   (deployed through the same `WaypointModInstaller` as desktop Waypoint, including UTF-16LE text overlays), an
   `Install-ClientAddons.cmd`/`.ps1` installer and `Play-LocalExile.cmd` with the LECE environment and
   `--patching-server` already set. Client mod files ship under `client-mods\<id>\`; the installer replaces
   `Mods\<id>\` in the player's client copy for every included mod, so extracting the zip directly into an existing
   client folder cannot leave stale files from an older mod version. LECE is fetched from the official GitHub release
   with SHA-256 verification and cached under `<data>/data/lece-cache`; its version and 24-hour check stamp live beside
   the bundle as `<data>/data/lece-cache.version` and `<data>/data/lece-cache.checked` and never enter client packs.
   Later downloads revalidate the latest release and refresh the cache when a newer LECE version is published (if
   GitHub is unreachable a valid cache is still used). The full pack is built when downloaded and
   removed afterwards. It contains client DLLs/payloads of enabled mods (including raw-access mods such as
   Mercenaries 3.26), so share it only with your players; it still contains no game data or `login-keys.json`. The
   installer also works when the player extracts the zip directly into their client copy: it detects the client folder,
   copies LECE and the mods into place, clears `.merged-cache` and finishes the install.
6. Each player uses a copy of their own Path of Exile client matching the server's **layout** (Standalone or Steam) and
   **data build** (for example 3.29.3c). They either run the full pack's `Install-ClientAddons.cmd` once and start
   `Play-LocalExile.cmd`, or copy `Game.patched.exe`/apply the gateway list themselves and start the client only as
   `Game.patched.exe --patching-server <player-address>:<patch-relay-port>`. They must not start it through the official
   launcher or Steam Play (it can update and replace the patched files).

**Hosts file and non-public servers:** if the player address is a name (for example `localexile.lan`), each player maps it
to the server's LAN/VPN/public IP in their hosts file (`C:\Windows\System32\drivers\etc\hosts` or `/etc/hosts`):

```text
192.168.1.50    localexile.lan
```

The page shows the exact line and the server's detected IPv4 addresses. An IPv4 address in the player address field
needs no hosts edit. Use a name + hosts edit when the server's address is a private/VPN address or changes.

**How patching and addresses work:**

- LocalExile's Patch server and patch web root bind to localhost only (`127.0.0.1:12995` and `127.0.0.1:8080`). When
  remote players are enabled and saved, the panel starts a small raw TCP relay on `0.0.0.0:<Patch relay port>` forwarding
  to the Patch port on localhost. It does not parse or rewrite the protocol, and it is off otherwise. Keep the panel
  running while players connect; stopping the panel closes the relay.
- The patched client checks the local game data against the Patch server. A player whose client data matches the
  server's client build gets "No patching required" and goes straight to the login screen. If the data differs, the client
  tries to patch from the localhost patch web root advertised by LocalExile and fails safely (LocalExile never serves
  real CDN files); the player needs a matching client copy. The panel does not distribute game data.
- **Steam-layout clients** (loose `Bundles2` files) are the simplest handoff: copy `Game.patched.exe`, `gateway_list.txt`
  and `Bundles2/gateway_list.txt`. **Standalone-layout clients** read `gateway_list.txt` from inside `Content.ggpk`, so
  after copying `Game.patched.exe` the player must apply the login address to their `Content.ggpk` (for example with
  LocalExile's `GameServer.Patch gateway <client folder> --login <player-address>:<login-port>` tool from its release
  `app/` folder). The pack page shows the layout in use; using a Steam-layout client on the server (Download from Steam)
  makes the pack complete for Steam-layout players.
- `Game.patched.exe` is tied to this server's `data/login-keys.json` and to the client layout it was built for. Deleting
  the keys or changing the client layout requires a new setup and a new pack.

## Pages

The interface follows the browser's light/dark preference by default; the **Theme** button in the sidebar cycles
Auto → Dark → Light and remembers the choice in the browser (`localStorage`). The sign-in, first-run setup, logout and
upload pages use the same theme tokens.

The sidebar also has a **Language** selector (English, Русский, 简体中文), saved in `web-settings.json` as `Language`.
Interface text uses the same `L.Text` / `Strings.<language>.resx` catalogs and tools as desktop Waypoint
(`docs/localization.md`); see **Language and translations** below for adding a translation.

The sidebar keeps Waypoint's sections down to one entry per area: **Tools** holds the game-tool pages as sub-tabs
instead of separate sidebar links, and **Monitoring** holds Performance and Server timings as sub-tabs. The top-level
list is Overview & control, Monitoring, Install & setup, Players & network, Logs, Audit log, Bug reports, Tools, Mods,
Modules, Leagues, Backups, Accounts, Versions (source checkouts), Settings, Users, Security; opening any tool keeps
**Tools** highlighted, and opening either monitoring view keeps **Monitoring** highlighted, with the matching sub-tab
active inside the page. A **Viewer** account only sees Monitoring, Tools (read-only), and Security; admin pages enforce
the Admin role server-side and show an access-denied page otherwise.

- **Install & setup** – status of the managed folder, LocalExile release install/update, game client (server folder or
  Steam download with QR sign-in), first account and `LocalExile setup` for release installs, and **server-only mode**
  (import/upload prepared files and start servers without a game client on the server). For an empty folder it also
  offers the **Source checkout** guide: pick a new/empty folder outside the current checkout and panel data folder,
  clone `LocalExile/LocalExile` with git (progress/cancel output), and receive the prerequisites (Git, .NET 10 SDK,
  Python 3, Node.js, PowerShell 7 on Linux, prepared client) plus the `--repo <folder>` command to start managing the
  new checkout; the panel never switches folders by itself. Audited as `source:clone`. Kept clients in `Clients/`
  are listed with their version/name, layout/size and half-way warning; Admin can **Use this client** (swap it into
  `Client/`, setting the current whole client aside in `Clients/`) or **Delete this copy** after a server-side
  confirmation, both refused while the game or servers run and audited `client:kept-use`/`client:kept-delete`.
  The Steam section lists every client build `LocalExile builds` offers that is not already held (version plus build
  name when a version has several builds) and downloads the selected build; the client currently in use is kept in
  `Clients/` and existing kept copies stay. A linked client or a half-way switch is refused with its guard message.
- **Players & network** — saves remote-play addresses/ports into `Config/localexile.conf`, shows firewall and hosts-file
  hints, runs the opt-in Patch relay, and builds/downloads the patched player pack and the full client pack (LECE plus
  enabled mods' client parts).
- **Tools & dependencies** – checks PowerShell 7, Node.js, Python 3 and Git; on 64-bit Linux installs PowerShell 7 and
  Node.js into `<data>/tools` from their official releases with SHA-256 verification (no root), and shows the system
  package hint for Python/Git. The panel picks installed tools up immediately and at every later start.
- **Overview & control** – checkout snapshot, services, setup checks, conflicts, output; **Start / restart servers**
  (`live.ps1 -NoClient` or release `LocalExile run --no-client`); **Stop all** with server-side confirmation. On a
  source checkout the Services table adds **Actions** for Patch, Auth and Gateway: **Start** a stopped server, or
  **Restart** / **Stop** a running one after a server-side confirmation. These use the adapter's `Start`/`Restart`/`Stop`
  with the selected `-Service`, so the other servers keep running and the Gateway uses the adapter's graceful stop; they
  are audited as `server:start` / `server:restart` / `server:stop` with the server name in the detail. Release installs
  keep one launcher for all servers and show no per-server actions.
- **Performance** – live monitoring of LocalExile services, polled every second: four summary cards (running
  services / snapshot count, total CPU across services, total working-set memory, last sample time), a service table
  with status, PID, CPU and memory values with proportional bars (CPU bar turns red at 80%+), threads, uptime and
  ports, and CPU/memory history charts for the selected service over a 1, 5, 15, 30 minute or 1 hour window. Charts
  have a labelled grid (CPU fixed 0–100%; memory auto-scaled to a nice 4-step axis for the window peak), filled area
  under the line, average and peak stats with sample counts, start/now time labels and a selected-service detail strip
  (PID, threads, uptime, ports). Clicking a table row or using **Chart service** switches the charts; **Refresh**
  re-reads the service snapshot. History is collected while the page is open.
- **Server timings** – Gateway operation latency from the runtime's `LocalExile.Gateway` meter
  (`localexile.gateway.duration` histogram): per operation calls/s, average ms, worst-second p95/p99 and ms/s over a
  30 s, 1 min, 5 min, 15 min, 30 min or 1 h window, filtered by Everything / Client messages / Server phases / Level
  generation. The panel attaches an EventPipe diagnostics session to the running Gateway PID from the service snapshot
  (restarting the session when the PID changes, and retrying with a 15-second backoff after an attach or reader failure;
  no server or game files are modified) and shows whether the Gateway is
  running or why timings are unavailable. Two charts plot p95 per second and server time (ms per second) for the five
  busiest operations with grid, axis labels, legend and latest values; history is kept for up to 1 hour. An idle
  Gateway with no client traffic records no operations yet, and the page says so until a client connects.
- **Logs** – live tail of Gateway/Auth/Patch/Walk maps/Dev host/Client/Waypoint Web logs and **All errors**, with
  case-insensitive token search and a level filter (All levels / Warnings and errors / Errors only), a
  `Showing N of M lines` count, **Reset** and an empty-filter message; the newest 1000 matching lines are rendered and
  live updates keep the active filter. **Clear**, **Clear all** (with a server-side one-time confirmation) and download
  are available too. Clear clears the selected source's in-memory view in the shared `WebLogHub`; Clear all clears every
  source's in-memory view; both notify all open panel sessions through `WebLogHub.Cleared` and never change the log
  files on disk.
- **Audit log** - reads the newest 1,000 entries from `<data>/audit/audit-*.jsonl` (newest first) with search across
  user/IP/action/result/detail, a result selector and From/To date filters. Operation entries written from an
  authenticated HTTP/Blazor request carry the client IP (captured by middleware in an ambient context and used by
  `AuditLog.Write` when no explicit address is supplied; login/logout/setup pass it explicitly). **Retention** previews
  and, after a server-side one-time confirmation, permanently removes entries older than the chosen number of days
  (1-3650; entries from the last day are always kept), deletes emptied monthly files and records `audit:prune` itself.
  Retention deletes are atomic per affected file and keep the remaining audit lines untouched. **Export CSV** and
  **Export JSONL** download every matching entry across all monthly files (not only the loaded 1,000), using the
  current search, result and From/To filters; CSV has a UTF-8 BOM, ISO-8601 UTC timestamps, quoted escaped fields and
  formula-injection neutralising (`'` prefix before `= + - @`), JSONL writes one object per line in the audit file shape
  (`at`, `user`, `ip`, `action`, `result`, `detail`). The endpoint is Admin only, rejects invalid formats/dates with 400
  and is audited as `audit:export`.
- **Bug reports** – lists and edits the managed checkout's local bug reports from `<repo>/bug-reports/*.json` (or
  `LOCALEXILE_BUG_REPORTS_DIR`) through the shared `Launcher.Core.BugReports` store: compose a new report (environment,
  server version/commit, client version, OS and active mods), edit summary/category/description, preview the exact PoB
  code and redacted diagnostics (secrets, private paths and remembered account/character names are scrubbed), save a
  draft, delete with a one-time confirmation, and upload through the configured relay after reviewing the confirmation
  text. Submitted reports are read-only and show the validated GitHub issue link with copy/open actions; failed uploads
  are saved locally as Failed and can be retried. The relay URL resolves from `LOCALEXILE_BUG_RELAY_URL`, then
  `web-settings.json` `BugRelayUrl` (editable on the page; empty uses the default relay, `off` disables uploads), then
  the default endpoint. Actions are audited as `bug:create`, `bug:save`, `bug:delete`, `bug:send` and `bug:relay`.
- **Console commands** – the Gateway's chat commands from its `GameServer.Gateway commands` listing mode, cached until
  the Gateway build changes. Search by command name, usage or argument kind and copy a command for the game's chat.
  On a source checkout an administrator also gets **Send to game**: it types a command or chat line into the running
  client as the in-game character through the checkout's client control bridge (`scripts/dev/client_control.py --stdio`,
  Python with Frida, shared `ClientControlBridge`), shows the Gateway's chat replies, and offers **Game status** (client
  screen and character). Commands affect the character or world immediately; they are refused when the client is not
  running, Frida/Python is missing or the folder is a release install (releases copy commands only). Viewers see the
  read-only command list, the send actions are Admin only, and sent commands are audited as `console:send`. The first
  catalog read can take a while while the Gateway loads its data and mods on a slower server.
- **Lab layout** – the UTC day's four Labyrinths from `GameServer.Gateway labyrinth <yyyy-MM-dd>`: date navigation,
  **Today (UTC)**, tier selector, an SVG map of rooms and connections with the shortest way and Izaro rooms
  highlighted, Izaro fight mechanics, feature/special-room notes and a room table with area, secrets, links and
  Izaro fights. The map matches desktop Waypoint: Material Design icons above each room (shield/sword for Argus,
  candle for Darkshrines, running figure/cart/puzzle for gauntlets and puzzles, key, chest, locked door, reliquary,
  gate and a skull for Izaro), each with a localized hover title; connection lines run from door to door and every room
  circle carries door dots at their correct clock side (accent-coloured on the shortest way), with dashed section
  dividers and the way in from the Aspirants' Plaza marked by an open-door icon. A full icon legend sits under the map.
  Results are cached per Gateway build and date; the panel checks that the Gateway assembly has the `labyrinth` listing
  mode before running it.
- **Path of Building importer** – imports a Path of Building 3.29 build from a share code, an XML/text file (up to
  2 MB) or a supported HTTPS sharing URL (pobb.in, poe.ninja, maxroll.gg, pob.codes, pastebin.com, poedb.tw) into a new
  or existing save character. Preview converts and validates the build offline against `data/client.db`/`data/world.db`
  (fetching a sharing URL is the only network use; redirects are followed manually only to HTTPS hosts on the supported
  list, default HTTPS port only, no credentials in URLs, up to five hops) and shows class, level, passive/ascendancy/bloodline nodes, masteries,
  cluster jewels, tattoos, equipped item and socketed gem summaries, warnings and errors; optional strict mode requires
  a 3.29 passive tree version. Preview returns the raw build content it parsed (for a URL, the fetched share code/XML);
  the confirmation is bound to that exact content and the import uses it without downloading the URL again, so a changed
  online paste cannot alter a confirmed import. Import requires the game and all LocalExile servers stopped and a
  server-side one-time confirmation naming the target, backs up saves first (falling back to a direct SQLite backup),
  writes through the offline save applier, and records `pob:import` in the audit log. If imbued supports are left out,
  the message says to start and stop LocalExile once before importing again.
- **Loot filter** – wraps the shared `Launcher.Core/LootFilter` `FilterEditor` engine (the same base NeverSink filter
  and options as desktop, downloaded once from pinned commits into `<data>/loot-filter/`): filter library (new, copy,
  rename, delete with a one-time confirmation), strictness (Soft … Uber+ strict), temporary beams, section browsing and
  rule search, rule editing (Show/Hide/Off action, reset, font size, text/border/background colors, sound and volume,
  minimap icon color/shape/size, beam and temporary beam, numeric conditions, tier items add/remove with item
  validation), **Own rules** (add/edit/remove custom filter text placed above the edited filter; validated by **Save to
  file**), **Preview drops** presets with area level, **Check item** (paste an item copied in the game to see the
  matched drop, facts, notes, rule chain and uncertain rules; chain/uncertain rules link to the editor), **Import
  filter** (paste text or upload a `.filter` file up to 8 MB; a NeverSink-based filter opens as an editable library
  filter, another filter is converted for this game into the export folder, which needs a checkout with the client's
  item tables), and **Save to file** into `<data>/loot-filter/export` plus **Download filter** (`/lootfilter/download?name=...`,
  Admin only, limited to a plain `.filter` file in that folder, audited `lootfilter:download`). Filters live in the
  panel data folder; put the downloaded `.filter` in the game's filter folder yourself. The Blazor circuit accepts
  messages up to 9 MB so a pasted filter fits. **Play** next to the rule's sound asks the Admin-only
  `/lootfilter/sound?id=...` endpoint for the WAV: the shared `FilterSounds` decodes the checkout client's
  `Client/FMOD/Desktop/ItemFilter.bank` once with the pinned vgmstream build into `<data>/loot-filter/` and the browser
  plays it at the rule's volume; invalid ids return 404 and a missing checkout/bank or download failure returns 400 with
  the reason shown under the rule. **Custom sounds** uploads `.mp3`/`.wav` files up to 10 MB into the export folder
  beside the filters, lists them with **Download** (`/lootfilter/sound-file?name=...`, Admin only, limited to plain
  audio paths inside the export folder) and **Delete** (one-time confirmation, audited `lootfilter:sound-delete`;
  uploads audited `lootfilter:sound-upload`); rules can use them as their own sound, **Play** previews them through the
  same browser player, and a deleted or missing own sound is written as `CustomAlertSoundOptional` with a warning on
  **Save to file**. Standalone clients with the bank inside `Content.ggpk` are not supported for game-sound preview
  yet.
- **Map viewer** (Admin, Tools sub-tab) - reads the checkout's `data/tables/WorldAreas.json`, searches/sorts areas by
  natural ID or name, takes a seed (with **Random**), optional area level and **Generate map**, and renders the generated
  layout in a canvas at 45 degrees: walkability, optional grid, teleport links, landmarks, monster pack anchors and
  encounter markers. The layer switches are saved as `MapLayers` in `web-settings.json`. **Fit**, drag to pan, wheel
  zoom at the pointer, clicking tiles/markers (overlapping markers open a picker), tile/object lists with a filter,
  marker details with **Copy ID** and **Open connected area**, **Previous map** history, **Copy map details**,
  warnings and the seed-replacement notice mirror desktop Waypoint. Like desktop it uses the shared
  `MapViewerHelper`/`scripts/map-viewer` to build and start an isolated helper in the panel data folder; a release
  install or checkout without the terrain generator and extracted game data (`data/game-files.zip`,
  `data/tables/WorldAreas.json`) shows a clear unavailable message.
- **Item, unique & gem crafter** – composes items from the Gateway's `GameServer.Gateway crafter` catalog (cached per
  build; the first read takes tens of seconds while the Gateway loads its data and mods). The **Unique items** tab
  searches the 1475 uniques by name, base or class, rolls random modifier pools, lets you pick a corruption implicit for
  Vaal corruption or roll Volatile Vaal Orb results (with the 0.78–1.22× range), mark a unique Foulborn and replace up
  to two explicit modifiers with Foulborn versions, edit stat values, and add enchantments through the unique's (or its
  base's) Gateway `enchanting` methods (including passives/anointments shown with their passive stat lines). The
  **Rare / magic items** tab selects a base by class and search, sets rarity, item level, quality/quality type, sockets,
  states/influences and rare names, and adds modifiers from prefixes, suffixes, crafted, influence, base enchantments,
  Gateway enchanting methods, corruption/eldritch, source and unrestricted pools with tier switching, value editing,
  cluster-jewel themes/sockets and prefix/suffix/family conflict warnings. `CrafterCatalog.Enchantings`/`AddEnchantment`/
  `RenumberEnchantments` handle method limits, passive numbering and replacements on add/remove/move and base changes
  (`ModsOnBase`). The **Gems** tab lists the Gateway's gem catalog by kind (all, skill, support, transfigured, Vaal,
  awakened, exceptional, Trarthan) and search, edits level up to the corrupted maximum, quality up to 23%, corrupted and
  mirrored states (auto-corrupted when level or quality requires it, Vaal gems always corrupted), and a skill gem's
  single imbued support chosen from the Gateway's imbuable supports; it shows a live gem preview with requirements and
  copies/gives the gem, with shared gem rules in `Launcher.Core/Crafting/GemCrafting`. All tabs show a live item preview,
  copy the `/item_give <json>` command (with the 175-character chat warning) and can give the item through the
  **Waypoint Tools** mod (`data/waypoint-tools` file protocol; the page shows whether the mod is installed/loaded and
  links to Mods). Giving validates the item JSON server-side (allowed fields and bounds, including the gem spec shape,
  gem quality 0–23 and unsupported field rejection), asks for a server-side one-time confirmation naming the item, and
  audits `item:give`. Saved items are stored per tab in the panel's own data folder (`<data>/data/crafted-items.json`,
  `unique-crafted-items.json` and `gem-crafted-items.json`, up to 500 each): items carry an optional label, can be
  reopened into the editor, and deleting one asks for a server-side confirmation and audits
  `item:delete`/`item:save`. The item tab also has **Import item**: paste text copied from Path of Building or from the
  game (Ctrl+C; clipboard read via `waypointReadClipboard` with manual paste fallback), see a line-by-line preview of
  what is used, skipped or left out, and add the parsed rare/magic/normal item to the crafter. The desktop's bundled
  zh-CN item catalog (`Localization/crafter.zh-CN.jsonl`) is embedded so Chinese display names, stat labels and mod
  lines appear; Russian/English use the Gateway's names and humanized stat IDs. The **Item catalog translations** card
  on `/crafter` imports a custom Waypoint item translation catalog (`.jsonl`, up to 64 MB) for the current panel
  language: the server validates every line (`CrafterLanguage.ImportFile`), stores it under
  `<data>/data/localization/crafter.<tag>.jsonl`, shows a *Custom translations loaded* badge, and reloads the display
  catalog; **Remove custom translations** deletes that file and restores the bundled/fallback catalog. Import and reset
  are audited as `crafter:translations-import` and `crafter:translations-reset`.
- **Mods** – installed mods, enable/disable, build/build all, reload in game, mod settings editor, **Uninstall…** with a
  server-side confirmation, and both mod catalogs: official **LocalExile-Mods** and community **LocalExile/Archives**
  (the latter adds 50+ community mods). The catalog has a source selector (All mods / Official / Community), token search
  by name, ID, author or description, sorting by name/downloads/author, source and LECE badges, download counts and an
  update-available badge; the installed list has its own search. Required dependencies are listed with their version
  constraints and state. **Install** resolves them with the shared `ModCompatibilityResolver`: missing available
  dependencies (including a required version) are installed first, disabled dependencies are enabled first, and
  unavailable, outdated or unbuilt required dependencies block the install. Enabling a mod also enables its disabled
  required dependencies; disabling a mod with enabled dependents requires a one-time confirmation and disables those
  dependents first. **Install** downloads the newest release
  (SHA-256 checked), verifies the official repository publisher for official mods, installs fresh mods through the
  adapter and refreshes the list. Installed mods with a newer catalogue release show **Update** in their catalogue row
  and on the installed mod's details (**Update to {version}**), and the header **Update all** button updates every
  outdated mod after a one-time confirmation. Updates are in place: the adapter replaces the mod folder while keeping
  settings and saves, archives the previous files under `Mods/.replaced`, and preserves the enabled/disabled state;
  required dependencies are installed, updated or enabled first (a disabled mod's update does not enable disabled
  dependencies). Update provenance is staged through `ModOrigins.Stage`: fresh installs and updates record the
  repository/publisher receipt and `.waypoint-origin` marker, and an installed mod without a verified origin (such as
  one installed before origin recording existed) has its update source recorded automatically before updating.
  Updates never downgrade or reinstall the same version; **Update all** lists updates skipped because of unavailable
  or incompatible required dependencies. The install/update confirmation also lists declared **Optional & Recommended**
  mods with checkboxes (available/updateable ones checked by default, disabled ones unchecked, blocked ones disabled),
  shows active **Known Incompatibilities** and **Feature Overlap** warnings, and offers **Disable conflicting mod(s)
  after install** (checked by default). The library installs/updates/enables the chosen optional mods after the target
  (including their required dependencies) and disables the selected conflict mods afterwards, matching desktop's
  dependency-aware install steps. The **Compatibility** bar above the installed list runs the shared
  `ModLoadoutChecker`/`ModCompatibilityCoordinator` in the background (static server/client ABI, cross-mod conflicts,
  client/LECE version ranges, and the optional Gateway script dry-run when supported), shows error/warning counts,
  expandable finding details and **Re-check**, and puts per-mod finding badges/summaries on installed rows and the
  mod details. The selected installed mod also has a **Relationships** card built from the shared
  `ModCompatibilityResolver` (Required Mods, Optional & Recommended, Used by, Known Incompatibilities, Feature
  Overlap) against installed mods and the latest catalog metadata. The selected installed mod also shows a **Commands**
  card when its manifest or the catalog listing declares `commands` (combined/deduplicated via `ModCommandParser`,
  searchable, with a Copy button using `waypointCopy`), and a **Versions** card with the update summary, release list
  (`Latest`/`Installed` badges), dates and expandable changelogs from release notes or `CHANGELOG.md` loaded on demand
  via `ModChangelog` (local installed file first, then the official/custom repository; community releases use their
  catalog notes). Community installs and updates first show a server-side one-time confirmation
  warning that the mod runs third-party server code; the package is downloaded from a fresh community snapshot and
  must match its catalogue entry, including the restricted LECE client-payload rules (no raw access, safe namespaced
  payload, IL-only client DLL). An incompatible mod (its `compatibleClientVersions` excludes this server's release)
  shows a warning and **Install anyway** / **Update anyway**; that opens a server-side confirmation naming the declared
  versions and the server version, and the audit detail records `incompatible override`. The catalog also accepts
  custom third-party GitHub repositories (`owner/name` or a GitHub URL, optionally `/tree/<branch>`) added on the page
  with a server-side one-time trust confirmation; they are stored in `web-settings.json`, listed in the source filter
  and marked **Custom**, each repository's read/verification error is shown separately, and removing a repository keeps
  installed mods and their settings. Custom-repository mods go through the same publisher-origin staging and
  community-style payload checks and confirmations as community mods. **Install from zip or folder** on `/mods` opens
  `/mods/upload`: the administrator can upload a mod archive (`.zip`, up to 64 MB, safely expanded in a temporary
  panel-data folder that is removed afterwards) or enter a mod folder path already on the server. Local installs are
  fresh only (an installed mod id is refused with the uninstall-first message), stage a local-folder origin receipt so
  a later catalog update can record its source, prompt with a server-side one-time confirmation/trust warning, and
  audit `mod:install`; the page renders installed/script/project mods the same way as catalog installs.
  Mods with a separate client-side part (LECE/`nativeClient`) install only their server half here; the full client pack
  on **Players & network** bundles their client halves for players. The Gateway watches `Mods/Binaries/` and
  loaded/unloaded the test mod live.
- **Modules** - module catalog, shared settings editor (`data/modules/<id>.json`). The shared `SettingsForm` renders
  structured editors for composite declarations: **range** (min/max pair with numeric/step validation), **group**
  (recursively nested fields with `When` visibility and labels), **list** (add/edit/remove typed items), **map**
  (key/value rows with option-restricted or free keys), plus bool/number/integer/text/choice/choices controls. Inline
  validation errors block saving; reset-to-defaults replaces all values; unknown stored keys are still preserved by
  `ModSettingsForm.Values`.
- **Leagues** – league list, visibility, create a new league from a reusable template (name, description, module
  choices), module choices (`data/league-modules.json`), per-league settings (`data/leagues/<name>.json`).
- **Backups** (Admin only) - backup list, back up now, restore saves/mod choices and delete; destructive actions
  require a one-time confirmation token. A selected backup can be downloaded as a zip archive (`backup.json` plus
  `saves.db`, or `characters.db` with `auth.db`) from `/backups/download/{id}` (audited `backups:download`; temporary
  archives are deleted after the response). **Upload backup** (`/backups/upload`) adds a trusted portable archive to
  the current installation's backup history after a server-side confirmation: entries are restricted to
  `backup.json`/`saves.db`/`characters.db`/`auth.db` at the archive root (no paths/traversal), size limits are enforced
  (100 MB archive, 4 MB metadata, 256 MB per database), both SQLite files pass `PRAGMA integrity_check`, metadata is
  validated and its `SaveDatabase`/`AuthDatabase`/`Repository` rewritten for this installation, then the files are
  installed atomically under a new backup ID. Current saves are never changed; the uploaded backup is restored
  separately and the upload is audited `backups:upload`. **Backup retention** keeps the newest 1–1000 backups: the
  page previews the older backups and bytes that would be removed, then after a one-time confirmation deletes exactly
  that previewed list through the adapter's validated `DeleteBackup` under one busy/locked operation, audited as
  `backups:prune`. If a backup was added or removed since the preview, nothing is deleted and the page asks to preview
  again; the newest backup is never removed by retention. **Scheduled backups** persist an on/off switch and an interval
  of 1–720 hours in `web-settings.json` (audited `settings:auto-backup`); while the panel runs, the hosted
  `AutoBackupService` checks every few seconds and, when no backup exists yet or the newest backup is older than the
  interval, runs the same adapter backup as **Back up now** (`backups:auto`, user `auto-backup`). It skips checks while
  another operation is busy and does not retry a failed attempt before the interval.
- **Accounts** – accounts/characters from the save database, create, rename, set password, delete; changes are
  read-only while the game or LocalExile services run.
- **Settings** – panel preferences concentrated in one place: **GitHub** personal access token (status and observed API
  quota, password field with **Save**/ **Test**/ **Clear**; saving validates the token against `api.github.com` before
  replacing a working saved credential, testing can use the typed token or the saved token, clearing removes the saved
  token file), **Bug reports** relay URL (same `web-settings.json` `BugRelayUrl` setting as on `/bugs`), **Launch
  options** for any installed LocalExile folder, and panel information (managed LocalExile folder, panel data folder).
  **Launch options** are saved in `web-settings.json` and applied to later operations: **Automatic backups** for every
  install (passed to the adapter as `-NoBackup` when off) and, on source checkouts, **Use
  scripts/dev/live.local.ps1 when present** (`-UseLocalProfile`), **Hot reload Gateway** (`-NoHotReload` when off for
  scripts that declare it), **Capture area layouts** (`-CaptureAreaLayouts`, plus `-Walkmaps` on Start servers when the
  script supports it), **Skip build** (`-NoBuild` on Start servers) and **Skip data check** (`-NoExtract` on Start
  servers); saving audits `settings:launch` with the chosen switches. The token is stored by the shared
  `GitHubTokenStore` outside the LocalExile folder (DPAPI on Windows, a user-only 0600 file on Linux), never returned to
  the browser, logged or audited; saved/clear actions audit `settings:github-token` with only saved/cleared/failure status.
- **Users** (Admin only) – local users with **Admin** (full control) or **Viewer** (monitoring, read-only Tools,
  own Security page) roles; add a user with password confirmation, change roles or remove another user after a
  server-side one-time confirmation. Adding an existing user name is refused; use **Set password…** on that user's row
  instead (new password plus confirmation, at least 12 characters), which bumps the security stamp, signs that user out
  of all sessions and is audited as `users:password`. Self-demotion/removal and removing/demoting the last administrator
  are refused; role changes bump the security stamp and invalidate old sessions; audited as `users:add`, `users:role`,
  `users:remove`.
- **Security** (any signed-in user) – enable TOTP two-factor authentication (SHA-1, 6 digits, 30 s, ±1 step clock
  skew) with a generated secret key, `otpauth://` setup link and eight one-time recovery codes; the authenticator code
  must be verified before enabling. Enabling/disabling is audited as `account:totp-enable`/`account:totp-disable`;
  disabling requires the current password. Recovery codes are stored only as PBKDF2 hashes and consumed on use; TOTP
  codes cannot be replayed within the accepted time steps. **Change password** asks for the current password and a new
  password (at least 12 characters, entered twice), bumps the security stamp so all sessions sign out, redirects to the
  sign-in page with a notice and is audited as `account:password`.
- **Versions** (source checkout only; hidden for release installs) - the checkout's current branch or pull request,
  comparison with LocalExile, uncommitted changes, launcher stashes, branches and open pull requests from GitHub with
  search, **Fetch**, **Update**, **Back to main**, branch/PR switching and switch-by-number. Switching and updating share
  desktop Waypoint's guards: one-time confirmation for uncommitted changes (stashed before switching and offered back
  via **Restore stashed changes**, with a prompt offering to restore them when switching back to that branch), running
  servers/game (stopped first), and fork pull requests (trusted once and
  remembered in `web-settings.json`) as well as pull requests whose origin could not be read from GitHub (for example
  closed PRs or GitHub/rate-limit failures), which are also treated as untrusted, automatic save backup before git changes, rollback of freshly stashed changes if
  git refuses, optional **Start with fresh saves after the next switch** (if starting fresh fails, the switch is still
  reported and the checkbox stays selected while the error is shown), and cleanup of local closed-PR branches. The
  page also shows the build identity, **Build checkout**, **Reload game data** (when the Gateway is ready), a clearable
  git output pane and a live **Recent output** pane for operation progress/logs while a build, reload or adapter step
  runs. While any panel operation is busy the page shows the same running banner, progress detail/bar and **Stop**
  button as Overview (when cancellable), and disables its actions. Git mutations run under the shared checkout lock and audit `versions:fetch`, `versions:switch`,
  `versions:restore-stash` and `versions:cleanup`; no GitHub token is needed for public reads.

Not included in this version: launching the game client from the browser (the panel controls the servers; the client is
started locally). Sending console commands needs the panel and the running client on the same machine (Python with
Frida), because the client control bridge attaches to the local game process. The loot filter and map viewer pages
cover editing/preview/import/export and map generation/inspection in the browser; the map helper needs a prepared source
checkout.

## Language and translations

The panel's interface uses Waypoint's existing localization (`Launcher.Core.Localization.L`): every translatable text is
written as `L.Text("English source")` in Razor/C# and resolved to a resource key (`Text_<sha256-prefix>`) in
`src/Launcher.Core/Resources/Strings.resx` (English) and `Strings.ru.resx` / `Strings.zh-CN.resx`. Missing translations fall
back to English, so a page never breaks if a catalog does not have a new string yet.

The **Language** selector in the sidebar changes the panel language immediately and saves the choice as `Language` in
`<data>/web-settings.json`; server restarts keep it. Login, first-run setup, logout, upload and the sidebar/navigation use
the same catalogs, and the selected language is applied before the first page renders.

All web pages (Overview, Install & setup, Players & network, Tools & dependencies, Logs, Audit log, Bug reports, Mods, Modules,
Leagues, Backups, Accounts, Versions, Settings, Settings forms, error/confirmation blocks), runtime result messages, progress/Busy labels and the standalone
pages use `L.Text`, with English, Russian and Simplified Chinese catalog entries checked by
`python tools/missing-translations.py` and `python tools/check-razor-translations.py` (the latter covers `.razor` /
`.cshtml` sources, since `missing-translations.py` scans `.cs` only); both run in CI. Raw diagnostic/error output coming
from the adapter, tools or logs stays in its original language.

## Shared code with desktop Waypoint

Pure logic that both interfaces need lives once in `Launcher.Core` under the `Waypoint` namespace and is used by the
desktop launcher, Waypoint.Linux and Waypoint.Web:

- `Launcher.Core/Crafting/`: `CrafterCatalog` model/parser, `CraftedItem`, `UniqueCrafting`, `GemCrafting`, `ItemImport`,
  `CrafterLanguage` (including the bundled `crafter.zh-CN.jsonl` resource, embedded in `Launcher.Core`). The desktop-only
  Gateway loader is `src/Waypoint/CrafterCatalogLoader.cs`; the desktop saved-item store is `src/Waypoint/CraftedItems.cs`.
- `Launcher.Core/Lab/LabLayout.cs`: `LabSecret`/`LabRoom`/`LabTier`, `LabFeature(s)`, shortest-way and door geometry,
  and `LabLayoutParser` for the Gateway's `labyrinth` listing; desktop `LabyrinthDay` keeps only its loader/cache.
- `Launcher.Core/Diagnostics/OperationTimings.cs`: `TimingSeries` ring buffer, `OperationRow`, `OperationTimings`
  aggregation and metric tag/quantile parsing used by desktop timings and web Server timings.
- `Launcher.Core/CommandListing.cs`: `ChatCommand` and `GatewayCommandListing.Parse` for the Gateway's `commands`
  listing mode, shared by desktop console completion and the web Console commands page.
- `Launcher.Core/ClientControlBridge.cs`: the persistent `scripts/dev/client_control.py --stdio` JSON-line process used by
  desktop Console and the web **Send to game** action (commands, chat lines, replies and `game:status`).
- `Launcher.Core/GatewayMetadata.cs`: assembly metadata checks for listing modes (`ItemCrafter`, `CommandUsages`,
  `LabyrinthDay.Listing`), used by both desktop Waypoint and `Waypoint.Web`.
- `Launcher.Core/GatewayStopSignal.cs`: the same-user Gateway stop pipe (`LocalExile.Gateway.Stop.<pid>`) and release
  Gateway process lookup, used before `LocalExile stop` by both desktop Waypoint and the web panel so the Gateway saves
  before it is terminated. Server-only mode uses the same helper.
- `Launcher.Core/CheckoutLock.cs`, PoB URL fetch hardening and release Unix-mode extraction are shared by desktop and web.

`Waypoint.Web` had private copies of these before; they were removed in favour of the shared files. `LabyrinthDay`,
`CrafterCatalogLoader`, `CraftedItems` and the view code stay platform-specific. Both desktop and web check the same
Gateway metadata and fall back to the dated `/lab_layout` command when an older Gateway lacks the assembly listing. Web
Server timings also retries a failed EventPipe session with a 15-second backoff for the same Gateway PID instead of
staying stuck on the first error.

To add or update a translation (from the repository root, Python 3):

```powershell
python tools/update-translation.py --source "Back to panel" --ru "Вернуться в панель" --zh-CN "返回面板"
```

For a batch of new strings, create a UTF-8 JSON file mapping each English source to every language and run
`python tools/add-translations.py batch.json`; `tools/missing-translations.py` and `tools/check-razor-translations.py`
(both run by CI) show any `L.Text` source in `.cs` or Razor markup that lacks a catalog entry. Keep placeholders such as
`{0}` unchanged and never put passwords,
tokens or file contents into catalogs. `Strings*.resx` are UTF-8 XML; do not edit the `.resx` files with a non-UTF-8
Windows tool, and encode punctuation explicitly (`…`, `·`, `—`) rather than saving mojibake sequences.

## LAN access and HTTPS

### Built-in local CA (no domain/registration)

The panel can generate its own private CA and server certificate:

```powershell
dotnet run --project src/Waypoint.Web -c Release -- --repo B:\proj\localExile\LocalExile --listen https://0.0.0.0:8787
```

or print the paths and fingerprints first:

```powershell
dotnet run --project src/Waypoint.Web -c Release -- cert
```

Files are written under `<data folder>/pki/`:

- `waypoint-web-root-ca.crt` / `.pem` – public CA certificate to trust on client machines;
- `waypoint-web-root-ca.pfx` – CA private key, keep on the server only;
- `waypoint-web-server.pfx` – server certificate with SANs `localhost`, machine name and local IP addresses.

On Windows, copy `waypoint-web-root-ca.crt` to the client machine over a trusted channel (for example `scp` or a
removable drive) and compare the SHA-256 fingerprint printed by `cert`, then trust it once:

```powershell
certutil -user -addstore Root waypoint-web-root-ca.crt
```

Then browse to `https://<server-ip>:8787`. If the server IP changes, restart the service to regenerate the leaf
certificate (the CA stays trusted); clients do not need to re-import the CA. Firefox may use its own trust store:
import the CA there or enable `security.enterprise_roots.enabled`.

### Reverse proxy

Recommended for a permanent setup: keep `Waypoint.Web` on loopback HTTP and terminate TLS in Caddy, nginx, IIS or
another reverse proxy. Only the loopback proxy is trusted for `X-Forwarded-For`/`X-Forwarded-Proto` by default. Make
sure the proxy preserves the Host header and forwards WebSocket upgrades for `/_blazor`.

### SSH tunnel

If only one operator needs access, no TLS setup is required:

```powershell
ssh -N -L 8787:127.0.0.1:8787 user@server
```

Then open `http://127.0.0.1:8787` on the Windows side; traffic is encrypted by SSH and the panel stays loopback-only.

## Service setup

The adapter uses PowerShell 7 (`pwsh`). The easiest Linux setup is the panel's **Tools & dependencies** page after
signing in: **Install all missing tools** downloads the official PowerShell 7 and Node.js Linux x64 archives into
`<data>/tools`, checks their published SHA-256 and uses them immediately and after every panel restart; no `PATH` or
system change is needed, only write access to the panel data folder. If you prefer system tools, install PowerShell
with `sudo -u waypoint dotnet tool install --global PowerShell` (found in the service account's `~/.dotnet/tools`), or
unpack an official Linux PowerShell build and add its folder to PATH in the unit
(`Environment=PATH=/opt/powershell:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin`). A missing `pwsh` makes
the adapter pages show a clear message; direct server-only Start/Stop still works.

### Linux (systemd)

Publish a framework-dependent or self-contained build and install it under `/opt/waypoint-web`. Example unit
(`packaging/web/waypoint-web.service`):

```ini
[Unit]
Description=Waypoint Web control panel
After=network.target

[Service]
User=waypoint
Group=waypoint
WorkingDirectory=/opt/waypoint-web
StateDirectory=waypoint-web
ExecStart=/opt/waypoint-web/Waypoint.Web --repo /srv/LocalExile --data /var/lib/waypoint-web --listen http://127.0.0.1:8787
Restart=on-failure
NoNewPrivileges=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

Run it under a dedicated non-root user that owns the LocalExile folder and web data folder. Create the user with a home
directory (use `useradd -m -d /home/waypoint waypoint` if needed): DepotDownloader keeps its own Steam sign-in under the
service user's home/data directory. Prepare the install folder and enable the unit:

```bash
sudo install -d -o waypoint -g waypoint /srv/LocalExile
sudo install -d -o waypoint -g waypoint /opt/waypoint-web
# copy the publish output into /opt/waypoint-web and keep Waypoint.Web executable
sudo systemctl daemon-reload
sudo systemctl enable --now waypoint-web
```

For the first administrator, either read the one-time code from the journal (`journalctl -u waypoint-web -n 20`) and open
`/Setup`, or create the administrator from the CLI before starting the service:

```bash
sudo -u waypoint /opt/waypoint-web/Waypoint.Web user add admin --data /var/lib/waypoint-web
```

Pass the same `--data /var/lib/waypoint-web` to the unit. Use a reverse proxy or SSH tunnel for remote access; if the
panel serves the LAN directly with `--listen https://0.0.0.0:8787`, open the port in the server firewall.

### Windows

Publish `dotnet publish src/Waypoint.Web -c Release -r win-x64 --self-contained false -o C:\WaypointWeb`, create the
administrator, and run `Waypoint.Web.exe` from a console or as a Task Scheduler task at startup under a dedicated
account with access to the LocalExile folder. Native Windows Service hosting is not built in yet; use Task Scheduler or
a service wrapper such as NSSM if a Windows service is required.

## Security notes

- The panel is off unless started explicitly; default bind is loopback only.
- Non-loopback plain HTTP is refused unless `--allow-insecure-http` is passed explicitly. Use HTTPS, a TLS reverse
  proxy or an SSH tunnel on untrusted networks.
- All pages, downloads and the Blazor hub require authentication; hub handshakes with a cross-origin `Origin` are
  rejected (`403`). Razor Pages POST forms use antiforgery tokens. Control pages, downloads, pack endpoints and upload
  pages require the **Admin** role; **Viewer** accounts are limited to Monitoring, read-only Tools (install buttons
  hidden and rejected), and their own Security page.
- Passwords are verified first; accounts with TOTP enabled then need a current TOTP code or a one-time recovery code on
  a data-protection-signed, five-minute challenge token before the auth cookie is issued. TOTP failures count against the
  same per-IP login throttle; codes are never logged or audited. Role changes invalidate existing cookies via the
  security stamp.
- Five consecutive failed logins from the same client IP address (regardless of the user name sent) lock that address
  out of `/Login` for five minutes; login failures are delayed slightly and recorded in the audit log. Throttle state is
  bounded (at most 4096 entries, least-recently-used eviction, at most one expired-entry sweep per minute), so distinct
  user names or addresses cannot grow it without limit or make each attempt scan the whole table.
- First-run setup (`/Setup`) only exists while no local administrator exists. It needs the one-time code printed to the
  panel's console, stored only in memory, accepts the code once, and throttles wrong codes per IP. Once an administrator
  exists, `/Setup` redirects to `/Login`.
- Destructive or untrusted actions (Stop all, restore/delete backup, account changes, update/replace release, remove game
  client, server-only import/enable/disable and browser upload, mod uninstall, community or incompatible mod install,
  disabling a mod with enabled dependents, Path of Building import, item give and saved-item delete) use one-time
  server-side confirmation tokens bound to the user, action and target with a two-minute lifetime.
  `PendingConfirmations` is a scoped service (one store per circuit) for Blazor pages, so a token created in one browser
  session cannot be consumed in another even for the same administrator account; the standalone `/install/upload`
  Razor page keeps its own one-time token in a hidden field, bound to the user and action, consumed on POST and
  reissued when the form is shown again.
- **Players & network** is admin-only. Saving it writes only the documented address/port keys and starts the Patch relay
  only when remote players are enabled; the relay listens on one chosen port, forwards only to `127.0.0.1:<Patch.Port>`,
  caps concurrent connections and stops with the panel or when remote players are turned off. The player pack and full
  client pack downloads require sign-in and never include `login-keys.json` or game data. Player addresses/hostnames
  and ports are validated. The full client pack also contains LECE (verified against the official GitHub release
  SHA-256 and cached in `<data>/data/lece-cache`; cache version/check metadata stays outside the bundle and out of
  packs) and client DLLs/payloads of the enabled installed mods, including raw-access mods; it is built per download
  and removed after the response.
- The Content-Security-Policy restricts scripts, styles, images and connections to the panel origin (`connect-src 'self'`;
  Blazor's same-origin WebSocket is covered); every download and log endpoint requires authorization explicitly.
- **Mods catalog**: official mods come from `LocalExile/LocalExile-Mods` (publisher verified as official); community
  mods come from the fixed `LocalExile/Archives` catalogue snapshot. Community installs require a one-time server-side
  confirmation, re-read the catalogue live, pin the release SHA-256 from the feed, and reject a package that does not
  match its listing (`ModRepository.HasDisallowedCommunityClientPayload`: no raw access, no unexpected client DLL or
  `Client/` folder, no executables, declared LECE payload only). Mods whose catalogue entry is incompatible with the
  installed LocalExile version are refused by default; **Install anyway** requires a separate server-side confirmation
  and records the override in the audit detail. Required dependencies use the same shared resolver, version and status
  checks as desktop Waypoint; disabling a mod with enabled dependents requires a one-time confirmation and disables the
  dependents first. Update checks do not replace files; updates still use uninstall then
  install. No custom repository URL or mod-zip upload is accepted by the web host.
- **Gateway tool listings**: Console commands and Lab layout only run the built Gateway in its short `commands` /
      `labyrinth` listing modes, after checking the assembly has that mode (`CommandUsages` / `LabyrinthDay.Listing`) and
      checking the checkout's launcher hooks; each run has a 150-second timeout and kills the process tree on timeout or
      cancellation, uses the panel data folder as isolated `TMPDIR` on Linux, and never exposes a generic command
      runner. Results are cached in memory until the Gateway build or Lab date changes. **Performance** only reads process
      properties for PIDs already in the inspected snapshot.
- **Server-only mode** files are validated (zip readable and non-empty, login keys shape checked, `Game.exe` checked by
  the release's `Auth build`, patched executable checked or generated by `Auth patch`/`verify-patch`); uploaded files go
  to a temporary folder that is removed after the import (owner-only on Linux), the upload page requires sign-in plus
  its one-time form confirmation token and has a 600 MB request limit, and `login-keys.json` is stored owner-only on
  Linux and never logged. Turning server-only mode on or off and importing files requires one-time confirmations and
  is refused while servers or the game run. `Game.patched.exe` generated in server-only mode is the
  Steam-layout variant (`LooseFilesPatch`); remote standalone clients are not supported by that pack.
- Release downloads come from the official LocalExile GitHub releases and are checked against the published SHA-256
  before extraction; a zip that would overwrite `Client/` or saves is refused. Steam sign-in is DepotDownloader's own QR
  flow: the panel never receives the Steam password; the sign-in token stays in DepotDownloader's storage and only the
  Steam account name is saved in `web-settings.json`.
- **Tools & dependencies** is admin-only and exists for 64-bit Linux hosts. It accepts only the two fixed tool IDs
  (`pwsh`, `node`), downloads only from the official PowerShell GitHub release (linux-x64 `.tar.gz`) and nodejs.org
  linux-x64 tarball, verifies the published SHA-256 before unpacking, stores everything under `<data>/tools/<id>`, and
  never edits system packages or needs root. Python and Git are only reported (with a package-manager hint), not
  installed. A failed download/extraction leaves no partial tool behind.
- Passwords are stored only as PBKDF2 hashes; audit and operation logs never contain passwords, tokens, Steam sign-in
  codes or secrets. LocalExile setup receives the first account password over standard input.
- The web host executes only the same adapter and `live.ps1` hooks as desktop Waypoint, plus the official release
  launcher, its extracted tools and the pinned DepotDownloader. It has no generic "read/write arbitrary file" or "run
  arbitrary command" endpoint; log downloads are limited to known log sources and a client folder path only feeds
  LocalExile's own client check/copy. **Send to game** (Admin only, source checkouts) only runs the checkout's fixed
  `scripts/dev/client_control.py --stdio` process and speaks its JSON-line protocol; it is not a generic process runner.
  The GitHub personal access token can be saved/tested/cleared on **Settings**
  (shared `GitHubTokenStore`, stored outside the LocalExile folder: DPAPI on Windows, user-only 0600 file on Linux,
  never logged, audited or returned to the browser) or optionally supplied through `WAYPOINT_GITHUB_TOKEN` in the
  service environment (the panel captures it at startup and removes it from child process environments); a saved token
  is verified with `api.github.com/rate_limit` before replacing an existing one, and changes reset the shared
  rate-limit tracker for later GitHub requests.
- Existing Waypoint rules remain: automatic backups before risky adapter operations, no in-place save overwrites,
  one operation at a time per checkout. In server-only mode **Stop all / restart** first sends the Gateway its same-user
  `LocalExile.Gateway.Stop.<pid>` pipe signal and waits up to 20 seconds for a graceful exit (so unsaved progress can be
  saved); only then does LocalExile's own `stop` command stop Auth/Patch and any remaining processes, and a forced stop
  is logged. Starting or stopping servers from Overview can be cancelled while it waits (startup readiness also has a
  five-minute timeout); a cancelled start/stop is reported as cancelled, not as a failed exit code. A cross-process
  checkout lock also
  prevents a running desktop Waypoint and `Waypoint.Web` from mutating the same checkout at once (read-only checks
  remain allowed).
- Audit `action` codes and details stay stable English strings independent of the panel language (localized titles are
  only used for the UI busy/progress text); runtime operations record the client IP from the active HTTP/Blazor request
  context when available. **Retention** removes old audit entries only after a one-time confirmation and keeps at
  least the last day; `audit:prune` is recorded with the number of removed entries. **Clear** / **Clear all** in Logs
  clear the shared in-memory `WebLogHub` view for all open panel sessions (through its `Cleared` event) and leave log
  files on disk unchanged.

## Build and test

```powershell
dotnet build src/Waypoint.Web/Waypoint.Web.csproj -c Release
dotnet test tests/Waypoint.Web.Tests/Waypoint.Web.Tests.csproj -c Release
```

The tests cover admin/login/throttle/confirmations/audit (including bounded throttle eviction and IP-only lockout),
roles/session invalidation, TOTP RFC vectors/base32/replay/recovery codes and two-factor login challenge flow,
local certificates, host auth/CSRF/headers/CSP, role-based endpoint restrictions, cross-process checkout lock,
WebRuntime operation serialization, gate rejection, cancellation/busy-state cleanup, the web settings store, first-run setup
code/administrator creation and claim rollback, empty-folder status, release extraction Unix permissions, LocalExile
config editing, gateway-list encoding, the Patch relay, player-pack and full-client-pack contents (including the
`client-mods` layout, verified LECE cache and exclusion of its metadata), server-only mode import/enable/disable
(including transactional rollback) and its player pack, mod dependency planning and dependent-disable handling, catalog
source/search/sort filtering, shared Gateway command/Labyrinth listing parsers, shared crafter/translation
canonicalization, PoB URL redirect/default-port/import-URL refusal, Gateway stop-pipe signalling, scoped confirmation
services, and the official tool-release checksum/release parsers. Shared pure logic is also covered
by the desktop and Launcher.Core test suites (`Waypoint.slnx` and `Waypoint.Linux.slnx`).

Publish framework-dependent builds:

```powershell
dotnet publish src/Waypoint.Web -c Release -r win-x64 --self-contained false -o out/web-win
dotnet publish src/Waypoint.Web -c Release -r linux-x64 --self-contained false -o out/web-linux
```

The publish includes the official DepotDownloader for that system when `tools/bundled/DepotDownloader-<os>-x64.zip` is
present (fetch it once with `pwsh tools/Get-DepotDownloader.ps1` for Windows or `pwsh tools/Get-DepotDownloader.ps1
-Linux` for Linux; the file is git-ignored). Without it, the panel downloads the pinned DepotDownloader on first use and
verifies its SHA-256. On the Linux server, make the published `Waypoint.Web` executable if the copy lost its mode
(`chmod +x Waypoint.Web`).

Optional browser smoke test (Microsoft Edge or Chrome, Node.js 22+):

```powershell
$env:WAYPOINT_WEB_URL='http://127.0.0.1:8787'; $env:WAYPOINT_WEB_PASSWORD='<admin password>'
node tests/web-e2e.mjs
```

It signs in, checks Refresh/Blazor interactivity, visits the main pages, signs out and fails on browser exceptions.
`WAYPOINT_WEB_USER` (default `admin`) and `WAYPOINT_EDGE` (browser path) are optional env vars.

The published folder contains the executable (`.exe` on Windows), `wwwroot/css/app.css`,
`wwwroot/_framework/blazor.server.js` and `Waypoint.Web.staticwebassets.endpoints.json`.
