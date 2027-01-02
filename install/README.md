# Installing Ameto

Ameto ships **self-contained** (no runtime to install) with the Angular UI in it. Pick one of: **Windows service**, **Linux systemd service**,
or **Docker**. The server listens on **`http://localhost:5341`** by default and, on first
start, creates the account **`admin`** with a random password, which it writes to its log:
see [The first sign-in](#the-first-sign-in).

| Method | Folder | Best for |
|--------|--------|----------|
| Windows service | [`windows/`](windows/) | Windows hosts (GUI installer or script) |
| Linux systemd   | [`linux/`](linux/)   | Linux servers |
| Docker Compose  | [`docker/`](docker/) | Containers / any OS with Docker |

Full configuration reference: [`../docs/CONFIGURATION.md`](../docs/CONFIGURATION.md).

---

## Requirements

**Runtime (all methods):** none — what is published is self-contained. A 64-bit
host with a few hundred MB of RAM is enough to start; give it more for higher ingestion.

**To build from source** (needed unless you already have a published binary / image):

- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- [Node.js 22+ / npm 10+](https://nodejs.org/) — builds the Angular UI into `wwwroot`
- Docker method: Docker Engine 24+ with Compose v2 (BuildKit is on by default)
- Windows `.exe` installer only: [Inno Setup 6](https://jrsoftware.org/isdl.php) (`winget install JRSoftware.InnoSetup`)

Produce a published server folder (used by the Windows/Linux scripts):

```bash
# from the repo root — build the UI, then publish a self-contained server
cd client && npm ci && npx ng build --configuration production --output-path dist
# copy dist/browser/* into src/Ameto.Server/wwwroot, then:
cd .. && dotnet publish src/Ameto.Server -c Release -r <win-x64|linux-x64> \
    --self-contained true -p:PublishSingleFile=true -o publish
```

The output `publish/` folder contains `Ameto.Server[.exe]` + `wwwroot` — point the
installer scripts below at it.

> **Installed with `install.sh` or `install.ps1` of 1.1.0 or earlier?** Do not uninstall with that script: on Linux it
> deletes the data before it asks. Read [Installed with an older script](#installed-with-an-older-script) first.

---

## Windows

### Option A — GUI installer (`.exe`)

Build the installer (requires Inno Setup), then run it:

```powershell
cd install\windows
.\build-installer.ps1 -Version 1.0.0 -Arch x64      # builds UI + server + Output\ameto-1.0.0-setup-x64.exe
.\Output\ameto-1.0.0-setup-x64.exe                  # run the installer (elevates for the service)
```

Installs the **`Ameto`** Windows service to `C:\Program Files\Ameto`, data under
`C:\ProgramData\Ameto`, config at `C:\Program Files\Ameto\config.yml`.
The uninstaller names the data folder and deletes it only on a Yes; a silent uninstall keeps it.
Where the `Ameto` service already runs from another folder, as after `install.ps1 -InstallDir`, setup offers that one,
and an update from **Settings → Updates** goes there. `config.yml` and the data stay as they are.
`-SkipClient` reuses an already-built `wwwroot` (faster when only the backend changed).

In the install folder, `Ameto.Server.exe` is a small launcher, and the server it starts is in `program-a` or `program-b`
below it. An upgrade fills the folder that is not in use while the old server runs, and then replaces the launcher, in
one step. So an upgrade that is cut short, by a full disk, a file that is held or a kill of setup, leaves one whole
version, as a rule the old one, and never files of both. If the service does not run after it, start it, or run setup
again. Setup that cannot read `Ameto.Server.exe`, because another program holds it, changes nothing and says so. The
folder of the old version is removed when the new one runs; for the time of the upgrade it takes about 130 MB more. Where
the service does not start, setup tries it four times, and then says so and ends with exit code 10: the new version is
installed, the folder of the old one stays until the next setup, and the server is down until you start it. A file of
your own belongs beside `config.yml`, not into these two folders.

**Windows Server 2016?** Take `setup.exe` rather than the zip. The server in the zip is one file, and Windows before 10
version 1803 cannot map the parts of it: there the process holds a copy of each, about 60 MB in all.

### Option B — script (register a published binary as a service)

From an **elevated PowerShell 7**, against a `publish/` folder (see Requirements):

```powershell
cd install\windows
.\install.ps1 -BinaryPath ..\..\publish\Ameto.Server.exe
# options: -HttpPort 5341  -DataDirectory C:\ProgramData\Ameto\data  -InstallDir 'C:\Program Files\Ameto'
# uninstall (asks before it deletes the data):
.\install.ps1 -Uninstall
```

`Ameto.Server.exe` of the release zip is the whole server in one file: it runs from any folder, and the script has one
file to replace. An update from **Settings → Updates** runs `setup.exe` over such an install too, and it has the two
folders of Option A from then on.

What an upgrade and an uninstall do with the data: [below](#upgrade-uninstall-and-the-data-installsh-and-installps1).

**Manage:** `Get-Service Ameto` · `Restart-Service Ameto` · `Stop-Service Ameto` ·
logs go to `logs\` in the data directory, warnings and errors also to the Windows Event Log.

---

## Linux (systemd)

Against a published Linux binary (see Requirements). The installer creates an
`ameto` system user, installs to `/opt/ameto`, data in `/var/lib/ameto/data`, and
registers/starts a hardened systemd unit:

```bash
cd install/linux
sudo ./install.sh --binary /path/to/publish/Ameto.Server
# options: --port 5341  --data /var/lib/ameto/data  --install-dir /opt/ameto
# uninstall (asks before it deletes the data); the script is also kept in /opt/ameto:
sudo ./install.sh --uninstall
```

**Manage:**

```bash
systemctl status ameto
journalctl -u ameto -f          # follow logs
systemctl restart ameto
```

Config lives at `/opt/ameto/config.yml` (preserved across re-installs).

`config.yml` and the data directory can be read by the user and the group of the service alone, `ameto` unless you set
others. `install.sh` sets this on a new install and on an upgrade; look into them with `sudo`. In a directory that holds more than Ameto, such as `/srv`,
only the files of the server are closed. A `config.yml` that is a link to a file outside `/opt/ameto` keeps the owner and the
rights it has: the user of the service has to be able to read it.

---

## Upgrade, uninstall and the data (`install.sh` and `install.ps1`)

**Run over an install that is there, the script upgrades it.** `config.yml` stays as it is and the server goes on with
the data where it is. `--port` (`-HttpPort`) changes the port. `--data` (`-DataDirectory`) naming another directory
than the one in use is refused before anything is changed, and the script prints the commands that move the data there.
Move it with them and run the script again.

**An upgrade that does not come to its end leaves the version that was there.** On a full disk, a file that cannot be
replaced, Ctrl-C or a lost connection the script puts the program, `config.yml` and the service back as they were, and a
server that ran runs again. After a power cut, or when the script itself was killed, run it again.

**On Linux the unit file is written anew, and your lines in it are taken over:** every setting that the script itself does
not write (`MemoryMax`, `LimitNOFILE`, `EnvironmentFile`), every `Environment=`, the other directories in `ReadWritePaths=`,
your `AmbientCapabilities=`, and the arguments after the program in `ExecStart`. Where you changed a line of the script's own, such as `RestartSec`, the script's stands: it names your line
and keeps your file as `/etc/systemd/system/ameto.service.old`. Put such a line into a drop-in
(`sudo systemctl edit ameto`), which no upgrade touches. On Windows the arguments and the environment of the service stay.

**`config.yml` has to have `Ameto:` once, on a line of its own, with its keys indented under it,** as in the file that
ships. In another form of YAML, such as `Ameto: { HttpPort: 5341 }`, the script does not read it, and changes nothing.

**`--uninstall` (`-Uninstall`) names the data directory and deletes it only after you type `yes`.** Any other answer
keeps it, and so does a run without a terminal. The data stays where it is, `config.yml` stays with it and names its
directory, the script prints both, and a later install goes on with them. Where nothing is in that directory at the time,
as of a disk that is not mounted, the script says so, and `config.yml` stays as well.

**What else is in the program directory stays too.** On Linux the script removes the files of the release from
`/opt/ameto` and names what it leaves there, such as a certificate or a backup. On Windows it leaves the whole directory.

**Several installs on one machine** have a name and a directory each: `--service NAME --install-dir DIR`
(`-ServiceName`, `-InstallDir`), for an uninstall as well. The program and the data that another Ameto service uses are
never touched, and two services cannot share one data directory.

**A service that starts the server through another program,** such as `/bin/sh -c`, `nice` or NSSM, is one the scripts see
and do not upgrade or uninstall: let `ExecStart=`, on Windows the command line of the service, begin with `Ameto.Server`. Nor do
they install over its program, and while there is such a service an uninstall of another one deletes no data, for where
this one has its own may be written nowhere. The same holds for the program of a server that somebody started by hand.

**Which directory that is** stands in `DataDirectory` of `config.yml`. `Ameto__DataDirectory` in the environment of the
service goes before it, and `--Ameto:DataDirectory=` in the arguments of the service before both. A relative one counts from `/opt/ameto` on
Linux, and from `C:\Windows\System32` for a Windows service.

### Installed with an older script

The scripts of 1.1.0 and earlier printed the port and the data directory you gave them, but the server used neither.

| | Linux | Windows, `install.ps1` |
|---|---|---|
| The server listens on | 5341 | 5341 |
| The data is in | `/opt/ameto/data` | `C:\Windows\System32\data` |
| What the old uninstall does | **Deletes the data, whatever you answer** | Names a wrong directory and leaves the data |

If you changed `config.yml` since, what it says holds. So:

- **To upgrade,** run the new script over the install, or update from **Settings → Updates**. The data stays where it is.
- **To uninstall,** use the script of 1.1.1 or later: from a release archive, or on Linux `/opt/ameto/install.sh` **once
  the install has been upgraded**. Before that the file there is the old one.
- **To move the data** to `/var/lib/ameto/data` or `C:\ProgramData\Ameto\data`, run the new script with `--data`
  (`-DataDirectory`) and follow the commands it prints.

**`setup.exe`** uses the port and the folder chosen in it on a first install, and always did. Two things were wrong in
1.1.0 and earlier. Installed again after its own uninstall, it went on with the port and the folder in the `config.yml`
that was left, whatever the wizard was told. And where that file named another folder than the wizard, the uninstaller
offered to delete the wrong one. Since 1.1.1 the wizard shows the port and the folder the server uses, and the
uninstaller names that folder: from the environment of the service, else from `config.yml`. After it `config.yml` names
that folder and the port, and a later installation goes on with them. Setup that does not come to its end, as on a file it
cannot replace, starts the service again. Up to 1.1.1 run it once more then, for some files may be of the new version
already; since 1.1.2 the old version is there whole.

---

## Docker

Uses [`docker/docker-compose.example.yml`](docker/docker-compose.example.yml), which
documents **every** configuration option as an environment variable.

```bash
# copy the example, adjust, and start (builds the image from source by default)
cp install/docker/docker-compose.example.yml docker-compose.yml
docker compose up -d --build
```

Or run the example directly from the repo:

```bash
docker compose -f install/docker/docker-compose.example.yml up -d --build
```

- Data persists in the `ameto-data` volume (log/metric/trace segments + `Ameto.db`).
- To consume a **pre-built** image instead of building, set `image:` to your registry
  tag (e.g. `ghcr.io/…/ameto:latest`) and delete the `build:` block — see the comments
  in the example file.
- `mem_limit` matters: .NET sizes its heap to it and `RamTargetPercent` is measured
  against the container, not the host.

- **Update from the page:** with the Watchtower service of the example file, **Settings → Updates**
  replaces the container on a click — see [Updating a Docker install](../docs/CONFIGURATION.md#updating-a-docker-install).

**Manage:** `docker compose logs -f ameto` · `docker compose restart ameto` ·
`docker compose down` (keeps the volume).

---

## Limiting CPU and memory (Windows service and systemd)

Open the `config.yml` of the install — `C:\Program Files\Ameto\config.yml` or
`/opt/ameto/config.yml` — set the limits under `Ameto:`, and restart the service:

```yaml
Ameto:
  Limits:
    CpuCores: 4      # logical processors; 0 = no limit
    MemoryMB: 2048   # megabytes, 512 or more; 0 = no limit
```

An upgrade keeps your `config.yml`, so an older one has no `Limits:` block: add it by hand.
In Docker these are ignored — use `cpus` and `mem_limit` in the compose file. What each limit
does on Windows and on Linux: [docs/CONFIGURATION.md](../docs/CONFIGURATION.md#limits-ametolimits).

---

## The first sign-in

The first start on an empty data directory creates the account `admin` with a random password, and
writes it once to the log, in a line with `RANDOM password`:

| Install | Where to find it |
|---------|------------------|
| Windows, `setup.exe` | The last page of the installer names the file. In PowerShell:<br>`Select-String 'RANDOM password' 'C:\ProgramData\Ameto\data\logs\ameto-*.log'` |
| Windows, `install.ps1` | The script prints the command as it ends |
| Linux (systemd) | `sudo journalctl -u ameto \| grep 'RANDOM password' \| tail -n 1` |
| Docker | `docker logs ameto 2>&1 \| grep 'RANDOM password'` |
| Run by hand | The console it runs in |

On every one of them the line is also in `logs/ameto-YYYYMMDD.log` under the data directory, for 7
days. In Docker that is where to look once the container has been replaced:
`docker exec ameto sh -c "grep -h 'RANDOM password' /data/logs/ameto-*.log"`.

Sign in and change the password under **Settings → Users**. To choose it yourself, set
`Ameto:Auth:AdminPassword` (in the environment `Ameto__Auth__AdminPassword`) before the first
start; later it changes nothing.

**Installing over an existing install** creates no account and no password: sign in as before. Only
where no local account is left, as when everybody signs in through OAuth and `admin` was deleted, does
the next start of the server make `admin` again, with a new random password in the log.
Installs of early versions may still have `admin` / `123123`. The server warns of it in its log at
every start: change that password now.

---

## After install — send data

1. Open `http://localhost:5341`, sign in as `admin` ([where the password is](#the-first-sign-in)),
   **change the password**.
2. Create an API key under **Settings → API Keys**.
3. Point your logs/traces/metrics at the server:
   - **Serilog:** `WriteTo.Ameto("http://localhost:5341", apiKey: "…")` (or any Seq sink — the CLEF endpoint is Seq-compatible).
   - **OpenTelemetry:** OTLP exporter → `http://localhost:5341/otlp/v1/{logs,traces,metrics}`.

   If you set `BasePath` to host the server under a URL prefix, every address above gains that
   prefix when reached through the reverse proxy — the UI, `/api/events`, `/otlp/v1/*` and
   `/health`. Senders that talk to the server directly are unaffected: the un-prefixed paths
   keep answering. See [docs/CONFIGURATION.md](../docs/CONFIGURATION.md#serving-under-a-url-prefix).

See [`../README.md`](../README.md) and [`../docs/API.md`](../docs/API.md) for details.
