# Waypoint Web

`Waypoint.Web` is an optional browser control panel for a LocalExile checkout or release install. It is a separate
ASP.NET Core / Blazor Server host that uses the same adapter, `live.ps1` hooks and save rules as the desktop Waypoint.
It does not modify or replace the Windows or Linux desktop applications, and it opens no ports unless started
explicitly.

## Requirements

- .NET 10 runtime (or SDK when building from source);
- a LocalExile source checkout (`GameServer.slnx` and `scripts/dev/live.ps1`) or a release install
  (`LocalExile`/`LocalExile.exe` and `release.json`);
- on Linux: PowerShell 7 (`pwsh`) and the same tools the checkout's `live.ps1` / adapter need (Git, Python, Node.js as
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
| `--repo <folder>` | LocalExile checkout or release install to manage. Also `WAYPOINT_REPO` env var. |
| `--data <folder>` | Web panel data directory (admin users, audit log, locks/CA). Default: `%LOCALAPPDATA%\Waypoint-Web` on Windows, `~/.local/share/Waypoint-Web` on Linux; `WAYPOINT_WEB_HOME` overrides. |
| `--listen <url>` | Listen URL. Default `http://127.0.0.1:8787` (loopback only). For LAN use `https://0.0.0.0:8787` or put it behind a TLS reverse proxy. |
| `--allow-insecure-http` | Explicitly allow plain HTTP on a non-loopback address. Not recommended. |

One `Waypoint.Web` process manages one LocalExile folder. Run separate instances (different `--listen` ports and data
folders) for multiple checkouts.

## First start

Create a local administrator on the server machine. There is no default account and no external registration:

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
- `audit/audit-YYYY-MM.jsonl` – append-only audit log (login success/failure/lockout, logout, operations);
- `pki/` – local CA and server certificate when HTTPS is enabled;
- `data/` and `backups/` – adapter operation logs, staged operations and save backups.

## Pages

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

Not included in this version: launching the game client from the browser, mod browser/install/uninstall, Versions/git,
Console/chat commands, Performance/timings, Setup guide, Tools (crafter/map/loot filter), multi-user roles and TOTP.
The UI is currently English only.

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
WorkingDirectory=/opt/waypoint-web
ExecStart=/opt/waypoint-web/Waypoint.Web --repo /srv/LocalExile --listen http://127.0.0.1:8787
Restart=on-failure
NoNewPrivileges=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

Run it under a dedicated non-root user that owns the LocalExile folder and web data folder. Use a reverse proxy or SSH
tunnel for remote access. Create the administrator before starting the service:

```bash
sudo -u waypoint /opt/waypoint-web/Waypoint.Web user add admin --data /var/lib/waypoint-web
```

and pass the same `--data /var/lib/waypoint-web` to the unit.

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
- Destructive actions (Stop all, restore/delete backup, account changes) use one-time server-side confirmation tokens
  bound to user, action and target with a two-minute lifetime.
- Passwords are stored only as PBKDF2 hashes; audit and operation logs never contain passwords, tokens or secrets.
- The web host executes only the same adapter and `live.ps1` hooks as desktop Waypoint. It has no generic
  "read/write arbitrary file" or "run arbitrary command" endpoint; log downloads are limited to known log sources.
- Existing Waypoint rules remain: automatic backups before risky adapter operations, no in-place save overwrites,
  no automatic forced stop of the Gateway, one operation at a time per checkout. A cross-process checkout lock also
  prevents a running desktop Waypoint and `Waypoint.Web` from mutating the same checkout at once (read-only checks
  remain allowed).

## Build and test

```powershell
dotnet build src/Waypoint.Web/Waypoint.Web.csproj -c Release
dotnet test tests/Waypoint.Web.Tests/Waypoint.Web.Tests.csproj -c Release
```

Publish framework-dependent builds:

```powershell
dotnet publish src/Waypoint.Web -c Release -r win-x64 --self-contained false -o out/web-win
dotnet publish src/Waypoint.Web -c Release -r linux-x64 --self-contained false -o out/web-linux
```

Optional browser smoke test (Microsoft Edge or Chrome, Node.js 22+):

```powershell
$env:WAYPOINT_WEB_URL='http://127.0.0.1:8787'; $env:WAYPOINT_WEB_PASSWORD='<admin password>'
node tests/web-e2e.mjs
```

It signs in, checks Refresh/Blazor interactivity, visits the main pages, signs out and fails on browser exceptions.
`WAYPOINT_WEB_USER` (default `admin`) and `WAYPOINT_EDGE` (browser path) are optional env vars.

The published folder contains the executable (`.exe` on Windows), `wwwroot/css/app.css`,
`wwwroot/_framework/blazor.server.js` and `Waypoint.Web.staticwebassets.endpoints.json`.
