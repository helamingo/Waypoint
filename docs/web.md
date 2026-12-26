# Waypoint Web

`Waypoint.Web` is an optional browser control panel for a LocalExile release install or source checkout. It is a separate
ASP.NET Core / Blazor Server host that uses the same adapter, `live.ps1` hooks and save rules as the desktop Waypoint. It
does not modify or replace the Windows or Linux desktop applications, and it opens no ports unless started explicitly.

A fresh machine can be taken from an empty folder to running servers in the browser: create the first administrator on
`/Setup`, install a LocalExile release on **Install & setup**, download the Path of Exile client from Steam (or point to a
client folder uploaded to the server), run LocalExile's setup, then start the servers on Overview & control.

## Requirements

- Windows 10/11 x64 or a 64-bit Linux host for `Waypoint.Web` itself (.NET 10 runtime, or the SDK when building from
  source);
- an empty or new folder for the release install (the panel can create and fill it), or an existing LocalExile release
  install or source checkout;
- for the Steam client download: 64-bit Windows or Linux, a Steam account with Path of Exile in its library (free), and
  the Steam mobile app for the QR sign-in;
- for a source checkout only: PowerShell 7 (`pwsh`) and the same tools the checkout's `live.ps1` / adapter need (Git,
  Python, Node.js as applicable);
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

The command asks for a password of at least 12 characters twice. To remove an administrator:

```powershell
dotnet run --project src/Waypoint.Web -c Release -- user remove admin
```

Start the panel:

```powershell
dotnet run --project src/Waypoint.Web -c Release -- --repo B:\proj\localExile\LocalExile --listen http://127.0.0.1:8787
```

Open `http://127.0.0.1:8787` in a browser on the same machine and sign in. Keep the process running; `Ctrl+C` stops the
web host (it does not necessarily stop servers started by `live.ps1`). The panel starts one `live.ps1`/adapter operation
at a time; the busy state is shown in the header of every page.

The default data folder contains:

- `auth/users.json` – local administrators (PBKDF2 hashes, roles, security stamps);
- `audit/audit-YYYY-MM.jsonl` – append-only audit log (login success/failure/lockout, logout, first-run setup, operations);
- `pki/` – local CA and server certificate when HTTPS is enabled;
- `data/` and `backups/` – adapter operation logs, staged operations and save backups;
- `web-settings.json` – panel preferences (currently only the remembered Steam account name; no tokens or passwords);
- `tools/DepotDownloader/` – the official Steam download tool, fetched and checked by SHA-256 when a build does not
  carry it.

## Fresh server from the browser (Install & setup)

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

## Pages

- **Install & setup** – status of the managed folder, LocalExile release install/update, game client (server folder or
  Steam download with QR sign-in), first account and `LocalExile setup` for release installs.
- **Overview & control** – checkout snapshot, services, setup checks, conflicts, output; **Start / restart servers**
  (`live.ps1 -NoClient` or release `LocalExile run --no-client`); **Stop all** with server-side confirmation.
- **Logs** – live tail of Gateway/Auth/Patch/Walk maps/Dev host/Client/Waypoint Web logs, clear view and download.
- **Mods** – installed mods, enable/disable, build/build all, reload in game, mod settings editor.
- **Modules** – module catalog, shared settings editor (`data/modules/<id>.json`).
- **Leagues** – league list, visibility, create a new league from a reusable template (name, description, module
  choices), module choices (`data/league-modules.json`), per-league settings (`data/leagues/<name>.json`).
- **Backups** – backup list, back up now, restore saves/mod choices and delete; destructive actions require a
  one-time confirmation token.
- **Accounts** – accounts/characters from the save database, create, rename, set password, delete; changes are
  read-only while the game or LocalExile services run.

Not included in this version: launching the game client from the browser (the panel controls the servers; the client is
started locally), mod browser/install/uninstall, Versions/git, Console/chat commands, Performance/timings, Tools
(crafter/map/loot filter), multi-user roles and TOTP. The UI is currently English only.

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
  rejected (`403`). Razor Pages POST forms use antiforgery tokens.
- Five consecutive failed logins for the same IP + user lock that pair for five minutes; login failures are delayed
  slightly and recorded in the audit log.
- First-run setup (`/Setup`) only exists while no local administrator exists. It needs the one-time code printed to the
  panel's console, stored only in memory, accepts the code once, and throttles wrong codes per IP. Once an administrator
  exists, `/Setup` redirects to `/Login`.
- Destructive actions (Stop all, restore/delete backup, account changes, update/replace release, remove game client) use
  one-time server-side confirmation tokens bound to user, action and target with a two-minute lifetime.
- Release downloads come from the official LocalExile GitHub releases and are checked against the published SHA-256
  before extraction; a zip that would overwrite `Client/` or saves is refused. Steam sign-in is DepotDownloader's own QR
  flow: the panel never receives the Steam password; the sign-in token stays in DepotDownloader's storage and only the
  Steam account name is saved in `web-settings.json`.
- Passwords are stored only as PBKDF2 hashes; audit and operation logs never contain passwords, tokens, Steam sign-in
  codes or secrets. LocalExile setup receives the first account password over standard input.
- The web host executes only the same adapter and `live.ps1` hooks as desktop Waypoint, plus the official release
  launcher, its extracted tools and the pinned DepotDownloader. It has no generic "read/write arbitrary file" or "run
  arbitrary command" endpoint; log downloads are limited to known log sources and a client folder path only feeds
  LocalExile's own client check/copy. Optionally set `WAYPOINT_GITHUB_TOKEN` in the service environment for a higher
  GitHub API rate limit (the panel captures it at startup and removes it from child process environments).
- Existing Waypoint rules remain: automatic backups before risky adapter operations, no in-place save overwrites,
  no automatic forced stop of the Gateway, one operation at a time per checkout. A cross-process checkout lock also
  prevents a running desktop Waypoint and `Waypoint.Web` from mutating the same checkout at once (read-only checks
  remain allowed).

## Build and test

```powershell
dotnet build src/Waypoint.Web/Waypoint.Web.csproj -c Release
dotnet test tests/Waypoint.Web.Tests/Waypoint.Web.Tests.csproj -c Release
```

The tests cover admin/login/throttle/confirmations/audit, local certificates, host auth/CSRF/headers, cross-process
checkout lock, the web settings store, first-run setup code/administrator creation, empty-folder status and release
extraction Unix permissions.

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
