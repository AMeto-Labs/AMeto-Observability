## Upgrading from 1.1.1 or earlier

**Windows, `setup.exe`: about 60 MB less memory on Windows Server 2016** and on Windows 10 before version 1803. The notes of
1.1.1 promised 65 MB less on Windows, and these systems did not get it: they cannot map the parts of a program that is one
file, so the server went on holding a copy of each. Now setup installs an ordinary folder of files, which every Windows
maps. Measured on a Windows Server 2016 host, a server at rest: 106 MB of private memory as one file, 43 MB as a folder.

- `Ameto.Server.exe` in the install folder is a small launcher now, and the server is in `program-a` or `program-b` below it.
  `config.yml`, the data, the port and the service stay as they are.
- An upgrade that is cut short, by a full disk, a file that is held or a kill of setup, leaves one whole version and never
  files of both. During an upgrade the install folder takes about 130 MB more.
- An update from **Settings → Updates** that setup gives up, as on a full disk, says so on the page, and the button can be
  pressed again.
- The Windows zip, Linux and Docker are as they were. On Windows Server 2016 take `setup.exe` rather than the zip.

## Upgrading from 1.1.0 or earlier

**What each role may do is one table:**
[docs/ROLES.md](https://github.com/AMeto-Labs/AMeto-Observability/blob/main/docs/ROLES.md). After the upgrade

- a **viewer** has no Settings and no server state;
- a **manager** has no AI / MCP administration and does not read the retention policy or the storage limit.

A script that reads `GET /api/diagnostics` or `GET /api/replication/nodes` needs a manager's account, and one that reads
`GET /api/retention`, `GET /api/storage-limit` or `/api/mcp` an administrator's.

**API keys:** a manager gives keys within their own view scopes, and a key that covers more is an administrator's to change
or delete. Keys that exist go on working with the rights they have, so look through **Settings → API Keys** after the
upgrade: the list says who made each key and what it covers.

**AI endpoint:** `/mcp` answers `503` while the server cannot read the secret its masking tokens are made with, as after a
change of the master key. If your AI clients get a `503` after the upgrade, **Settings → AI / MCP** says why and what
helps: the old master key, or a new secret, which changes every token.

**Installed on Linux with `install.sh`? Do not uninstall with the script of 1.1.0 or earlier: it deletes the data even if
you answer N.** That script also ignored `--port` and `--data`: the server listens on 5341 and its data is in
`/opt/ameto/data`, whatever the script printed.

- To uninstall, use the `install.sh` of this release. It names the directory the server really uses and deletes it only
  after you type `yes`.
- To upgrade, run it over the install. The data stays where it is, and `/opt/ameto/install.sh` becomes the new script;
  an update from **Settings → Updates** replaces it too.
- It writes the unit file anew and takes your lines in it over: limits, `Environment=`, arguments in `ExecStart`. Where
  you changed a line of its own, such as `RestartSec`, it says so and keeps your file as `ameto.service.old`.
- `install.sh` leaves `config.yml` and the data directory readable by the user and the group of the service alone
  (`ameto`), on an upgrade too. A backup or a script that reads them as another user needs that group.

**Installed on Windows with `install.ps1`?** That script ignored `-HttpPort` and `-DataDirectory` the same way, and the
data is in `C:\Windows\System32\data`. Its uninstall names another directory and leaves the data where it is.

How to move the data to a better place:
[install guide](https://github.com/AMeto-Labs/AMeto-Observability/blob/main/install/README.md#installed-with-an-older-script).

**Alert channels:** nothing is sent to a channel with a secret the server cannot read, as after a change of the master
key. That is a token, an address, a password, a webhook's header or a secret of an HTTP flow, also one that the receiver
does not need. The Alerts page says so on each such rule, and a warning at the start names them: start the server with the
old master key, or enter the secret again in the rule. Saving a rule keeps what was not entered again.

Did the master key change on 1.1.0 or earlier, and was a rule saved or switched on or off after it? Look through the
channels of that rule, add the ones that are missing and enter the secrets again. They are no longer stored: nothing marks
them, and the old master key does not bring them back.

**The server takes less memory, and its program file is twice as large:** about 130 MB less on Linux and 65 MB less on
Windows (on Server 2016 and on Windows 10 before version 1803 only since 1.1.2, see above), for a file of 114 and 119 MB
instead of 56. The downloads are no larger, and the Docker image is as it was. On Linux an update from 1.1.0 or earlier
through **Settings → Updates** needs about 300 MB free for it, in `/tmp` and the install folder together. With less it
fails with `No space left on device`: the server goes on running, perhaps with the pages of the new version, until you
make room and press the button again. Since 1.1.1 an update looks for the room first, and one that fails changes nothing.

## Upgrading from 1.0.7.179 or earlier

**Traces recorded by those releases are set aside, not read or converted**: trace files have a new format. The first
start after the upgrade renames each older one to `*.old` and leaves it on disk. The trace list, searches, statistics,
the service map and alert rules over traces start empty and fill as new spans arrive, and a log event from before the
upgrade no longer opens its trace.

**Alert rules over traces:** until its window lies wholly after the upgrade, a rule sees only the spans that came since.
A rule on too few spans fires and stays firing until enough have come, at most for one window, with the repeats and the
escalation it is set to send. A rule that was firing on too many may send `resolved` although nothing got better. A
latency or error-rate rule saved before TraceQL measures reads 0 for a service that has sent nothing since.

Retention removes each such file when the period of its own spans has passed (14 days unless changed); until then a
rollback to the earlier release reads it again once the ending `.old` is taken off. The settings of the earlier trace
files (`Traces:IndexEnabled`, `IndexBackfill`, `SegmentFormatV4`, `StreamingCompaction`, `MergeBudgetBytes`,
`CompactionMinAge`) are no longer read; a server that still has them starts and names them in a Warning. Logs, metrics
and accounts are not affected. The details and the steps of a rollback:
[docs/CONFIGURATION.md](https://github.com/AMeto-Labs/AMeto-Observability/blob/main/docs/CONFIGURATION.md), "Span segments (`traces/*.trc`), v2 to v4 → v5".

## Upgrading from 1.0.7.161 or earlier

Log segments have a new format (v8). Log files written by those releases are **set aside and written again in the
background**: the first start after the upgrade renames each older log segment to `*.seg.old`, and the server then
writes them as v8 one at a time, the newest first. The events of a file are back in searches, counts and alert rules
once that file is done; the old file is kept as `*.seg.migrated` for 7 days, for a rollback to the earlier release.
`Ameto:LogMigration:Enabled: false` turns this off. Metrics, settings and accounts are not affected. A
cluster is upgraded as a whole. The details and the steps of a rollback:
[docs/CONFIGURATION.md](https://github.com/AMeto-Labs/AMeto-Observability/blob/main/docs/CONFIGURATION.md), "Log segments (`*.seg`), v7 → v8".

**Already on 1.0.7.162 or later:** the files that upgrade set aside as `*.seg.old` are written again now, the same way.

## Install

Self-contained binaries — **no runtime to install**. The server listens on
**http://localhost:5341** and, on the first start of a new install, creates the account **`admin`** with a random
password. It is in the log of that start, in a line with `RANDOM password`:

- Windows, `setup.exe`: `Select-String 'RANDOM password' 'C:\ProgramData\Ameto\data\logs\ameto-*.log'`
- Windows, `install.ps1` from the zip: the script prints the command as it ends
- Linux: `sudo journalctl -u ameto | grep 'RANDOM password' | tail -n 1`
- Docker: `docker logs ameto 2>&1 | grep 'RANDOM password'`
- run by hand: in the console

An upgrade makes no password: sign in as before. If `admin` still has the old default `123123`, change it now.

> Verify a download (optional): `sha256sum -c SHA256SUMS.txt`
> (Windows installers: `sha256sum -c SHA256SUMS-win-installer.txt`.)

### Windows — installer (recommended)

1. Download **`ameto-__VERSION__-setup-x64.exe`** (32-bit host: `ameto-__VERSION__-setup-x86.exe`).
2. Run it — it elevates and installs the **`Ameto`** Windows service
   (app in `C:\Program Files\Ameto`, data in `C:\ProgramData\Ameto`).
3. Open <http://localhost:5341>.

Manage: `Restart-Service Ameto` · `Stop-Service Ameto`

### Windows — portable (zip)

```powershell
Expand-Archive ameto-__VERSION__-win-x64.zip -DestinationPath ameto
cd ameto
# register as a service (from an elevated PowerShell 7):
.\install.ps1 -BinaryPath .\Ameto.Server.exe
# options: -HttpPort 5341  -DataDirectory C:\ProgramData\Ameto\data
# …or just run it in the foreground:
.\Ameto.Server.exe
```

### Linux (systemd)

```bash
mkdir ameto && tar -xzf ameto-__VERSION__-linux-x64.tar.gz -C ameto && cd ameto
# creates user `ameto`, installs to /opt/ameto, data in /var/lib/ameto/data, starts the service:
sudo ./install.sh --binary ./Ameto.Server
# options: --port 5341  --data /var/lib/ameto/data
systemctl status ameto
journalctl -u ameto -f
```

### Docker

```bash
docker run -d --name ameto -p 5341:5341 -v ameto-data:/data \
  ghcr.io/ameto-labs/ameto:__VERSION__
```

The `__VERSION__` image is pushed to GHCR by the same release workflow (`:latest`
points at it too). `install/docker/docker-compose.example.yml` documents every
configuration option.

### After install — send data

1. Open <http://localhost:5341>, sign in as `admin` with the password from the log, **change it** under **Settings → Users**.
2. Create an API key under **Settings → API Keys**.
3. Point your telemetry at the server — Serilog / Seq sink → `http://localhost:5341`,
   or OpenTelemetry OTLP → `http://localhost:5341/otlp/v1/{logs,traces,metrics}`.

Full docs: [install guide](https://github.com/AMeto-Labs/AMeto-Observability/blob/main/install/README.md) ·
[configuration](https://github.com/AMeto-Labs/AMeto-Observability/blob/main/docs/CONFIGURATION.md)

---
