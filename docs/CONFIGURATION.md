# Configuration Reference

All settings live in `config.yml` (next to the server binary; `src/Ameto.Server/config.yml`
when running from source) under the `Ameto` key.

Precedence (later wins): **`config.yml` → environment variables → CLI args**.
Environment variables use `__` as the hierarchy separator:

```bash
Ameto__DataDirectory=/mnt/logs Ameto__HttpPort=5342 ./Ameto.Server
```

---

## Server options

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `NodeId` | uint | `0` | Node identifier. Must be unique per node in a multi-node setup. |
| `DataDirectory` | string | `"data"` | Root directory for WAL files, cold segments, the auth/retention SQLite database (`Ameto.db`), and the log counts summaries (`counts.db`, derived from the segments and rebuilt by a background pass if deleted). |
| `HttpPort` | int | `5341` | Kestrel listen port (serves the API, SSE, OTLP, and the SPA). |
| `BasePath` | string | `""` | URL prefix the whole server is served under, e.g. `"/ameto"`, for hosting behind a reverse proxy at `https://host/ameto`. Empty = served at `/`. Applied at runtime, so one build works under any prefix — see [Serving under a URL prefix](#serving-under-a-url-prefix). |
| `SslCertPath` | string | `""` | Path to a `.pfx` TLS certificate. Empty = plain HTTP. |
| `SslCertPassword` | string | `""` | Password for the `.pfx` certificate. |
| `TrustForwardedHeaders` | bool | `false` | Trust `X-Forwarded-Proto/Host/For` from a reverse proxy that terminates TLS. Required for correct OAuth redirect URIs behind nginx/traefik. Enable only when the server is reachable exclusively through the proxy. |
| `KnownProxies` | string[] | `[]` | IPs of the reverse proxies whose forwarded headers are trusted, or their networks (`"172.18.0.0/16"`). Empty trusts any source and logs a startup warning — list your proxy here whenever `TrustForwardedHeaders` is on. An entry that is neither an IP nor a network, a host name for instance, is ignored and named in a startup warning; when no other entry is left, no source is trusted. One value in place of a list is read as its entries, separated by commas: `Ameto__KnownProxies=172.18.0.2,10.0.0.0/8`. Quote IPv6 addresses (`"::1"`). |
| `RamTargetPercent` | int | `85` | When RAM load exceeds this, the hot tier is flushed to disk to release the write buffer. A share of the container's memory limit or of [`Limits:MemoryMB`](#limits-ametolimits) where there is one, else of the whole machine. |

---

## Limits (`Ameto:Limits`)

How much of the machine the server may take when it is installed as a **Windows service** or a **Linux systemd service**. Both are off by default. They are read once at startup, so restart the service after a change; the `Limits:` line in the startup log says what is in effect, and a warning beside it names a value that could not be applied as written. A value that is not a whole number (`2GB`) stops the server at startup, as in every numeric setting.

```yaml
Ameto:
  Limits:
    CpuCores: 4      # logical processors
    MemoryMB: 2048   # 2 GB
```

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `CpuCores` | int | `0` | Logical processors the server may run on, counted as Task Manager and `nproc` count them. `0`, or a number no smaller than the machine has, is no limit. The process is **bound** to that many processors, the lowest-numbered of those it may already use, so it cannot take more whatever it is doing; searches, flushes and pools are sized for them as well. With hyper-threading two logical processors are usually one physical core. |
| `MemoryMB` | int | `0` | Memory the server may use, in **megabytes**. `0`, or a number no smaller than the machine has, is no limit. The least is `512`; a smaller number is raised to it with a warning. |

**What `MemoryMB` does.** 75 % of it becomes the hard limit of the managed heap — the share .NET takes of a container's limit — and every buffer and cache is sized as in a container with that much memory. `RamTargetPercent` and the *System RAM* figure in the diagnostics are then a share of this limit, not of the machine. **Set `RamTargetPercent` to 75–85 with it:** some installers wrote `99` into `config.yml`, and at 99 the server frees memory only when it is already at the limit. Beyond that the two systems differ:

- **Windows** also caps the process's working set, so it never holds more physical memory than this. Memory past the cap goes to the page file: the server gets slower, it is not stopped.
- **Linux** does not let an unprivileged service cap itself. The server keeps itself to the limit, but the kernel does not enforce it. For a limit it does enforce, add one to the unit with `sudo systemctl edit ameto`, somewhat above `MemoryMB` — at that one the kernel stops the process, and systemd starts it again:

  ```ini
  [Service]
  MemoryMax=2560M
  ```

Memory-mapped data files that the operating system keeps in memory because there is room for them are not counted on Linux: they are given back as soon as anything needs the space.

**In a container both are ignored**, with a warning if they are set. Limit the container instead: `--cpus` and `--memory`, or `cpus` and `mem_limit` in a compose file.

The 32-bit Windows build has no heap limit to set, so there `MemoryMB` sizes the buffers and caps the working set only.

---

## Serving under a URL prefix

To host Ameto at `https://logs.example.com/ameto` rather than at the root of a host, set:

```yaml
Ameto:
  BasePath: "/ameto"
```

`ameto`, `/ameto` and `/ameto/` all mean the same thing. The value is read once at startup, so
changing it needs a restart. A value that cannot be a path prefix — a whole URL, a query string,
a `..` segment — stops the server at startup with a message naming the setting, rather than
half-configuring a pipeline that then serves the UI from the wrong place.

The prefix is applied at **runtime**, not at build time: the SPA's `<base href>` is rewritten as
`index.html` is served. One build and one container image therefore work under any prefix, and
the Windows installer and the Docker image of the same version no longer disagree about where
they are hosted.

### The proxy must pass the prefix through

This is the one thing that has to be right. In nginx that means `proxy_pass` with **no trailing
slash** and no URI part:

```nginx
# Bare /ameto does not match `location /ameto/`, so send it to the canonical form.
location = /ameto { return 301 /ameto/; }

location /ameto/ {
    proxy_pass http://127.0.0.1:5341;      # NO trailing slash — the prefix reaches the server
    proxy_http_version 1.1;

    proxy_set_header Host              $host;
    proxy_set_header X-Real-IP         $remote_addr;
    proxy_set_header X-Forwarded-For   $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Host  $host;
    proxy_set_header X-Forwarded-Proto $scheme;

    # Ameto streams the live tail over SSE. Without this, nginx buffers the response and the
    # tail looks frozen, then arrives in bursts.
    proxy_buffering off;
    proxy_read_timeout 900;

    # Ingest batches are up to 4 MB (Ameto:Ingestion:MaxBatchBytes). nginx defaults to 1 MB and
    # answers 413, which a client then has to split (Serilog.Sinks.Ameto halves the request and
    # tries again, paying for the wasted upload each time) — and some clients drop the batch on it.
    client_max_body_size 8m;
    proxy_request_buffering off;   # stream large batches rather than spooling them to disk
}
```

Add `TrustForwardedHeaders: true` with your proxy's IP in `KnownProxies` so the server builds
links and OAuth redirects with the public scheme and host rather than Kestrel's own.

A trailing slash on `proxy_pass` (`proxy_pass http://127.0.0.1:5341/;`) **strips** the prefix
instead. The UI, the API, SSE and ingest all still work that way — the `<base href>` comes from
configuration, not from the request — but everything the server *generates* loses the prefix,
because the request no longer carries it:

* the OAuth `redirect_uri` sent to Google/Microsoft, so sign-in fails at the provider;
* the post-sign-in redirects, which land outside the app and discard the freshly issued token;
* the `Location` header on `POST /api/alerts` and `POST /api/alerts/maintenance`.

If you only use local username/password sign-in, a stripping proxy is a workable setup. If you
use OAuth, pass the prefix through.

`X-Forwarded-Prefix` is deliberately **not** honoured. With `TrustForwardedHeaders` on and no
`KnownProxies`, any client could set it — and a path base of `//evil.com` is a valid one, which
would turn the post-sign-in redirect into a token handed to another host.

### What changes for callers

Nothing is moved; an address is added. `UsePathBase` strips the prefix when it is present and
passes every other request through untouched, so **every endpoint answers both at the root and
under the prefix**. That is what lets the container health check and any agent already pointed at
the bare address survive the change with no coordination — the upgrade is safe to do first and
reconfigure afterwards.

The consequence to be clear about: the prefix is **not an access boundary**. With
`BasePath: "/ameto"` set, `POST /api/auth/login` is still fully live at the origin root. If you
need the prefix to actually restrict what is reachable, enforce that at the proxy.

Callers that reach Kestrel directly (agents on the same host, the container health check) need no
change. Callers that go through a proxy scoped to the prefix must use it:

| | direct | through the proxy |
|---|---|---|
| UI | `http://host:5341/` | `https://host/ameto/` |
| Logs (CLEF) | `http://host:5341/api/events` | `https://host/ameto/api/events` |
| OTLP logs / traces / metrics | `http://host:5341/otlp/v1/…` | `https://host/ameto/otlp/v1/…` |
| Health | `http://host:5341/health` | `https://host/ameto/health` |
| OAuth callback to register | — | `https://host/ameto/api/auth/oauth/{provider}/callback` |

Replication `LocalAddress` and `SeedNodes` may carry a peer's prefix
(`http://node1:5341/ameto`), with or without a trailing slash.

---

## Sign-in providers (`Ameto:Auth`)

Local username/password login is on by default. Google / Microsoft OAuth buttons appear on the login page as soon as the matching credentials are set (empty = provider disabled). Secrets are best passed via environment variables rather than `config.yml`.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `LocalEnabled` | bool | `true` | Allow local username/password login. |
| `Google:ClientId` / `Google:ClientSecret` | string | `""` | OAuth client (Google Cloud Console → Credentials → *Web application*). Redirect URI to register: `https://<host><BasePath>/api/auth/oauth/google/callback` — Google requires **https** for any non-localhost host. |
| `Microsoft:ClientId` / `Microsoft:ClientSecret` | string | `""` | Azure AD app registration. Redirect URI: `https://<host><BasePath>/api/auth/oauth/microsoft/callback`. |
| `Microsoft:TenantId` | string | `""` | **Required** for Microsoft sign-in: your Entra tenant id. Blank or a tenant-agnostic value (`common` / `organizations` / `consumers`) leaves the provider disabled unless `AllowMultiTenant` is set — see below. |
| `Microsoft:AllowMultiTenant` | bool | `false` | Accept a tenant-agnostic endpoint anyway. |

Who may sign in is controlled in **Settings → Users**: add an OAuth user by exact e-mail, or a per-domain rule ("anyone `@your-company.com` via google gets role X"). Unknown e-mails are rejected. Changing `Auth` settings requires a server restart (auth handlers are registered at startup).

### Why the tenant id is required

Sign-in is matched on the e-mail address the provider asserts, so that address has to be one only the right directory can claim. A tenant-scoped endpoint gives that: the claim can only come from the tenant you named. A tenant-agnostic one does not — anyone may register an Entra tenant and set any address on a user in it, including one already on your allowlist. Ameto therefore refuses to register the Microsoft provider unless you pin `TenantId` (or explicitly opt in with `AllowMultiTenant`), and logs an error at startup explaining the missing sign-in button.

Two further checks apply regardless: Google sign-ins must carry `email_verified`, and every OAuth account is bound to the provider's immutable subject id on first sign-in — after which a different identity asserting the same address is refused.

**One gap remains if you set `AllowMultiTenant`.** Subject binding protects an account only once it is bound, and binding happens at the *first* sign-in. So an entry you add ahead of time — the usual "add the new hire to the allowlist, they join next week" flow — belongs to whoever signs in as that address first. With the tenant pinned that can only be someone from your directory; with `AllowMultiTenant` it can be anyone who asserts the address from any tenant. The binding is recorded in the log at `Information` ("bound to subject … on first sign-in"), which is the only signal distinguishing that from a normal sign-in, so if you run multi-tenant, watch that line. Prefer pinning the tenant and adding allowlist entries close to when they will be used.

### How long a sign-in lasts

A sign-in lasts 30 days from its last use. Every refresh of the 15-minute access token extends it, so anyone who opens Ameto at least once a month never signs in again. The session is an HttpOnly cookie, replaced on every refresh. If an older copy of the cookie is used, the session ends for everyone holding it.

To stop someone's access, use **Settings → Users → user**. *Block user* ends every session at once, open tabs and live tails included, and refuses sign-in until unblocked. *Sign out everywhere* ends the sessions without blocking. Deleting an OAuth user does not keep them out if a domain rule matches their address: the rule provisions them again at their next sign-in. Block them instead.

For Google and Microsoft accounts, Ameto also asks the provider about the account at most once an hour. The sign-in requests offline access, and the provider's refresh token is stored encrypted with the master key (`Ameto:MasterKey`, otherwise `secret.key` in the data directory). When the provider refuses because the account was disabled, deleted or had its sessions revoked, every Ameto session of that account ends. When the provider cannot be reached, sessions continue for at most 24 hours since its last confirmation.

Google sends a refresh token only with the consent screen. If none is on file, Ameto shows that screen once.

Deleting `jwt-secret.bin` from the data directory signs everyone out.

---

## Hot-tier options (`Ameto:HotTier`)

The hot tier is the in-RAM write buffer; it is flushed to a compressed cold segment on size, age, or memory pressure.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `MaxSizeBytes` | long | `67108864` (64 MB) | Flush is triggered when the hot tier reaches this size. Smaller tiers = smaller frozen tiers held while flushing, so the parallel-flush backlog can be deeper for the same RAM ceiling. The size is the tier's payload: the events' properties and their CLEF exceptions together (an exception is kept as the msgpack it arrived in, in an arena of the tier's own, and counts here like the properties). For the exceptions the figure is a hard bound, as it is for the text below: a tier holding this much of properties and exceptions takes no exception-bearing event more — the event waits for the swap, or spills — where the properties alone may run on into the slack of the chunk they are in (8 MB). It bounds the text the tier's events carry of their own as well — a template or a service the intern pool did not take (past its budget or its request's share of it, or longer than it takes), which the tier keeps on the managed heap as one string an event, counted as the heap holds it (two bytes a character): a tier holding this much of that — or 6 % of the managed-heap limit where that is less, and then never under 8 MB — is swapped as a full one. That is 18 MB in a 512 MB container with its heap at 60 %, where a tier whose events bring such text is swapped sooner than its size says (more and smaller segments, an earlier spill); a tier as it ships keeps its 64 MB from a heap limit of 1 067 MB up, and traffic whose templates the pool holds brings no such text at all. An empty tier takes an event whatever its text, so an event with more of it than the bound is written, a tier to itself. The startup line `Flush budgets:` prints the bound after the tier's size, as `MB of its events' own text`. (A tier a restart reads a write-ahead log or a spill file into is bounded by that log, not by this: a log written under a larger bound is read whole.) And the frozen tiers waiting for their flush hold no more of that text than a budget of its own: the part of the managed index-build share the concurrent flushes leave unused, at least as many tiers' worth of it as flushes run at once (`FlushConcurrency`'s width) and at most as many as there are flush slots — 52 MB on the 512 MB stand with its 16 MB tier, three tiers' worth, and 18 MB, one tier's, in the 512 MB container above; the same line prints it as `frozen text≤`. A tier that would take them past it waits for a flush as for a free slot — its events spill (`SpillEnabled`) or wait in their requests — unless no frozen tier holds any, so one always can (a tier whose events brought more than the budget alone), and the final flush at shutdown takes no notice of it. A spilled block's despill counts its tier's text against the same budget: a block that would take the frozen tiers past it waits in its file — not as a failure — until a flush gives text back. Outside it is only a tier kept in memory, served, until shutdown with no flush to come — a swapped tier whose flush failed and whose retry could not start (out of memory), or a despilled one whose block's completion marker could not be removed after its despill failed: at most one such tier at a time, swapped and despilled together; past it a tier is let go, its events unserved until the next start reads them back from disk (its WAL, or its spill file and levels). Its text lives on the managed heap, which the frozen-tier budget does not count, and its tier's native memory is outside `MemoryBudgets`' native share: at most one tier's worth (`MaxSizeBytes`) beyond the flush slots'. |
| `MaxAge` | TimeSpan | `"00:05:00"` (5 min) | Flush a non-empty tier at least this often. Format `hh:mm:ss`. |
| `FlushConcurrency` | int | `0` | Concurrent cold-segment flushes (index build + compress + write). `0` = auto: cores/2, between 1 and 3, and no more than the node has room for: managed memory for the builds (a build is priced at the dearer of a flush, ~30 MB as the limits ship, and a merge, 96 MB on a host with room and 44 MB in a 512 MB container) and native memory for the frozen tiers its flushes hold (a 512 MB container with a 64 MB tier builds one at a time). The effective width is on the `Flush budgets:` line at startup. A number set here is taken as it is, up to 64. Lower = less peak RAM; higher = more flush throughput on many-core hosts, though not by much: measured on a 20-core host with a burst of six million events, a width of 6 wrote them to segments 4 % and 11 % faster than 3 in two runs and 7 % slower in a third, for 67–137 MB more memory and 14–21 % more CPU, and nothing was refused at either width — the process used about three cores at 6 and 2.4 at 3, so the number of builds is not what bounds a burst. That is why the automatic width stops at 3. |
| `SpillEnabled` | bool | `true` | What log ingest does when the hot tier is full and every flush slot is busy (the frozen tiers already hold all the RAM their budget allows: the flush is behind). `true`: **spill** — events go on being acknowledged, into WAL files of their own under `wal/` (`*.spill`, one tier's worth each), durable exactly as WAL'd events are, and are written into segments as flush slots come free; they are not searchable until then. `false`: requests wait up to `Ingestion.BackPressureWait` for room and are then answered `503`, and the backlog stays in the clients. See [Log ingest: acknowledged means written](#log-ingest-acknowledged-means-written). |
| `SpillMinFreeDiskBytes` | long | `1073741824` (1 GiB) | Free space a spill leaves on the data volume. A spill file is opened only while more than this plus one tier is free; below it ingest behaves as with `SpillEnabled: false`, so a long overload fills the disk no further than this. The space is measured on the volume that holds `wal/` — a UNC share's, or the volume behind a mount folder or junction, not the drive's root. It is measured off the write path, and what a check reads is about a `WalFlushInterval` (2 s), or a second if that is longer, old at the most, spilling or not. |

### Log ingest: acknowledged means written

A log request — `POST /api/events`, OTLP/HTTP or OTLP/gRPC — is answered only once its events are in the hot tier **and** its write-ahead log (or, as below, a spill file). The WAL is a memory-mapped file, so that write is a copy into the operating system's page cache: a `200` survives a crash, an OOM kill or any other death of the server process, and a power loss can take at most the last `WalFlushInterval` (2 s) of it, as before. An fsync that fails is tried again every interval, and said: the log's in a Warning each time ("Periodic WAL flush failed"), its template pool's — and the last of either as a log closes, which is not tried again — in one at most once a minute, and at shutdown ("… fsync(s) of the write-ahead logs failed …"). Until one holds, that bound does not. There is no ingest ring for logs any more. It used to answer `200` as soon as an event was copied into a 64 KB slab of an in-memory buffer, so a crash lost whatever the buffer held, and its limit was a count of slabs (8 192 by default) whatever the events weighed: one that found no slab was dropped on the spot, reported to an OTLP exporter as a `200` with a `dropped` count, which exporters do not retry.

When the flush falls behind, nothing is dropped for that alone:

1. A full hot tier is swapped for a fresh one in milliseconds, while a flush slot is free; the requests that found it full wait out the swap.
2. With every flush slot busy the engine **spills** (`SpillEnabled`): the full tier stays live and searchable, and new events go to `wal/{node}-{block}.spill`, a WAL of its own holding one tier's worth, then the next. The disk, down to `SpillMinFreeDiskBytes`, is the limit. Once a slot is free the spill ends — new events are searchable again first — and the spilled blocks are written into segments one at a time, oldest first, whenever a flush slot is free and the live tier does not need it. Spilled events take their event ids, and become searchable, when that happens; a restart despills what is left in the background. A block whose despill a stop interrupted — some of its level segments already in place — waits for the startup scan of the segments to judge them; if that scan fails, or cannot open one of those levels, the block stays on disk for the next start, with a Warning (`Spilled block … is kept in … until the next start`). `GET /api/diagnostics` shows it as `logsSpilling`, `logsSpillFilesPending`, `logsSpilledEvents` and `logsDespilledEvents`, and the server logs once when a spill begins and once when it ends.
3. Only when nothing can take events at all — spilling off, or the disk at its floor — does a request give up after `Ingestion.BackPressureWait`: one that wrote none of its batch is answered `503` with `Retry-After` (gRPC: `UNAVAILABLE`), which the Seq clients and every OTLP exporter retry, and which duplicates nothing — the Error markers standing in for events over the size limit go in after the batch's own events, so none of them was written either; one that wrote part of it reports the rest as `dropped`. (A batch of nothing but events over the size limit is answered `200`: no retry could store them.) `ingestNotWritten` counts those events.

**A WAL's disk space is taken when it is opened, not as it is written.** Every write-ahead log — the live tier's, each spill file, the span WAL (`spans.wal`, 8 MB to start), the metric WAL — is sized up front (one tier's worth for a log WAL, `MaxSizeBytes` by default) and its blocks reserved there, at every later open of the same file, and at each growth, on Linux as on Windows (NTFS always did; Linux files sized with `ftruncate` were sparse, and a write into a page of a volume that had filled meanwhile killed the server with `SIGBUS`, where it now fails the open or the growth). So the data volume needs room for a whole WAL for a tier swap to succeed: below that, the swap fails, the requests that wait for it are answered `503` after `BackPressureWait`, and the server starts only with room for its first WAL — and, on Linux, for every hole in the span and metric WALs it reopens: each open reserves its whole file, and every build before this one left those files sparse, so the first start of this release over a nearly full volume can need far more than one WAL's room. A WAL open the volume cannot hold fails the **whole server's start** (the trace and metric engines are the host's dependencies, so log ingest does not start either), with an error that names the file, the bytes it needed and the bytes free on its volume. On ext4 an open the volume refused can keep part of what it reserved — `fallocate` takes blocks as it goes, and the file is put back to its old length, not its old holes — so the space stays taken until the file is deleted or opened again. A span WAL growth the volume cannot hold is tried again with only what the append needs; when even that cannot be reserved, the drainer keeps the spans the log did not take — they were acknowledged when they entered the span ring — and offers them again, after 100 ms at first and then every second, with an Error (the first in full, then at most one a minute with the count), until the volume has room. Meanwhile the ring fills behind them, and a trace batch it has no room for at all is answered `503` with `Retry-After` (gRPC `UNAVAILABLE`), which exporters with retry enabled retry. What is still held when the server stops is offered again until eight passes in a row take nothing, then given up, with an Error that counts it. On a file system that cannot reserve space (`fallocate` unsupported — 9p, such as WSL's `/mnt/c`, and most FUSE file systems, such as Docker Desktop's bind mounts) a log is left as it is, at no cost: the reservation is the `fallocate` system call itself, not glibc's `posix_fallocate`, which on those file systems wrote a byte into every block of the file and took seconds per WAL.

What the frozen tiers may hold is unchanged — `MemoryBudgets`' native share, 25 % of the physical limit (128 MB in a 512 MB container) — and it is now, with the spill behind it, the whole of the buffer a lagging flush fills: no separate ingest arena sits beside it. A request holds its decoded batch while it is written — about its body's size for ordinary records, but a record costs ~128 B decoded besides its properties (it can be two bytes on the wire), and OTLP copies a resource's attributes into each of its records, so a body of many tiny records under large resource attributes decodes to many times its size, held for up to `Ingestion.BackPressureWait` when the store has no room. So every log receiver counts what a batch holds as its decode takes it — its arrays, and the strings made for a template or service the intern pool does not take and for a CLEF `@x` — and stops the decode the moment the batch would hold more than `Ingestion.MaxDecodedLogBatchBytes`: `413` (gRPC: `RESOURCE_EXHAUSTED`), nothing of it written; a body whose weight already says so is refused before it is decoded. The batches held decoded at once are bounded by `Ingestion.MaxDecodedLogBytesInFlight` — past it a request is answered `503` with `Retry-After` (gRPC: `UNAVAILABLE`), before it decodes anything or the moment its decode would pass it, with nothing written. The OTLP/gRPC receiver gives its request body back before the wait; the decoded batch is the one copy left.
---

## Indexing options (`Ameto:Indexing`)

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `MaxPropertyFlattenDepth` | int | `5` | Max recursion depth when flattening nested structured properties into the segment index. `0` = index only top-level keys; a negative value indexes no property at all. **A segment's index records the depth it was built with**, and searches follow that: a search on a property path with more levels below its first segment than the segment was built with — `Ctx.Tenant = 'acme'` at `0`, equality and `contains`/`startsWith`/`like` alike — is answered for that segment by reading its rows rather than from an index that never held their values, and so is free text wherever the depth is below `5`, since free text matches property values five levels down. The rows returned do not change; below `5`, those searches are slower. Values above `5` cost index size and speed up no search: no search asks the index more than five levels down. A segment written under another setting, or replicated from a node set otherwise, is asked at its own depth, so the value can be raised or lowered at any time, and need not be the same on every node of a cluster. |

---

## Ingestion options (`Ameto:Ingestion`)

Request/size limits, in bytes. Oversized requests are rejected with `413` before parsing.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `MaxBatchBytes` | int | `4194304` (4 MB) | Max body for a CLEF batch (`POST /api/events`). Raising it past 8 MB stops the body being pooled — see below. |
| `MaxEventPayloadBytes` | int | `65536` (64 KB) | Max serialised properties for a single event. An oversized event is dropped (named in a Warning, at most once a second with the count since, and an Error marker event left in its place, after the batch's own events) while the rest of the batch ingests. A drop whose marker the store had no room for is named in a Warning of its own every time: that line is its only record. Never more than one hot-tier chunk holds (8 MB), whatever is set. An event's message and its exception are bounded apart from its properties, by the two settings below. |
| `MaxEventMessageBytes` | int | `1048576` (1 MB) | Max length of one event's **message template** as it is stored, in UTF-8 bytes — `@mt` of a CLEF event, the body of an OTLP log record. A longer one is **cut to the limit and the event is stored**: the text keeps its start — whole characters, and whole lines where a line ends within the last 512 bytes — and ends with the mark `… [truncated by Ameto server: kept N of M B; limit Ingestion.MaxEventMessageBytes]`, where `N` is the bytes of the text that were kept and `M` the bytes it had — both as the text is stored: UTF-8, in which a template that arrived as bytes that are not UTF-8 has U+FFFD (three bytes) for each run that is no character, and is counted and cut as that text. The text with its mark is never longer than the limit, so it is not cut a second time under the same limit. Such events are counted in `ingestTruncated` (`/api/diagnostics`), once each, and named in a Warning (at most one a minute, with the count since the last and the service and sizes of the latest). Never more than 8 MB and never less than 4 KB — the least a cut text and its mark have room in — whatever is set: a value outside that is applied as the nearer bound, and the server says so in a Warning as it starts. `0` or below means 8 MB. Before this setting a message was bounded only by the request that brought it. **What a higher limit costs:** every flush is given memory for the largest event these three limits admit together (properties + message + exception) — about eight times that event's size beyond its first megabyte. As the limits ship that is 8 MB of a flush's 30 MB; with message and exception both at 8 MB it is 120 MB, more than the whole share a 512 MB container has for builds, and the server says so in a Warning as it starts (it then builds one file at a time and admits less text into the tiers waiting to be flushed). Raise a limit only for events that really are that large. **A limit applies to what is stored, whenever it arrived.** A write-ahead log or a spill file may hold texts admitted under higher limits — a restart with lower ones, or a log an older release left behind: as the log is written to segments they are cut by the same rule, counted in `ingestTruncated`, and a Warning names the log and how many such events it had — once for a log, however often it is read. Properties are not cut: an event whose properties were admitted under a higher `MaxEventPayloadBytes` is written whole, and the build that writes it — priced by the limits now in force — may hold more than its share until that backlog is flushed; a Warning names the log, how many such events it has and how much more. The one exception is an event no page of a segment could hold even so (more than 28 MB in all): it is left out, with an Error. |
| `MaxEventExceptionBytes` | int | `1048576` (1 MB) | Max length of one event's **exception** as it is stored: the msgpack of a CLEF `@x`. (An OTLP record carries its exception as `exception.*` attributes: those are properties, and bounded as properties.) A longer one is **cut to the limit and the event is stored**, as a long message template is. Its texts — the type, the message and the stack trace of the exception and of each inner exception the server keeps (three levels) — share the limit: every text shorter than an equal share is kept whole, and only the longer ones are cut, so a stack trace of megabytes does not cost the exception its type, its message or its inner exception. Each cut text ends with the mark `… [truncated by Ameto server: kept N of M B; limit Ingestion.MaxEventExceptionBytes]`, where `N` and `M` are the bytes of the whole exception as it is stored (less the marks) and as it arrived. A cut text ends after a line break where one lies within the last 512 bytes of what it keeps, so a stack trace ends on a whole frame unless its last frame is longer than that. What the server does not read of an exception — a key other than `type`, `msg`, `stk` and `inner`, a level below the third — is not stored with a cut one; an exception that is over its limit only by such parts is stored without them, every text whole and no mark, and is not counted as cut. Counted in `ingestTruncated` with the messages. Never more than 8 MB (one block of the hot tier's exception arena) and never less than 4 KB, with the same Warning for a value outside that; `0` or below means 8 MB. It was 8 MB, fixed, before this setting. |
| `BackPressureWait` | TimeSpan | `"00:00:02"` (2 s) | How long a log request waits for room in the store before giving up on what it has not written (see [Log ingest: acknowledged means written](#log-ingest-acknowledged-means-written)). A request that wrote none of its batch is then answered `503` with `Retry-After`; one that wrote part of it reports the rest as dropped. Room usually comes back in milliseconds (a tier swap, a spill file), so this binds only when nothing can take events: spilling off or the disk at its floor, and every flush slot busy. It counts the time the request actually spends waiting, summed over its waits — writing a long batch, and queueing behind other requests to write, do not use it up — so the request as a whole can take longer than this. While the store is faulting (a write failed in the last second) a request that has written nothing yet counts its queueing too, so that it gives up cleanly (`503`) within the wait, and one whose own writes fail counts all its time from its first failure; once a write of it lands, only its own failures and its waits stay counted — unless a write of it fails again within the second, the same episode, when its queueing through the episode is counted again. With a store that keeps failing, a request can take well past this — about one and a half times it when its own writes fail, and up to some three times it (measured) when it lands part of its batch and then queues behind other requests' failing writes, which no factor bounds: a failed write is counted when it ends, and one can take hundreds of milliseconds. Keep this well under the client's own request timeout (an OpenTelemetry Collector exporter's is 5 s; at the 2 s default, a request queued that way was measured at 5.7–6.7 s). |
| `MaxOtlpBatchBytes` | int | `8388608` (8 MB) | Max body for the OTLP endpoints (`POST /otlp/v1/*`). Raising it past 8 MB stops the body being pooled — see below. |
| `MaxOtlpMetricPoints` | int | *unset*, `0` or below → `IngestBufferBytes / 128`: **~157 000** in a 512 MB container, ~1 048 000 where the request-body share's 128 MiB cap applies, never below 131 040 (the share is floored at 16 MiB − 4 KiB, so the rule's own floor of 65 536 never binds) | The most one OTLP **metrics** batch may decode to, in data points. The batch is weighed before a point is decoded, by a walk that allocates nothing: 128 B a data point, and a histogram point's arrays at the most they can decode to — 24 B a bucket count, 16 B a bound, 160 B an exemplar. A batch weighing more than this many points is refused `413` (gRPC: `RESOURCE_EXHAUSTED`) and nothing of it is ingested: split it. An ordinary histogram decodes to a third or a quarter of its weight (its points share their bounds; measured, 8 192 points of 16 buckets weigh 6.2 MB and decode to 2.2 MB, of 60 buckets 20.6 MB and 5.1 MB), so a store of wide histograms sent in large batches may need this raised: the refusal's warning (`OtlpMetricsOverBudget`) names it. A data point can be two bytes on the wire and ~125 B decoded (~200 B from JSON), and a bucket count one byte and 24 B, so without this a batch inside `MaxOtlpBatchBytes` could decode to ~500 MiB — past a 512 MB container's whole heap — and its own out-of-memory failure, answered `503`, was retried by the exporter for minutes. `IngestBufferBytes` is the memory model's share for request bodies (5 % of the managed-heap limit, at most 128 MiB). Traces are not counted: they pass through their bounded ingest ring. Logs are weighed by `MaxDecodedLogBatchBytes`, below. |
| `MaxDecodedLogBatchBytes` | long | *unset*, `0` or below → `max(IngestBufferBytes, 4 × MaxOtlpBatchBytes)`: **32 MiB** in a 512 MB container, up to 128 MiB where the request-body share's cap applies | The most one LOG batch — `POST /api/events`, OTLP/HTTP or OTLP/gRPC — may hold decoded, in bytes. A log batch is decoded whole before any of it is written, and it can decode to far more than its wire size: a record costs ~128 B besides its properties, OTLP copies a resource's attributes into each of its records, bytes that are not UTF-8 are stored as U+FFFD (three bytes each), and a template or service the intern pool does not take — and a CLEF event's `@x` — is a string of the record's own. An 8 MiB OTLP body of empty LogRecords decoded to ~512 MiB; a 25 KB body of one resource attribute of invalid UTF-8 over 1 528 empty records, to ~100 MB. So the decode **counts** what the batch holds as it takes it — its arrays before they grow, the strings it makes — and stops the moment it would pass this: `413` (gRPC: `RESOURCE_EXHAUSTED`) — split it — and nothing of it is ingested; it is logged as a warning at most once a second. A body is also weighed before it is decoded, by a walk that allocates nothing, and refused at once when its weight already passes this: per protobuf record 128 B, plus its own bytes, plus its resource's attribute bytes; per OTLP/JSON record 128 B plus its resource's attributes as they decode — a string by its text, a number 9 B — but not the record's own text (JSON spells a record out at two or more times what it decodes to — weighed by its text, a JSON batch was refused at a fraction of the content a protobuf one carries); a CLEF batch by the element count of its array header, plus its body. A record whose property map would pass `MaxEventPayloadBytes` — its resource's attributes alone, or with its own — is refused as oversized before its map is built (its marker stands in for it), so a large resource is never copied into every record under it. The floor of four OTLP bodies keeps a full 8 MB batch of small records under a kilobyte or two of resource attributes going through; raise it for larger ones. A positive value wins, up to 2 GiB less 57 bytes (`Array.MaxLength`: a batch's payloads are one array). |
| `MaxDecodedLogBytesInFlight` | long | *unset*, `0` or below → an eighth of the heap's limit (`MemoryBudgets.ManagedLimitBytes`), at least 16 MiB: **48 MiB** on the 384 MiB heap of a 512 MB container; 256 MiB where the limit is unknown | The most the LOG batches held decoded at once may hold together — the requests waiting out `Ingestion.BackPressureWait` with their batches decoded, when the store has no room. Each batch reserves what it holds as its decode takes it (`MaxDecodedLogBatchBytes`); a request that would take the total past this is answered `503` with `Retry-After` (gRPC: `UNAVAILABLE`) — before it decodes anything, or the moment its decode would — with nothing of it written, which the Seq clients and every OTLP exporter retry. A batch is always taken when no other is held. Below a 256 MiB heap the floor of 16 MiB is under `MaxDecodedLogBatchBytes`' default of 32 MiB: there, one batch near its limit takes the whole bound, and every other request is answered `503` until it is written — raise this, or lower that, on such a host. It is request memory, out of the part of the heap the memory model's shares leave free; it used to be twice `MaxDecodedLogBatchBytes`, which grew eight-fold with `MaxOtlpBatchBytes` and had no setting of its own. A positive value wins, up to 1 TiB. |
| `RingCapacity` | int | *ignored* | No longer has any effect: the log ingest ring it sized is gone (see [Log ingest: acknowledged means written](#log-ingest-acknowledged-means-written)). A config that still sets it starts normally, and the server logs once that it is ignored. The traces ring has its own `Traces:RingCapacity`. |
| `PayloadPoolBytes` | long | *ignored* | No longer has any effect, like `RingCapacity`: it sized the log ingest ring's payload arena, which is gone with the ring — and with it the up-to-512 MB reservation (committed on Windows as deep as a burst ever reached) and the `ingestArena*` diagnostics. What it used to say: Payload slab arena budget: slab count = min(`RingCapacity`, this / `MaxEventPayloadBytes`). Slabs, not ring slots, are the true drop threshold under stall: a pending event holds one slab whatever its size. The default holds at least 8 192 slabs — one OpenTelemetry collector batch at its default size — capped at 512 MB so a raised `MaxEventPayloadBytes` cannot balloon it; at the 64 KB default slab that is 512 MB on every host, a 512 MB container included. The 15 % share only decides the size when a lowered slab size makes 8 192 slabs smaller than it. Reserved virtual memory, and what it takes is **never given back**, so the high-water mark is a resting level. What that costs depends on the OS. **Linux** pages it lazily and opts the arena out of transparent huge pages (`MADV_NOHUGEPAGE`), so residency is per touched 4 KB page, not per slab, even where `transparent_hugepage` is `always` (the RHEL default), which would otherwise make each touched 2 MB range resident whole: a typical 0.3–2 KB event touches one 4 KB page of its slab, so 8 192 small events rest at ~32 MB, and only events near the maximum size approach the 512 MB worst case (if the opt-out fails, the server logs it once at startup). **Windows** commits it in 1 MB chunks up to the deepest slab ever used, whatever the events weigh, and never decommits: one batch that outruns the drainer by ~8 192 events commits ~512 MB even at 300 B an event, and commit is what a job object's memory limit counts — **under a Windows job or container memory limit, set this explicitly**. Set it under a Linux container memory limit too, for a hard ceiling: ~32 MB is what small events cost, not a bound. Also set it explicitly on a small host that expects large events or needs a hard ceiling, accepting that a batch then meets back-pressure (counted drops) earlier; an explicit value always wins. `GET /api/diagnostics` reports `ingestArenaBytes` and `ingestArenaResidentBytes`, the deepest slab ever used × the slab size: the commit charge on Windows, an upper bound on the arena's resident memory (not its RSS) on Linux. |

> **A body over 8 MB is not pooled.** Request bodies are rented from a dedicated pool whose
> largest bucket is 8 MB, chosen to cover the defaults of both receivers. Raising `MaxBatchBytes`
> or `MaxOtlpBatchBytes` past that still behaves correctly, but every request above 8 MB then
> allocates an array of exactly its size straight on the large object heap and drops it again on
> return — the per-request LOH churn the pool exists to remove, on hosts that are usually the
> ones least able to afford it. Nothing reports the cliff and `ingestBufferPooledBytes` will
> simply stop growing, so raise these ceilings only as far as the traffic actually needs.

---

## Query options (`Ameto:Query`)

Search budgets, and the cache of the regular expressions filters run.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `RegexCacheBytes` | long | *unset* → `min(64 MB, 12 % of the managed-heap limit)` | Budget for the cache of the regular expressions filters run (`regexMatch`, `regexExtract`), shared by every search. A pattern is charged at what building it allocated plus what its automaton has grown to while matching: about 1 MB for an ordinary pattern, 32 MB more once its automaton has grown to its cap. Past the budget, or past 256 patterns, the patterns asked for longest ago go, down to three quarters of it. A search still running, an open live tail and an alert rule keep the patterns of their own filter whatever this cache lets go: an alert rule compiles its filter once and again only when it is edited — one that compares `@t` to a literal compiles it at every check. Unset derives it from the memory this process may use, and no less than 8 MB: ~46 MB in a 512 MB container, 64 MB where the runtime reports no limit. `0` keeps only the pattern asked for last, so each search builds its patterns again; a value below `0` is taken as `0`. An explicit value always wins. |
| `Timeout` | TimeSpan | `"00:01:00"` | Wall-clock budget for one search. A query that exceeds it is stopped and the client told so, rather than occupying a core until the browser tab is closed. Zero or negative removes the budget. |
| `MaxConcurrent` | int | `0` | Searches allowed to run at once — each memory-maps segments and decompresses blocks in parallel. `0` = auto (processor count, clamped 2–16); negative = unlimited. Past the limit a request is refused quickly (`503` + `Retry-After`) instead of everything crawling. |
| `QueueWait` | TimeSpan | `"00:00:05"` | How long a request waits for a search slot before it is refused. |

**Upgrading — two settings are no longer read.** `Query:IndexCacheBytes` and `Query:IndexCacheIdleEvict` belonged to the cache of the decoded sections of the segment index of earlier releases, which this release no longer has (see [Upgrading and rolling back](#upgrading-and-rolling-back-on-disk-formats)). A configuration that still sets them starts as before: the keys are ignored, and they can be removed. The share of the heap limit that cache took is not handed to anything else.

---

## Metrics options (`Ameto:Metrics`)

The metric hot tier is the in-RAM point buffer; it is flushed to `.mts` files on size, on age, or under memory pressure, and every point in it is already durable in `metrics.wal` before the flush happens.

Every ceiling here is a quantity of **bytes** or of objects, and the ones left unset derive from the memory this process may actually use rather than being the same number on a 512 MB container and a 64 GB host. Managed shares are taken of the GC's own heap hard limit, which in a 512 MB container is 384 MB — not 512. An explicit value always wins. The effective figures — what the engine enforces after all of that — are printed once at startup on the `Metric budgets:` line and reported by `GET /api/diagnostics` as `metricsHotTierBudgetBytes`, `metricsMinFlushBytes`, `metricsWalInitialBytes`, `metricsExemplarsPerMetric`, `metricsMaxExemplarMetrics` and `metricsRewriteBudgetBytes`.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `HotTierBytes` | long | *unset* → `min(32 MB, 5 % of the managed-heap limit)` | Bytes the hot tier may hold before a flush is forced — ~19 MB in a 512 MB container, 32 MB anywhere with room. **Points are not the unit:** a 16-bucket histogram point carries its own `long[]` and weighs 3.4× a gauge point, so the flat 500 000-*point* threshold this replaces was 20 MB of one or 84 MB of the other, decided without asking the host anything. The 32 MB cap *is* that old threshold restated in bytes (500 000 × the 64 B a scalar point costs), so a host large enough for it flushes on exactly the cadence it always did. |
| `MinFlushBytes` | long | *unset* → a tenth of `HotTierBytes` | The bar a **periodic** flush tick has to clear to write files at all. Below it the tier keeps accumulating: the points are already in the write-ahead log, and a file per metric name is not worth writing for a handful of them. The forced flush at `HotTierBytes` ignores this. |
| `WalInitialBytes` | long | *unset* → `min(HotTierBytes, 8 MB)`, floored at 1 MB | Initial capacity of `metrics.wal`. Deriving it can only make the file **smaller** than the 8 MB it has always been, never larger, because a log never shrinks below the capacity it was opened with and a pre-sized one would leave every quiet install a 20–32 MB file at rest for ever. Set it explicitly to pre-size the log and save two unmap/remap cycles under the append lock on a busy host. |
| `RewriteBudgetBytes` | long | *unset* → the trace compaction pass's share, `min(73 MB, 6 % of the managed-heap limit)`, never below 16 MiB (the floor binds under a ~280 MB heap limit): **24.2 MB** in a 512 MB container | What one chunk of a background rewrite — a compaction, a merge, a rollup — may hold: the points it decodes and their bucket arrays, and the section it writes them back as. A chunk ends at 512 series or at this, whichever comes first, so a metric heavier than it is rewritten in more, smaller chunks — more files, the same points — and one series heavier than it on its own is rewritten in hour-aligned time slices. Every read of a rewrite — each chunk, and the planning walk over each source before them — takes its turn with the trace compaction pass rather than running beside it, so by default their working sets never stack past this one share. What the turn does not cover: a rewrite holds its largest source file's block — compressed and inflated — for its whole length, between turns too: a few MiB for an ordinary file, at most 2 × 64 MiB for the largest a reader opens (a legacy file that carried weeks of history forward is the one that size). Before #125 a chunk ended at 512 series and nothing else; on the 512 MB stand one 5-minute chunk of a histogram reached ~200 MB and every compaction pass ended in an `OutOfMemoryException`. |
| `RawRetention` | TimeSpan | `7.00:00:00` | How long metric points are kept as they arrived; older raw files are rolled into 5-minute buckets. Never below 1 h. |
| `FiveMinuteRetention` | TimeSpan | `30.00:00:00` | How long 5-minute buckets are kept before they are rolled into 1-hour ones, which live until `Retention.MetricsDays`. Never below `RawRetention`. |
| `MaxHotAge` | TimeSpan | `"01:00:00"` (1 h) | Flush a non-empty tier at least this often whatever its size. Matches the rollup's own first cutoff, so nothing waits longer because of this. |
| `FlushCheckInterval` | TimeSpan | `"00:01:00"` (60 s) | How often the flush loop **asks** whether the tier has earned its files. A check interval, not a flush interval — durability belongs to the log, not to this. |
| `ExemplarsPerMetric` | int | *unset* → derived so `MaxExemplarMetrics` full rings fit half the tier budget, clamped to `[64, 4000]` | Exemplars kept per metric name, for metric-to-trace jumps. **A value set here is bought out of the ring count, not out of the budget:** 1 000 slots on a 512 MB stand's ~19 MB tier admits 48 rings rather than the 256 the cap names, and names past the 48th get no exemplars at all. Lower it, or raise `HotTierBytes`, to get the count back. Past the point where even one ring of that depth would not fit, the depth itself gives way instead. Was a flat `4000`, which is the one default that does not survive on a large host. |
| `MaxExemplarMetrics` | int | `256` | How many metric names may own an exemplar ring. Past it, exemplars for further names are dropped — a correlation hint, never data; `GET /api/diagnostics` counts the refusals as `metricsExemplarMetricsRefused`. Raising it makes every ring proportionally **shallower** rather than claiming more memory; lowering it makes them deeper. |
| `MaxLabelValuesPerKey` | int | `2000` | Distinct values remembered per label key, per metric, for the Explore catalog. |
| `MaxTrackedSeriesPerMetric` | int | `50000` | Distinct label-set hashes counted per metric before the reported cardinality stops rising. |

**The exemplar rings are the one piece of metric memory nothing takes back.** A ring is allocated at full depth the first time a metric name carries an exemplar, and it is never pruned, never aged out, invisible to the tier's byte accounting and out of reach of the RAM-pressure shed — so `MaxExemplarMetrics` × `ExemplarsPerMetric` × 208 B is resident for the life of the process. That is why the two knobs trade against each other inside one budget (half the hot tier) instead of multiplying freely: at the old defaults, 4 000 slots × 256 names was 213 MB pinned inside a 384 MB heap limit. If a deployment wants deeper rings, it lowers the count.

**A segment the startup scan cannot read is deleted only when its bytes are wrong.** After a start the metric store reads the header of every `.mts` in the background. A file the reader refuses — a v1 file from release 1.0.0, a torn or foreign one — is deleted with a Warning beginning `Unreadable metric segment`, as it always was. A file it cannot *reach* — held open by an antivirus or a backup agent, on a share that dropped, with the process out of file handles — is tried again for up to ~0.8 s (2 s for the whole scan), and is then **kept**: it is not served until the next start reads it, an Error beginning `Metric segment … could not be read at startup` names it, and the store is degraded until that restart (see [Alert options](#alert-options-ametoalerts)). It used to be deleted, for good, like a v1 file. A segment in a **newer** `.mts` format than the build reads — what a rollback meets, should a later release write one — is neither: it is left on disk untouched and not served, with an Error beginning `Metric segment … was written in .mts format v…`, until the node runs a build that reads it. It does not make the store degraded, since no restart of the older build changes it. (Before this release such a file was deleted as "likely format v1".)

**Upgrading — the flush cadence is now a byte budget.** An install that never set anything keeps the same cadence on a host with room (32 MB *is* the old 500 000 points at 64 B a point) and flushes earlier on a constrained one, which is the point. `ExemplarsPerMetric` is the exception that changes everywhere: it derives now, to ~300 slots at the 32 MB tier. To pin the old behaviour, set `HotTierBytes: 32000000`, `MinFlushBytes: 3200000` and `ExemplarsPerMetric: 4000` — and on a 512 MB host, expect the exemplar rings to claim the heap that the derivation exists to protect.

**Rollup tiers, merges and retention.** A flush writes `raw` files. A background pass every 5 minutes (four metric names at a time, in rotation) merges a metric's raw files within one-hour windows, rolls raw files older than `RawRetention` (7 days) into 5-minute buckets (`fivemin`), merges the 5-minute files within one-day windows, rolls 5-minute files older than `FiveMinuteRetention` (30 days) into 1-hour buckets (`onehour`), and merges 1-hour files within 7-day windows (shorter when `MetricsDays` is). A tier no longer than its window is merged whole. A rolled-up gauge point keeps the average of its samples, their number, total, minimum and maximum, and `max` and `min` answer from the last two; a counter or a histogram keeps the latest sample of the bucket. **A merge takes only files that lie wholly inside its tier's window**: a file reaching back past it is left as it is, ages past the tier boundary, and is rolled up or expired the way any file of that tier is. Retention (`MetricsDays`, see [Retention](#retention-ametoretention)) deletes a file once its newest point is past the TTL, by the same rule in every tier. A merge does not rewrite its own last outputs: it runs again once three new files (one, in the raw tier) have joined them. A rewrite that fails — one metric's work of one kind, in one window — is not tried again for 5 minutes, doubling to 6 hours, with one log line a step (`… compaction failed for metric '…', N time(s) in a row; it is not tried again for …`) and one more when it succeeds again. A file that fails on its **content** (it will not decode) is not the work's failure: it is left on disk and out of every later compaction and rollup for the life of the process, with one warning naming it (`Metric file … will not decode — left on disk and out of compaction and rollup for the life of this process`), and the rest of its metric is rewritten without it. The set is kept in memory: after a restart the first rewrite that meets the file fails once more and warns again, still with no back-off. Retention removes it as usual.

**Upgrading — merged files that carried their history forward (#125).** Before this rule a 5-minute merge took files by their newest point alone and wrote the union of their ranges, so its output kept the oldest point it had ever merged and the newest one any input had: always the freshest file of the tier, merged again on every pass, never rolled up and never expired, growing by ~288 points a series a day — until one rewrite no longer fit the heap (on the 512 MB stand, an `OutOfMemoryException` in every compaction pass). Such a file (a `fivemin` file whose name spans more than a day — the name carries its first and last nanosecond) is no longer merged after the upgrade: within a day it is rolled up into 1-hour buckets like any other, in chunks bounded by `RewriteBudgetBytes` however long its history, and the rollup leaves out the points older than the TTL of the last retention run — points per-file retention could not reach, because the file holding them had a fresh newest point. A `onehour` file that carried its history across 7-day windows is not rewritten at all, since no window holds it whole: it goes whole, history and all, once its newest point is past the TTL. A carried file whose block grew past what a reader opens (64 MiB — only a host with more memory than the stand's could write one) is unreadable whatever reads it; the first rewrite that meets it leaves it out of every later one for the life of the process (a restart meets it once more), with one warning naming it, so the rest of its metric is rolled up without it, and retention removes it in the end. To list them: `cd /data/metrics && ls -l *-fivemin-*.mts *-onehour-*.mts | awk '{n=split($NF,f,"-"); d=(f[n-2]-f[n-3])/8.64e13; if (d>1) printf "%7.1f days %8.1f MB %s\n", d, $5/1048576, $NF}' | sort -rn`.

---

## Traces options (`Ameto:Traces`)

The trace hot tier is the in-RAM span buffer; it is flushed to `.trc` segments when it reaches its byte budget or 50 000 spans, when it is `HotTierFlushAge` old (5 min) and holds at least 500 spans, at one hour whatever its size, or at shutdown, and every span in it is already durable in `traces/spans.wal`. Small segments are merged in the background by compaction passes. Spans arrive through the **ingest ring**, a native buffer between the OTLP receivers and the one drainer thread.

Like the metrics options, every memory ceiling is a quantity of **bytes** derived from what this process may use — `min(the old constant, a share of the managed-heap limit)`, never below a floor — so a host with room behaves exactly as before and a small one gets ceilings it can honour. An explicit value always wins; **`0`, a negative value or leaving the key out all mean "derive it"**. The effective figures are printed once at startup on the `Trace budgets:` line and reported by `GET /api/diagnostics` as `tracesHotTierBudgetBytes`, `tracesMergeBudgetBytes`, `tracesRingCapacity` and `tracesRingMaxBytes`; the ring's refusals are counted by cause as `tracesRingRefusedForBytes`, `tracesRingRefusedNoSlot` and `tracesRingRefusedNoArena`, and an intern pool that turns new names away as `tracesInternPoolSaturations`, `tracesUnpooledSpanNames` and `tracesUnpooledServiceNames`. The figures below are for the 512 MB container (a 384 MB GC heap limit) and for any host with room. **Every other figure in this section is in decimal megabytes** (1 MB = 1 000 000 B); where a quantity is a power of two its binary size is given beside it, e.g. 16 MiB (16.8 MB). The container and its heap limit are named as they are configured — `512m` and 75 % of it, binary sizes: the heap limit is 402.7 MB.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `HotTierMaxBytes` | long | *unset* → `min(27 MB, 5 % of the managed-heap limit)`, never below 8 MiB (8.4 MB — the floor binds under a ~168 MB heap limit): **20.1 MB** in a 512 MB container, 27 MB with room | Bytes the hot tier may hold before a flush is forced, counted as 160 B + the attribute blob per span (an ordinary eight-attribute span is ~535 B). The tier flushes on this **or** on 50 000 spans, whichever comes first. **A span count is not the unit:** the flat 50 000 this replaces was 27 MB of ordinary spans or ~500 MB of spans carrying a SQL statement or a stack. 27 MB *is* 50 000 ordinary spans, so a host with room flushes on exactly the cadence it always did; the 512 MB container flushes at ~37 600 of them. |
| `HotTierFlushAge` | TimeSpan | `00:05:00` | How long the hot tier accumulates before the periodic check (every 30 s) writes it, once it holds at least 500 spans. The byte budget and the 50 000-span cap still flush at once, and a tier is written at one hour whatever its size; meanwhile every span is durable in `spans.wal` and queryable. `00:00:00` is the old cadence — any tier of 500 spans on every check — which at ~100 spans/s wrote a ~3 000-span segment every 30 seconds, 120 an hour; five minutes is one ~30 000-span segment of the same traffic. |
| `MergeBudgetBytes` | long | *unset* → `min(73 MB, 6 % of the managed-heap limit)`, never below 16 MiB (16.8 MB — the floor binds under a ~280 MB heap limit): **24.2 MB** in a 512 MB container, 73 MB with room | What one compaction pass may hold in memory. A **streaming** merge (the default, see `StreamingCompaction`) spends it on its side state — a decoded block per source it is reading (~2.5 MB of ordinary spans), the block it is writing, ~36 B per output span and ~200 B per output trace — never on the merged spans themselves, so an output can be many budgets' worth of spans: ~4 full stand flushes (~150 000 spans) per merge in a 512 MB container, up to the 1 000 000-span cap with room. A segment is a streaming candidate while its own share is under half of what is left after the fixed part (7 MiB of writer and read buffers + an eighth of the budget for the sidecar windows), so outputs settle and are not rewritten again. A **materialising** merge (streaming off, v2 files, segments whose sidecars will not read) holds every span it merges, read back: a candidate is below half of the budget and a pass never writes a merged segment heavier than it. The same share bounds a metric rewrite chunk by default (`Metrics:RewriteBudgetBytes`), and the two take turns: a pass waits for a metric chunk in progress, and the reverse. |
| `StreamingCompaction` | bool | `true` | Merge cold segments by **streaming** them — a k-way merge in start order that holds a block per source instead of every span of every source. `false` is the rollback to the materialising merge. Either way the files written are the same format; the streamed merge derives two sidecars differently because it never holds the whole output: `.tracesum` rows are built over a 5-minute window, so a trace whose spans start further apart than that becomes two rows (the list and the trace view merge rows by trace id, as they always have across segments; only the volume sparkline counts it twice), and `.svcgraph` is the sources' own edges plus the cross-source calls found within the window. |
| `CompactionMinAge` | TimeSpan | `01:00:00` | How old a segment's newest span must be before a streaming merge takes it. Span statistics — per-service latency, the error rate, every trace alert rule — no longer depend on it: a window's edges cut a merged segment block by block (see *Span statistics at a window's edges* below). What still takes a merged segment whole is the service graph's **edges**, drawn from each segment's `.svcgraph` — its nodes are the window's own span counts, so on a narrow window over merged segments an edge can show more calls than its nodes have spans (see `GET /api/traces/service-graph` in [API.md](API.md#traces)); leaving the newest hour as flush-sized segments keeps a recent window's edges as close as they were. `00:00:00` merges as soon as there is something to merge. |
| `RingCapacity` | int | *unset* → `65536` | Slots in the ingest ring, rounded up to a power of two and clamped to `[1024, 4194304]`. The slot array is **native** memory, 80 B a slot — **5.2 MB** at the default, resident once the ring has cycled. (This used to be unreachable: the ring was built with its parameterless constructor.) |
| `RingMaxBytes` | long | *unset* → `RingCapacity × 560 B`, scaled by the host's hot-tier share: **27.4 MB** in a 512 MB container, 36.7 MB with room | The most the spans **waiting in the ring** may weigh (their name, service and attribute bytes); past it a span is refused whatever slots are free: a batch the ring took none of is answered `503` / `UNAVAILABLE`, which exporters retry; one it took part of tells the exporter how many were rejected (OTLP partial success). A span heavier than the whole budget can never be taken: its batch is answered with it rejected, never `503`. The default is the old full ring of 65 536 ordinary spans restated in bytes, so a host with room absorbs exactly the burst it always did — and a burst of heavy spans no longer buys eighteen times that. **Payloads of 32–64 KB reach less of it:** the arena is cut into 64 KiB chunks and a payload is never split across two, so a 32–64 KB payload takes a chunk to itself, and a stream of such spans runs out of chunks at about *payload* ÷ 64 KiB of the budget — roughly **half** of `RingMaxBytes` for spans just over 32 KB. Those refusals are counted as `tracesRingRefusedNoArena` in `GET /api/diagnostics`, not as `tracesRingRefusedForBytes`. (A payload over 64 KiB is kept on the managed heap instead and is charged only its bytes.) |
| `IndexBackfill` | string | `Idle` | `Off`, `Idle` or `Eager`: whether segments written before the trace-id index existed are brought into it, and how fast. |
| `SegmentFormatV4` | bool | `false` | Write the ~40 % smaller v4 segment format. A one-way door: a binary older than the one that wrote them deletes v4 segments. |
| `IndexEnabled` | bool | `true` | The trace-id index's off switch; `false` plus a restart withdraws every coverage claim and lookups scan the cold segments. |

**The ring's native memory, resting and at peak.** None of it is under a managed-heap share. The slot array is fixed (`RingCapacity` × 80 B, 5.2 MB at the default). The payload arena is cut into 64 KiB chunks and reserved at `RingMaxBytes` plus 64 slack chunks (4.2 MB — the part-filled chunks producers hold, and the tail a chunk loses when the next span does not fit), and it is **committed only as deep as a backlog actually reaches** — so a burst holds at most `RingMaxBytes` + 4.2 MB of arena: 31.6 MB in a 512 MB container, 40.9 MB with room. (A span whose payload is larger than a chunk is kept on the managed heap instead, still counted against `RingMaxBytes`.) The drainer gives everything above the first 16 chunks (1 MiB, 1.05 MB) back once it finds the ring idle — at most once every 30 s, from the wake it already takes — and it does so under steady traffic too, as long as what is in flight at that moment fits in those 16 chunks. Measured on the 512 MB container's budget with 10 KB spans (`SpanRingBytesProbe`): 35.1 MB native during the burst, slots included, and **6.3 MB at rest** (the slots and 1.05 MB).

**Cold segments at rest on a small host.** With the materialising merge a 512 MB container's pass could afford 1.2 tiers read back, not the two a pair of full flushes needs, so **a full flush was never merged there**: segments stayed at one flush each (~37 600 ordinary spans, ~4 minutes of a busy install) — one production install sat at 2 600 of them. The streaming merge holds blocks, not spans, so the same 24.2 MB budget merges ~4 full flushes into one segment, and those outputs settle. Raising `MergeBudgetBytes` buys larger outputs — ~14 full flushes per segment at 48 MB, ~20 at 64 MB, up to the 1 000 000-span cap — without changing what a merge reads at once (flushes whose time ranges overlap are read together, a block each, and take a little more of the budget).

**Span statistics at a window's edges.** Each segment's `.stats` sidecar is in **format 2**: the body every release reads, unchanged, then a section that counts the segment block by block — each block of 4 096 spans with its start range and, per service, its spans, errors, duration histogram and duration sum — under CRC-32C checksums. A window's span statistics (`GET /api/traces/stats`, `GET /api/traces/latency`, trace alert rules) take a segment inside the window from its body, the blocks inside the window from the section, and the one block each edge falls in from its own spans: exact at both edges however long the segment, by span start, both ends inclusive. What a read cannot place it counts and **says** — `spanRead` on the stats, `exact` / `outsideAtMost` / `unreadable` on each latency row (see [API.md](API.md#traces)):

- **While the store loads** what it holds on disk after a start (the **loading** state, below), none of its segments is in the cold tier yet: every window is `unreadable` — its counts are only what has come in since the start — until the load has ended.
- A sidecar an **older release** wrote has no section. Its segment is counted whole across an edge — every span of it said to be possibly outside the window, no duration sums — and the sidecar is **rebuilt from the segment's spans** in the background by the trace index worker, whatever `IndexBackfill` says (`Off` included). Only segments a window has read are queued, so the first windows after an upgrade read as they always did, and once their rebuilds have run the same windows are exact — not on the next read as such. A sidecar of any other version (a later release's, met after a rollback) is not read at all: it is treated as a missing one.
- A **missing** sidecar, or one of this release's that does not pass all of what this release puts in it — its tail, a body that ends exactly where the section starts, the section's head and the body under their checksums, the blocks under theirs and exactly as long as the head says — makes the window `unreadable` until the same rebuild brings it back, first in the queue. Such a sidecar is never read as an older release's instead (a torn body can read as a shorter one, and the answer would be called exact), and a segment is never recounted from its spans on a request's time. A sidecar **another program holds shut** (a backup, a scanner), or one the disk fails to read once it is open, makes the window `unreadable` while that lasts, and is not rebuilt: nothing is wrong with it.
- Bytes between the blocks' checksum and the tail are a later release's: neither read nor trusted, and the sidecar is read as if they were not there.
- A **block an edge cuts** whose spans will not read from the `.trc` is counted whole from the section, its spans in `outsideAtMost`, and the window is `unreadable`; the sidecar is sound and is not rebuilt.
- A **block an edge cuts** whose spans are not the ones its section entries describe — per service its spans, errors, histogram, duration sum, shortest and longest duration, and the range of its starts — adds nothing of its spans: it is counted whole from its entries and said, and the window is `unreadable`, at every read that decompresses it. The sidecar passed all its checksums, so it is what the writer wrote from this segment's spans: what has changed since is the `.trc` — damaged, most likely. The sidecar is kept and **never rebuilt** from this segment — a rebuild would describe the changed spans and count them as exact — and that is said once a process, as a Warning; a window whose edge cuts that block stays `unreadable` — at every read that decompresses it, within the budget below — until the segment is merged or expires, while one over the whole segment is answered from the sidecar's body, exact. Should a rebuild already queued put its sidecar in place first, the Warning says so: that sidecar describes the changed spans, and windows read it as exact. Until segment blocks carry a checksum of their own, a merge of such a segment carries the block's spans as they now read into the new segment, whose new sidecar describes them.

**The rebuild queue.** One sidecar per worker tick: the first on the tick after the read that queued it — at once when the worker is idle, within its pause when it is busy (5 s; 0.1 s with `IndexBackfill = Eager`), and not in the first 20 s after startup — and then one a tick. In the order of what each costs an answer: missing or unreadable sidecars first, then sidecars counted whole across an edge, then those only inside a window (exact already; only a later edge needs their section), first come first served within each. Each rebuild reads its whole segment once — about 1 ms per 4 096 spans without attributes, a few ms with them — so after an upgrade a backlog of N segments that windows have read takes about N × 5 s at the default pace (100 segments ≈ 8 minutes), during which the windows that cut them say they are inexact. A sidecar is rebuilt again no sooner than 10 minutes after its last rebuild, whatever a later read finds. A **fault of the machine's** — a disk error, a full disk, a handle limit — holds the **whole queue**: no sidecar is rebuilt for 15 s, then 15 s, and after three faults in a row for 10 minutes, after which the count starts over — for as long as the process runs, each with a Warning that says for how long. What failed one segment would fail the next the same way, after reading it whole. The segment it failed waits longer than the queue — 15 s past the pause after its first fault in a row, doubling with each, at most 10 minutes — so the rest of the queue goes first: a file only it cannot read (a bad sector, its permissions) does not hold up the others, and a machine that fails them all stops the queue again at the next. A segment merged away or expired under its rebuild is let go, not counted as a fault. A segment whose **`.trc` is gone** by its rebuild takes the path a read that misses it takes: out of the segment list, its windows `unreadable` (one Warning) — unless the data directory itself is out of reach, which is the machine's fault, not the segment's. A segment whose **own spans** do not read is not rebuilt again before a restart (one Warning): its windows stay `unreadable`, or counted whole and said, until it is merged or expires. A rebuilt sidecar is **read back** as a window read would read it before it takes the old one's place; one that does not read back is not put in place, nor rebuilt again before a restart (one Warning). A **v2 segment's** sidecar is never rebuilt: compaction rewrites the segment, sidecar and all. While a window read or another program holds the old sidecar open — on Windows a rename over an open file is refused — the new one waits beside it as `.stats.tmp` and takes its place on a later tick (5 s, doubling up to 10 minutes) without reading the segment again. The first wait is logged as Information, naming both causes — a holder, or the permissions on the directory or the file (on Linux, where a rename over an open file succeeds, always the latter); the wait reaching 10 minutes, once, as a Warning that names the tries made.

**What one read may cost.** A window read decompresses at most **16** blocks its edges cut — one per segment an edge falls inside, normally a couple in all — over the whole read: one that starts over because a merge retired a segment under it has only what is left. A store where many segments reach past an edge (each holding a span stamped far in the future, say) would otherwise decompress a block of every one of them on every read; past the budget a cut block is counted whole from its section and said (`outsideAtMost`, the covered window widened), not `unreadable`. A block of 4 096 spans costs about 1 ms without attributes and 3–5 ms with eight (a Debug build's medians), so the budget holds a read's block work to tens of milliseconds.

The section costs about 180 B per block with three services — 9 KB on a 200 000-span segment of 3.2 MB, 0.3 % of its `.trc` — and a window reads it only for a segment an edge cuts, with the spans of one block per edge. **Rolling back** to the release before this one is safe: it reads the body of a format-2 sidecar and ignores the section (its windows count a cut segment whole again, as they always did), merges and expires such segments as its own, and sweeps a rebuild's leftover `.stats.tmp` at startup. The sidecars it writes — by flush or by merge — are format 1, and the next upgrade rebuilds them as above.

**Upgrading: trace alert rules and the Statistics page count the window now.** Until this release a trace alert rule (`SpanCount`, `ErrorRatePct`, `P50`/`P95`/`P99`) and the Statistics page counted every segment the window touched **whole** — a merged segment's spans hours outside a five-minute window included. They now count the window itself, so where merged segments were involved a rule sees fewer spans than it did: a `SpanCount <` rule may fire where it did not, and a `SpanCount >` rule fall silent. From the release after it, a rule also reads what the window read says of its counts, and reads its spans when the read cannot vouch for the window and one span read takes it. Otherwise a window whose sidecar is missing until its rebuild is read in part and said so — its count a floor, so a `count <` rule over it no longer fires on it — and spans counted that may lie outside the window leave a value undecided where its threshold lies within what they allow (see [Trace rules](API.md#trace-rules-traceql-measure-groups)).

**The first run after an upgrade** works through the backlog — up to 500 passes a run, ~4 flushes each on the 512 MB container — and rewrites that much data once: every merged span is decoded, its sidecars rebuilt and its blocks re-compressed (LZ4-HC), about 10 µs a span on a desktop core. On an install with gigabytes of unmerged segments, expect the first run to keep one core and the disk busy for ten minutes or more, starting a minute after startup; what it does not reach waits for the next hourly run.

**Upgrading.** An install that never set anything keeps its cadence, its compaction pairs and its ring on a host with room. After a restart, segments are priced from their span count and their file size until a pass has read them; a heavy one that turns out larger than the budget is weighed once and left alone rather than read again every hour.

**Files a merge or retention lets go of.** The trace catalog (`traces/traces.manifest`) lists each segment a merge or retention takes out, in the same write, until its `.trc` and every sidecar are gone. A delete another program refuses — an antivirus, a backup agent — is said once as a Warning and tried again in the background, ten seconds later and doubling up to ten minutes; a start deletes a listed file instead of reading it. A catalog write that is refused (a merge's or retention's) is kept and written again in the background — a merge's output is adopted only after its sources are out — and once more at the stop; a Warning at the stop says when even that fails. A segment the catalog does not name whose every span the catalogued segments hold — left by an earlier release, or by a catalog write that failed — is moved by the start into `traces/redundant/`, with a Warning, and counted once; retention removes it with the window it holds, and a sidecar there whose `.trc` is in neither `traces/redundant/` nor `traces/` at once; the folder may be deleted by hand at any time. Rolling back to an earlier release drops the list: it reads the rest of the catalog and handles such a file as it always did.

---

## Alert options (`Ameto:Alerts`)

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Enabled` | bool | `true` | Runs the alert evaluator and the `/api/alerts` endpoints. It needs metrics and tracing as well: with `Ameto:Metrics:Enabled` or `Ameto:Tracing:Enabled` off, alerts are switched off too. |
| `EvaluateOnDegradedStore` | bool | `false` | Evaluate rules over a **degraded** store on the partial data it has, instead of skipping them while it is degraded — see below. |

**A rule is evaluated only over a store that can answer for everything it holds.** On every tick (15 s) the evaluator asks the store the rule reads — logs, metrics or traces — whether its answer would be whole, and when it would not, leaves the rule exactly as it was (state, last value, evaluation time) and sends nothing:

* **loading** — the first seconds or minutes after a start, while the store reads what it holds on disk. Ends by itself.
* **degraded** — that startup read ended without reaching everything on disk: it failed as a whole (the data directory could not be listed), or it left behind a file it could not read, after a few retries, for a reason other than the file's own bytes: held open by another process (an antivirus, a backup agent), a network share or data volume that dropped, too many open files. Such a file is kept on disk under its own name — never deleted, never set aside. The store logs an Error at startup saying what it left behind, and `GET /api/diagnostics` reports it as `"degraded"` (`logsAvailability`, `metricsAvailability`, `tracesAvailability`); its queries go on answering from what it has. How it ends differs by store. **The metric store** reads such a file at the next start, and stays degraded **until a restart**. So does **the log store** — except when all it waits for is the output of a merge that was interrupted before the start and that it could not read then, which holds the only copy of some events: its background maintenance reads it again and decides it — commits it whole, sets it aside torn (as `.corrupt`), or finds it gone — and the store is no longer degraded. **The trace store** tries such a file again in the background, at intervals that start at ten seconds — counted from the end of that startup read — and double up to ten minutes, and serves it from the moment a retry reads it; once no such file is left to try, it is **no longer degraded** and its alert rules are evaluated again, with no restart — over a window of a file it settled without reading it (below), in part and said so. A file is no longer tried, and no longer keeps the store degraded, when a retry reads it; when a retry finds it written in a newer format (kept, not served, as at startup — below); when two retries at least ten seconds apart find its bytes damaged and the file unchanged in between (the same size and last-write time) — then, unlike at startup, it is left on disk, since it was held by something moments before, and the next start deals with it as any start does; when two retries at least ten seconds apart find it gone from disk (moved aside — the cure for a file that will not read — or quarantined); and when retention has passed the time range it claims. One look is never enough: a file still being written looks damaged, and one being replaced is missing for a moment, so a file whose size or last-write time keeps changing keeps the store degraded and is looked at again every ten seconds. The second look comes ten seconds after the first, however long the file had been failing before. Two retries that find no file where the file system still shows one are no verdict: the first time — a file moved out and straight back — it is looked at twice again from ten seconds later; from the second time in a row — a file no open finds — it waits like a failed retry, doubling up to ten minutes, and is said once as a Warning. It keeps the store degraded until a retry reads it, or finds it in a newer format or its bytes damaged twice; until the file system no longer shows it and two retries find it gone; or until retention passes the range it claims — never, for a file that claims none. Its range reads as unreadable until a retry reads it or retention passes the range, settled or not; once two retries have settled it, a restart ends that too (below). A link whose target the file system says is gone is not that case: two such retries settle it as gone, as any file found gone, and leave the link where it is for the next start, which defers it and settles it the same way unless its target is back. So is a link into a volume that is not mounted — an empty mount point on Linux, a directory or a drive letter with no drive behind it on Windows: settled, and read by the next start once the volume is back, not by this process. Two looks are a limit, not a proof. On Windows a file another process is writing refuses the retry's open — a failed retry, not a look; what two looks can still mistake is, on Linux, a writer that stalls for ten seconds or more (or one that sizes the whole file first and fills it later), taken for damage, a file moved away for longer than both looks and brought back only after the second, taken for gone — its catalog entry and index run dropped — and a link into a volume mounted again only after the second look, taken for a link to nothing. Such a file is read by nobody until a restart: the store is no longer degraded, the trace list, the span search and the window statistics report its range unreadable, and a trace alert rule over it reads it in part and says so. In every store, a startup read that failed as a whole lasts until a restart. Until such a file is read, the trace list, the span search and the window statistics (`/api/traces/stats`, `/api/traces/latency`) report part of a window unreadable when the window overlaps the time range the file claims — the range its name declares, widened by the one in its header once the header can be read, or the header's alone when the name declares none — and every window when neither says one. Trace alert rules wait while the store is degraded; with `EvaluateOnDegradedStore` set, a rule over such a window reads it in part — its count a floor — and says so. For a file found damaged or gone, that report stays until the next start, or until retention passes the range, and so does a trace alert rule's reading of that range in part: moving a file aside ends the degraded state, but the range it claimed reads as unreadable until a restart. A file whose bytes are damaged at startup is not this: it is deleted or set aside (a log segment as `.seg.corrupt`), with a log line of its own, and it does not make the store degraded. Neither does a segment written in a newer format than the build reads: it is kept, not served, until a build that reads it runs.
* **closed** — the store has shut down.

A trace store that holds a segment it cannot read at all — written in a newer format, or damaged past its header — is none of these: no restart of this build changes it, so its rules are checked. Every trace rule reads the window such a file claims in part — the window its name declares, or every window, however recent, when the name declares none: its spans are missing from the span reads and from the per-service statistics alike, and both say so. A rule's error rate, percentiles, max and mean decide on the spans that could be read, its count is a floor, and a notification says `part of the window's trace data could not be read`; a check its floor cannot decide shows `skipped: partial` (see [Trace rules](API.md#trace-rules-traceql-measure-groups)). So over that window, for as long as the process runs, a firing `count > N` does not resolve and a `count < N` does not fire, each showing `partial`, until the file is moved out of the data directory and the server restarted — or, for a segment of a newer format, until a build that reads it runs. The server log names the file at startup (an Error beginning `Segment … was written by a NEWER format` or `Segment … is unreadable AND its header range cannot be read`).

A skipped tick does not count toward a rule's `For`. The evaluator logs one Warning per store and state at most once a minute, counting the evaluations it skipped since the last one (`Alert rule … was not evaluated: the Metric store is Degraded …`; the trace store's says `was Degraded`, since a line held for up to a minute can come after that store has recovered), and `POST /api/alerts/preview` answers such a rule with `503` — carrying `Retry-After` only while the store is loading.

Evaluating on a degraded store reads the window it failed to load as a quiet one for a log or metric rule: a `<` rule can fire, and a `>` rule can resolve, on data that exists but was not loaded. That is why it is off by default. A trace rule reads such a window in part and says so (above): its count is a floor — a `>` rule can fire on it, and a `<` rule resolve, never the other way round — and its other measures are those of the spans that could be read — but a service a span read found in the window, none of whose spans there the per-service statistics surely counted, has no value, and a rule by its worst group waits for it unless a group with a value is past the threshold (see [Trace rules](API.md#trace-rules-traceql-measure-groups)). Set `EvaluateOnDegradedStore: true` when rules that can misfire suit you better than rules that stay silent while the store is degraded; for a log or metric rule the store's startup Error is then the only word about it, while a trace rule's notification says `part of the window's trace data could not be read`. A loading or closed store is skipped either way.

---

## AI endpoint (`Ameto:Mcp`)

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Enabled` | bool | `true` | Maps the Model Context Protocol endpoint at `/mcp` and its settings API under `/api/mcp`. `false` maps neither. |

The endpoint answers nobody until an admin creates an AI profile: every request without a profile key is a `401`. Everything else about it — profiles and their keys, the masking rules, the detectors, the limits, a switch that answers `503` without a restart — is set in **Settings → AI / MCP** and kept in `Ameto.db`, not in this file. See [MCP.md](MCP.md).

The secret the masking tokens are made with is generated on first start and stored in `Ameto.db`, encrypted with the master key (`Ameto:MasterKey`). A server started with a different master key cannot read it and refuses to start, rather than minting a new secret and changing every token.

---

## Resource attributes (env, deployment id, …)

Attach shared attributes to everything a service sends by setting OTLP **resource attributes** on the sender — one env var, no code:

```bash
OTEL_RESOURCE_ATTRIBUTES=env=prod,prid=wallet
```

| Signal | Behaviour |
|--------|-----------|
| Logs | all resource attributes become event properties (filter: `env = 'prod'`) — except `service.name`, which becomes the event's `@service` header field (filter: `@service = 'wallet'`) and is not kept as a property as well |
| Traces | all resource attributes are merged into every span's attributes (span's own keys win) |
| Metrics | all resource attributes become series labels (point attributes win). Note: adding a new resource attribute changes series identity, so existing series continue without it and new ones appear with it |

Set `service.name` on every source: a service has a part of its own in the server's pool of message templates, and events that name none share one part between them, so past it their templates are not promised a place there — nothing is lost, each event then carries its own copy.

A log sender may put either the message template or the rendered text in a record's body. With the rendered text there (.NET: `IncludeFormattedMessage = true`), the template it sends beside it in the attribute `{OriginalFormat}` is what the event is stored under, so such events are found and grouped by template like any other — see `POST /v1/logs` in [API.md](API.md) for when the body is kept instead.

`service.name` is always extracted into the dedicated service field/label; for logs that is the event's `@service` (changed in this release: it used to be repeated among the event's properties as well). The SDK's self-description (`telemetry.sdk.*` / `telemetry.distro.*`) is excluded from metric labels — the sender never sets those explicitly, and an SDK upgrade would otherwise fork every series.

---

## Retention (`Ameto:Retention`)

These seed the SQLite retention table **on first run only**. Afterwards, change them in the UI (**Settings → Retention**) or via `PUT /api/retention`.

| Key | Type | Default (days) |
|-----|------|----------------|
| `VerboseDays` | int | `90` |
| `DebugDays` | int | `3` |
| `InformationDays` | int | `90` |
| `WarningDays` | int | `90` |
| `ErrorDays` | int | `90` |
| `FatalDays` | int | `90` |
| `MetricsDays` | int | `90` |
| `TracesDays` | int | `14` |

Each is a whole number of days from 1 to 36 500 (100 years, how "keep forever" is spelled). A value outside that range — in this configuration or already in the table from an earlier release — is clamped into it at startup, with a warning in the server log, and the clamped value is what the table holds from then on. A window of some centuries used to wrap the trace cutoff into the future and delete every trace file every hour (#130).

---

## Log migration (`Ameto:LogMigration`)

After an upgrade that changed the format of log segments, the files of the older format are written again in the background so that their events are served: see [Upgrading and rolling back](#upgrading-and-rolling-back-on-disk-formats). On an install with no such files this does nothing.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Enabled` | bool | `true` | Write the log files of an older format again, one at a time. `false`: they stay set aside as `*.seg.old`, unread, and retention removes each when the period of its own events has passed. |
| `KeepOldFilesDays` | int | `7` | Days an old file is kept, as `*.seg.migrated`, after its events are served from the new one — for a return to the earlier release. `0` keeps none: the old file is removed as soon as its events are served. |

---

## Update check (`Ameto:Updates`)

The server polls the GitHub Releases API and surfaces "new version available" in **Settings → Updates** (admin only). On Windows installs and Linux systemd installs the same tab offers a two-step self-update: **Download** (with progress; SHA-256-verified) and then **Install & restart** on explicit approval. Windows runs the installer silently (the service runs as LocalSystem — no UAC); Linux swaps the binaries in place and exits non-zero so systemd's `Restart=on-failure` starts the new build. One conditional (ETag) request per interval; `304 Not Modified` responses don't count against GitHub's rate limit.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Enabled` | bool | `true` | Set `false` on air-gapped hosts to skip the check entirely. |
| `CheckIntervalMinutes` | int | `60` | Minutes between checks (clamped to ≥ 15). |
| `GitHubRepository` | string | `"AMeto-Labs/AMeto-Observability"` | `owner/repo` whose Releases are polled. |
| `WatchtowerUrl` | string | `""` | Docker only: address of the [Watchtower](https://github.com/nicholas-fedor/watchtower) that replaces the container when an admin clicks **Update**, e.g. `http://watchtower:8080`. Empty = no button, only a hint. |
| `WatchtowerToken` | string | `""` | The same value as Watchtower's `WATCHTOWER_HTTP_API_TOKEN`. Without it the address is not used, with a warning at startup. |

### Updating a Docker install

A container cannot replace itself. With `WatchtowerUrl` and `WatchtowerToken` set, **Settings → Updates** offers one button, **Update to v…**: Ameto asks Watchtower for the update, Watchtower pulls the image and recreates the container with the same settings, and the page says when the new version answers. When the container was not replaced, the page says why (no newer image, a refused token) or points to Watchtower's log, which has the details of a failed pull or start.

- The services, the label and the token are in `install/docker/docker-compose.example.yml`.
- The container has to run a moving tag (`:latest`); a pinned version has nothing to update to.
- The image of a release can appear a few minutes after the release itself. Until then the answer is "no newer image": try again.
- Watchtower gives an update ten minutes, and the page waits a little longer. On a link too slow for that, pull the image by hand once (`docker compose pull ameto`): the click then only replaces the container.
- The click updates every container that Watchtower watches. With `WATCHTOWER_LABEL_ENABLE` and `WATCHTOWER_SCOPE`, as in the example, those are the ones with both labels.
- Another Watchtower on the same host: keep the scope. At its start a Watchtower removes the others of its own scope, and one without a scope removes the others without one.
- Watchtower holds the Docker socket, which is root on the host. Ameto never gets it, only the token; keep Watchtower's port unpublished.
- Without the two settings, update by hand: `docker compose pull ameto && docker compose up -d`.
- The data stays on its volume. What the first start of a new version does with files of an older format: [Upgrading and rolling back](#upgrading-and-rolling-back-on-disk-formats).

---

## Replication options (`Ameto:Replication`)

Symmetric replication: each node replicates its own flushed cold segments to all healthy peers. No leader election. A node is **healthy** if its last successful ping was within 30 s.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Enabled` | bool | `false` | When `false` the node runs standalone (all replication endpoints/services skipped). |
| `SeedNodes` | string[] | `[]` | Peer base URLs to probe on startup. Further peers are discovered via ping exchange. |
| `LocalAddress` | string | `"http://localhost:5341"` | This node's publicly reachable base URL, used by peers to push segments/pings back. Set to the real hostname when clustering. |
| `ProbeInterval` | TimeSpan | `"00:00:10"` | How often to ping known peers. |
| `PushTimeout` | TimeSpan | `"00:01:00"` | Per-segment HTTP push timeout, applied **separately** to the request/headers exchange and to reading a failed response's body — so a single push can take up to twice this value against a stalled peer. If the body read times out, the response classification is kept and the quoted body is marked `…(body read timed out)` rather than dropped. |
| `Secret` | string | `""` | Shared cluster secret, sent as `X-Ameto-Replication` on every ping and push and checked by every replication endpoint. **Required for any cluster:** with it empty the receiver refuses every replication request with `401`, so nodes configured without it will probe and push forever while replicating nothing. Set the same value on every node, preferably via an environment variable (`Ameto__Replication__Secret`) rather than `config.yml`. |
| `MaxSegmentBytes` | long | `536870912` (512 MB) | Largest segment body this node **accepts** from a peer. Read on the receiving side: a body over it is answered with `413` and nothing is written. It replaces the framework's 30 MB request-body default, which a pushed body can clear: a push carries a hot-tier level segment — merged segments are never offered to peers — and one flush starts from a 64 MB budget (`Ameto:HotTier:MaxSizeBytes`) with the segment's own compression the only thing between that and the wire. The 512 MB default is larger than anything this system builds, so a legitimate body is never what this limit refuses. |

### Example — two-node cluster

**Node 0**:
```yaml
Ameto:
  NodeId: 0
  HttpPort: 5341
  Replication:
    Enabled: true
    Secret: "one-shared-value-on-every-node"   # without it every ping and push is answered 401
    LocalAddress: "http://node0:5341"
    SeedNodes: ["http://node1:5341"]
```

**Node 1**:
```yaml
Ameto:
  NodeId: 1
  HttpPort: 5341
  Replication:
    Enabled: true
    Secret: "one-shared-value-on-every-node"   # must MATCH node 0's
    LocalAddress: "http://node1:5341"
    SeedNodes: ["http://node0:5341"]
```

---

## TLS

```yaml
Ameto:
  HttpPort: 5341
  SslCertPath: "/etc/ameto/cert.pfx"
  SslCertPassword: "changeme"
```

The certificate is hot-reloaded on every new TLS handshake — replace the `.pfx` on disk and new connections pick it up without restarting.

---

## Upgrading and rolling back: on-disk formats

### Log segments (`*.seg`), v7 → v8: logs written by earlier releases are written again in the background

From this release a log segment holds its events as pages of columns, and is format v8. Searches, counts and alert rules read v8 only. The log segments earlier releases wrote (v4 to v7) are set aside at the first start and **written again as v8 in the background, one file at a time, the newest first**: the events of a file are served again once that file is done. Metrics and traces are not affected.

**What the first start after the upgrade does.** Every log segment of an older format is renamed from `*.seg` to `*.seg.old` and left on disk, byte for byte. Its events are not in searches, counts or alert rules until the file has been written again (below). The server says so once, in one Warning naming how many files and how many bytes; the log store is `available`, not `degraded`. Events the earlier release had accepted and not yet written to a segment when it stopped are not lost: the write-ahead log's format is unchanged, and they are written into v8 segments. A file that cannot be renamed at that moment (another process holds it) stays under its name, unread, and the next start renames it. A merge the earlier release had not finished — its `*.seg.mergemanifest` is still beside its output, which happens whenever a source was being read when the merge committed — is left exactly as it was: its files are renamed like the rest and the manifest stays, for a rollback to finish; of such a merge only the output is written again, and the files it was merged from are kept as copies. Where the output is not written again (below), its manifest is emptied and the files it was merged from that still wait as `*.seg.old` are written again instead, each by itself. The events of a file that no longer waits — one the merge had already removed, or one that an earlier try at the output, which then failed, had already put with the kept copies — are then in that output only, and are not served. An output that was written and could not be put in place is tried again, a few times and then at every start; until it is in place the events of its merge are not served.

**How the files are written again.** A background task takes one `*.seg.old` at a time, the one with the newest events first, writes its events into a v8 segment under the same node, the same number and the same file name, checks that every event is there, and serves it. Then it rests for as long as the file took (1 to 30 seconds), so over any stretch it takes at most half of one thread. It takes the turn a merge takes, so the two never run together, and one flush slot's share of memory. It does not start a file while log ingest is spilling, while memory use is at `RamTargetPercent`, or while the storage limit is passed; it looks again a quarter of a minute later. A file is also not started while the data volume has less free space than the file's own size and 64 MB more: that file is passed over for five minutes, and the smaller ones are written meanwhile. What was asked of the events since the upgrade holds for these too: a deletion by a filter is applied as a file is written (the events it asked to remove are left out), a message template or an exception longer than `Ingestion.MaxEventMessageBytes` / `Ingestion.MaxEventExceptionBytes` is cut to it with the usual mark, and the terms of levels and services and the storage limit apply to the new segment as to any other. The server log says when the work begins, every ten minutes while it goes on, and when it is done; `GET /api/diagnostics` shows it at any moment (`logsMigrationState` and the fields beside it). See [Log migration](#log-migration-ametologmigration) for the two settings.

**The old file is kept for a while.** Once its events are served, the old file is renamed `*.seg.migrated` and kept for `LogMigration.KeepOldFilesDays` (7 by default), for a return to the earlier release. Retention removes it after those days, or sooner if the period of its own events passes first; the storage limit removes these copies before it removes any log file, and they are not in the count an administrator is asked to confirm. `logsMigratedCopyBytes` in `GET /api/diagnostics` is the disk they hold (inside `logsStorageBytes`). They can be deleted by hand at any time, with the server running or stopped. A deletion by a filter rewrites the segments that are served, and not these copies or the `*.seg.old` files: delete those files to have such events off the disk before their days pass.

**A file that is not written again** stays as `*.seg.old`, with one Warning that names it: one that cannot be read as the format it names, one that holds a block larger than this host reads at once, one whose file name is not the segment its header names, and the output of an unfinished merge (above) that cannot be written again or one of whose source files is served already. So does every file while `LogMigration.Enabled` is `false`. Retention removes each `*.seg.old` that is still there when the period of its own events has passed — by the newest timestamp and the lowest level the file holds, the rule a served segment goes by. Until then the files hold disk: `logsOldFormatBytes` in `GET /api/diagnostics` is how much (it is inside `logsStorageBytes`), and every later start says it in one Information line. To free the disk sooner, delete the `*.seg.old` files, with the server running or stopped; a `*.seg.mergemanifest` left beside one goes by itself once its file has. A file past its period that retention cannot delete (its permissions, or a process that holds it) is reported in one Warning per run of the server — how many, and why the first could not go — and tried again at every pass.

**Rolling back.** Stop the server, rename the `*.seg.old` and the `*.seg.migrated` files back to `*.seg`, and start the earlier release: it reads them as before, and finishes a merge it had left unfinished from the manifest still beside it. Where a `*.seg` file of the same name is already there, it is this release's v8 copy of the same events — the file written again in the background, or one written from a write-ahead log the earlier release had only half flushed when it stopped. The earlier release reads only the old one and this release only the v8 one: keep the one for the release you are going to under the `.seg` name, and the other aside under a different name. (If such a file could not be renamed at the first start, this release removed it to write that copy; those events are then in a v8 segment only.) The earlier release does not read the v8 segments this release wrote. A release from 1.0.7.76 on keeps each under its name, unread, with an Error at every start; an older one renames them `*.seg.corrupt`, to be renamed back by hand before returning to this release. Either way, what this release wrote — everything ingested since the upgrade, and what was still in the write-ahead log when the earlier release stopped — is served again only by a release that reads v8.

**Returning to this release after a rollback.** Every file of an older format is set aside and written again, also one this release had written again before the rollback. Where its v8 segment still stands under the same name, the old file replaced it when it was renamed back, and nothing is stored twice. A v8 segment that a merge has since joined with others keeps its events, though, and they would then be served twice. To avoid that, before starting this release again remove the `*.seg` files the earlier release reported it could not read — they are this release's, and what was ingested between the upgrade and the rollback goes with them — or, at the rollback, rename back only the `*.seg.old` files and leave the `*.seg.migrated` ones as they are: the earlier release then serves only the files that had not been written again.

**A cluster is upgraded as a whole.** A node refuses a log segment in a format it does not read when another node replicates it, in either direction. Each node writes its own files again, the replicas it holds of another node's segments included; nothing is sent between nodes for it.

**The index of a v8 segment.** Each index group of a segment carries, for every page of its rows, a few small filters that say what the page cannot hold: a value of a property, a level, a message template, an exception, a run of characters of a text. A search skips the pages the filters rule out and reads the rest, telling their rows apart with the filter itself; `has(@x)` is answered the same way, from a mark on the pages that hold an exception. The index of earlier releases — a list of rows for every value and every trigram, a bloom filter, and a cache of what was decoded from them — is gone with the segments that carried it, and so are its settings (`Query:IndexCacheBytes`, `Query:IndexCacheIdleEvict`) and its fields in `GET /api/diagnostics` (`indexCache*`, `indexBuildPooledBytes`).

### Log segments (`*.seg`) and write-ahead logs: the exception column holds the client's own bytes

From this release a CLEF event's `@x` is kept exactly as its msgpack arrived — in the hot tier, in the write-ahead log entry and in the segment's exception column — and decoded only where a reader wants a field of it: the index reads the type, the message and the inner type; a filter on `@x.type`, `@x.message`, `@x.stack`, `@x.inner.type` or `@x.inner.message` reads that one field; the events API and the live stream write the JSON straight from the bytes. Before, the value was decoded at ingest into a tree of strings (type, message, stack trace, the inner chain), held in the hot tier that way for up to `HotTier.MaxAge` (about 3.5 KB of UTF-16 per exception against 1.5 KB of msgpack, all of it promoted to the old generation), serialised once into the WAL and once more into the segment, and decoded again for every row delivered. The JSON a client receives is unchanged byte for byte.

**This change moved no format version** (log WAL v6; the segment format was not touched by it — the move to v8 is the section above): the column and the entry carried "the exception as msgpack" before and carry it now. What changes is its *shape*. It used to be the canonical map this server wrote — the keys `type`, `msg`, `stk`, `inner` in that order, the type always present, the chain cut at three levels. It is now whatever the client sent that the decoder accepts: the keys in the client's order, keys the decoder does not know (kept, and ignored by every reader), a `type` that is absent or nil (read as `Exception`), a chain deeper than three levels (read to three), or a legacy plain-string `@x`, kept as the string. A value the decoder would have refused — a `type`, `msg` or `stk` that is not a string, a key that is not a string — still refuses the batch at that event, with the same answer as before; a value it reads as no exception (nil, an empty string, a number) is stored as none. Nothing is rewritten, and no setting is involved.

**This change asks nothing of an upgrade.** Write-ahead logs an older release wrote hold the canonical shape, which is one of the shapes every reader accepts, and are replayed as before; so were its segments, until the v8 format set them aside (the section above). One limit is new: an `@x` longer than `Ingestion.MaxEventExceptionBytes` (1 MB as it ships; never more than 8 MB, one block of the hot tier's exception arena) is stored cut to that limit, a mark at the end of each cut text, where an older release took an exception of any size its request limits let through (a tree of strings, bounded by nothing else; only an `Ingestion.MaxBatchBytes` raised past 8 MB let one that large in). A log or a spill file such a release left behind with a larger one is replayed by the same rule: the event is written, its exception cut to the limit.

**Rolling back past this change alone is safe for the data** (rolling back past v8 is the section above: an earlier release does not read a v8 segment). Every release since 1.0.0 (the one that introduced the structured exception) reads these columns and entries: its decoder already accepted every shape listed above (which is what made keeping the bytes possible), its merge copies the column through or decodes it with that same decoder, and its replay decodes each entry's exception as it always did. A legacy plain-string `@x` written by this release reads there as type `Exception` with the string for a message — exactly what this release serves for it. The one difference an older release can show is on a filter: this release matches `@x.type = 'Exception'` on an event whose `@x` carried no `type`, and so does an older one, because both default it the same way. No log line, no reserved id and no drained file is needed for this change; the WAL and span-WAL rules below still apply to their own formats.

### Log write-ahead logs (`wal/*.wal`, `wal/*.spill`), v5 → v6

Format v6 adds the event's **trace context** — trace id and span id, 24 bytes after the entry header, only for an event that has them — so an event replayed out of a WAL keeps its link to its trace. Under v5 every replayed event came back with no TraceId and no SpanId. That was a crash's price; with spill files, which are WALs replayed into segments in ordinary operation, it would have been the price of every overloaded minute. For the same reason v6 carries, in the entry itself, a **message template that no row of the log's `.pool` file can hold**: one outside a saturated template pool (past 65 536 distinct templates and services, or 16 Mi characters of their text — an OpenTelemetry source whose log bodies are rendered messages gets there quickly) or longer than the 16 384 characters a pool takes, or past what one request may add to the pool (256 new texts or 16 Ki characters), in each entry that uses it, or one longer than a row's 65 535 bytes, once per log, in the first entry that uses it. Under v5 such an event replayed with an empty template, or one cut short. An event's `@service` outside a saturated pool travels in its entry the same way (it was logged, replayed and despilled with no service), and the hot tier keeps such a name beside the event, so it is served, filtered, counted and flushed with it. An entry with neither is a v5 entry byte for byte.

**Upgrading needs nothing.** A v5 (or v4, v3) log an older release left behind is replayed at the first start as before, without trace context. A replay is also sized from the log itself now, not only from `HotTier.MaxSizeBytes`: a restart that lowered the setting used to replay into a tier too small for the log, and the events that did not fit were not replayed — without a word.

**A log a start cannot replay** is read again in the same run. The start logs `WAL recovery failed for … — the log is kept and read again in the background`, with the reason (out of memory, the file held by a backup agent or scanner, a disk too full for the segments), and the log is handed to the despill — the same background writer that drains spill files — which reads it again, waiting 15 s after a failure and twice as long after each further one, up to 10 minutes, until its events are in segments. Until then they are durable but not served, and `/api/diagnostics` counts the log in `logsSpillFilesPending`. Before this release such a log waited for the next start. A log whose flush a crash cut short — some of its level segments already in place — goes the same way at every start (`WAL …: its flush got some levels out before the process stopped`), once the startup scan of the segments has finished. If that scan fails, or cannot open a level an earlier run wrote of the block, the log stays on disk for the next start instead, with a Warning (`Spilled block … is kept in … until the next start`), and `logsSpillFilesPending` is not 0 until then. One entry cannot hold a log back any more: an entry whose bytes verify but whose exception cannot be decoded is written without its exception, the rest of the event whole, and one Error per log says how many (`Log …: N event(s) are written to segments without their exception …`, with the first one's time and level). Nothing needs repairing; the log is written and removed as usual. Such an entry used to fail the replay at every start, and the despill of a spill file for ever.

**Rolling back** to a release before v6 **needs the spill files drained first.** That release keeps a v6 log it finds (`WAL … is format v6, newer than this release reads (v5): left in place, not replayed`, see below) rather than deleting it, and reserves the segment ids the log names, so its events come back once this release runs again — they are only not served meanwhile. `*.spill` files are another matter. The older release knows nothing of them: it does not read them, and it does not reserve the segment ids each one is to be written into, so it can hand those ids to its own segments. When this release starts again it takes a level written under such an id for the spilled block's own and skips it (and a completion marker the older release left under the same id makes it drop the whole block unread): **acknowledged events lost, with no warning.** So, to roll back: stop the senders; restart this release and wait until `/api/diagnostics` shows `logsSpillFilesPending: 0` — it counts a block until it is in segments, the one being despilled included — and `wal/` holds no `*.spill` file; stop it; then downgrade. The same figure covers the WALs a start does not replay as it starts — one whose flush a crash cut short, and one whose replay failed (see above): the despill writes those too, after the startup scan of the segments, and, on the server, after the index writer is wired (at most 30 s from the start), so a start that logs no `WAL recovery: replayed` line can still have them in hand. Their events are not served until the despill has read them; wait for 0 whatever the start logged. If 0 does not come and the log holds `Spilled block … is kept in … until the next start`, fix the cause the startup scan logged and restart.

### Log write-ahead logs (`wal/*.wal`), v4 → v5

Every log event the hot tier holds is also in a write-ahead log, which the next start replays into segments after an unclean stop. A log whose flush the stop cut short — some of its level segments already moved into place — is written by the despill instead, once the startup scan has read those segments: the scan sets a torn one aside, and the despill writes that level again from the log (the replay, which runs before the scan, used to skip it for being there, and its events were in no segment anyone serves). Format v5 adds the event's **service** to each entry — a 2-byte index into the intern pool, whose text the log's `.pool` file keeps beside the templates — so an event replayed after a crash gets its `@service` back: an OTLP event's resource `service.name`, a CLEF event's `@service` or `service.name`. Under v4 a replayed event came back with no service — missing from `@service` filters, from the per-service counts and from the event JSON, while the same events flushed normally carried it. An entry grows by 2 bytes, about 0.4–0.7 % of a typical event.

**Upgrading needs nothing.** A log an older release left behind (v4, or v3) is replayed at the first start as before, its events without a service, as they always came back; the logs this release writes are v5. Segments, pool files and flush markers keep their formats.

**Rolling back is not symmetric.** No earlier release reads v5. Every release since v1.0.3 checks a log's version, and at its first start deletes every v5 log in `wal/`, with its `.pool`, without replaying it and without a log line.¹ That costs nothing when the logs are empty, which is what a *clean* stop of this release normally leaves: it flushes the hot tier into segments first. It costs every event the logs still held — acknowledged to their senders and in no segment, up to a hot tier's worth per log (`HotTier.MaxAge`, 5 minutes, or `HotTier.MaxSizeBytes`, 64 MB, by default) — after an *unclean* stop (crash, kill, power loss), after a stop that logged `the WAL replays the tier on the next start` (the final flush failed, or found no flush slot within the shutdown budget) or `hot-tier flush(es) still running after` (a flush outlasted the shutdown budget), or with a flush still failing (`Segment flush failed`) when the process stopped. To roll back safely, stop the senders (or take the node out of their path), stop this release, and start it once more. A start that logs `WAL recovery: replayed N events from …` found a log that was not empty and replays it into segments as it starts. Two other lines say a log is written LATER, in the background, by the despill: `WAL …: its flush got some levels out before the process stopped` (a flush a crash cut short — written once the startup scan of the segments has finished and, on the server, the index writer is wired, at most 30 s from the start) and `WAL recovery failed for … — the log is kept and read again in the background` (a replay that failed — read again as soon as the despill runs when no level of its block is on disk, without waiting for the startup scan, and once the scan has finished when an earlier run had published some; then retried with a growing pause, from 15 s up to 10 minutes; find out why — a backup agent or scanner holding the file, a full disk — the Error says). Until the despill has read such a log its events are not served, and `/api/diagnostics` counts it in `logsSpillFilesPending`: wait until that shows 0. If it does not, and the log holds `Spilled block … is kept in … until the next start`, fix the cause the startup scan logged and restart. Then stop it again, still without traffic, and repeat until a start logs none of these lines and the figure is 0, then downgrade.

¹ Releases v1.0.0–v1.0.2 (log WAL v2) check no version: they read a v5 log with their own layout, which mostly ends in nothing replayed and the same delete, and can also produce garbage events or abandon the rest of that start's replay. A rollback that far also crosses segment formats.

From this release on, a log written by a *later* release — a format this one does not know — is **kept**, not deleted: it stays in `wal/` with its `.pool`, its block of segment ids is reserved, and an Error names it (`WAL … is format vN, newer than this release reads (v5): left in place, not replayed`). The release that wrote it replays it when it starts again. Rolling back to this release from a later one therefore does not cost the events in its logs; they are not served while this release runs, and come back with the later release. A *clean* stop of the later release can leave such a log with nothing in it — the empty log its final flush opens. Its header then records no entries, and it is kept the same way but logged at Information (`… its header records no entries …`), not as an Error.

### Span write-ahead log (`traces/spans.wal`), v1 → v2 → v3

The span WAL gained a CRC32C per entry (format v2), and then a longer file header (format v3, 32 → 64 bytes; the entries did not change). The header now records a commit's move of the spans that arrived while a flush was writing its segment, so a process killed in the middle of that move is **finished at the next start** instead of losing them — under v2 such a kill lost every span behind the point the move had reached: spans acknowledged to the exporter and in no segment. A start that finishes such a move logs a Warning beginning `Span WAL at … finishing the relocation`; that is the recovery working, not damage. The header also carries its own checksum: a header that does not verify has its generation rebuilt from the entries, with an Error containing `header does not verify`, instead of hiding every span behind a damaged generation. The log is still not fsynced between flushes: a power loss can still cost the spans since the last flush — including, if it strikes while a commit is moving them, the spans that move was carrying.

The first start of a release that writes v3 **upgrades** an existing v1 or v2 log in place (a copy to `spans.wal.upgrade.tmp`, then an atomic rename) — every span it holds is kept and replayed. A v2 log is copied up to its first entry that does not verify, which is where v2 itself stopped replaying; a v1 log's entries get the checksum they never had. The upgrade cannot repair what a crash under the old release already cost: a v2 log killed inside a commit's move has no record of that move, and the spans behind it are lost to the upgrade exactly as they were to v2. The rename is made durable before the log is used — write-through on Windows, an fsync of the directory on Linux (macOS gets a plain fsync); if that sync fails, a Warning says so, and until the file system commits the rename on its own a power loss can bring the old log back under the name. If the upgrade cannot complete (a full disk, or an antivirus scanner holding the copy open), the server still starts: the log stays in its old version for that run — committing the way that version did, without the record — an Error beginning `The span WAL at` is logged, and the upgrade is retried at the next start. It does not start when the open of the log itself fails — on Linux, a volume that cannot hold the whole file (see [the WAL's disk space](#log-ingest-acknowledged-means-written) above) — or when the log cannot be replayed: a Critical `Span WAL replay failed — the trace engine does not start`, and the log is kept as it is for the next start to replay. It used to go on with an empty hot tier, and its next flush committed the log over every span the replay had not read.

**Rolling back is not symmetric.** A release older than v3 — every release before this one, v2 ones included — does not know the v3 layout: it treats `spans.wal` as a foreign file and **re-initialises it**. That costs nothing only after a *clean* stop **whose log has no Error containing `final span flush`** — i.e. neither `The final span flush did not finish within 30s — the WAL replays the tier on the next start` nor `Final span flush failed — the WAL replays the tier next start`: then the final flush drained the log into a segment. A stop that logged either of those (the flush overran its 30-second shutdown budget, or failed) left the hot tier in the log, and so does an *unclean* stop (crash, kill, power loss); in both cases the spans the log held and no segment did are **lost** by the rollback. To roll back safely, stop the newer release first and search its log for `final span flush`; if the stop was unclean or either Error is there, start it once more and stop it again until it stops without one, then downgrade. A log that stayed v1 or v2 because its upgrade failed (the Error above) is read by a release of that version as it is.

### Metric write-ahead log (`metrics/metrics.wal`), v1 → v2

The metric WAL gained a CRC32C per entry, and per series record in `metrics.wal.pool` (format v2). After an unclean stop, replay now ends at the first entry that does not verify instead of replaying a torn one as a real point — the way a garbage point stamped in the year 2116 came back on every restart and was flushed into permanent `.mts` files. An entry grows by 4 bytes (48 → 52 for a scalar point), the file header from 32 to 64: it now records a commit's move of the surviving points, so a process killed in the middle of that move is finished at the next start instead of losing them, and it carries its own checksum — a header that does not verify has its counters rebuilt from the entries, with an Error, instead of hiding them. The log is still not fsynced between flushes: a power loss can still cost the points since the last flush; what it can no longer do is turn what a v2 log wrote into garbage.

The first start of a release that writes v2 **upgrades** an existing v1 log in place (a copy to `metrics.wal.upgrade.tmp`, then an atomic rename) — every point it holds is kept and replayed. The upgrade cannot repair what a crash under the old release already tore: a v1 entry has no checksum, so the upgrade computes one over whatever the entry holds. It drops the entries v1's own checks refuse — a generation or series index no append could have written, and a timestamp more than a day in the future (a Warning counts those) — but a torn v1 entry whose fields all look plausible is indistinguishable from a real point and is carried over, as the old release would have replayed it. The pool is not rewritten: its records say which version they are, so the old ones stay readable beside the new. The rename is made durable before the log is used — write-through on Windows, an fsync of the directory on Linux (macOS gets a plain fsync); if that sync fails, a Warning says so, and until the file system commits the rename on its own a power loss can bring the v1 log back under the name. If the upgrade cannot complete (a full disk, or an antivirus scanner holding the copy open), the server still starts: the log stays v1 for that run, an Error beginning `The metric WAL at` is logged, and the upgrade is retried at the next start. It does not start when the open of the log itself fails — on Linux, a volume that cannot hold the whole file (see [the WAL's disk space](#log-ingest-acknowledged-means-written) above), or a pool the file system does not answer for (the open no longer reads a pool it could not read as one cut short, which dropped every point) — or when the log cannot be replayed: a Critical `Metric WAL replay failed — the metric engine does not start`, and the log is kept as it is for the next start to replay. It used to go on with an empty hot tier, and its next flush committed the log over every point the replay had not read.

**Rolling back is not symmetric.** A release older than v2 does not know the v2 layout: it treats `metrics.wal` as a foreign file and **re-initialises it** — and, the log being empty then, empties `metrics.wal.pool` too. Every point the log held and no `.mts` file did is **lost** by the rollback:

- after an *unclean* stop (crash, kill, power loss): every point since the last flush;
- after a *clean* stop: none, provided the final flush ran and nothing arrived behind it. The stop runs a final flush that writes the hot tier to `.mts` and empties the log of what it wrote, but metric ingest stays open while it runs, so points that arrive during that flush are logged and left for the next start; and a stop whose log has the Error `Final metric flush failed during shutdown` or `Failed to flush metric hot tier` left the whole tier in the log.

To roll back safely, stop the exporters sending to this node (or take it out of their path), then stop the newer release and check its log for those two Errors. Start it once more: a start that logs `Recovered N metric point(s) from the write-ahead log` found the previous stop's log not empty — stop it again (still without traffic) and repeat until a start logs no such line, then downgrade. A log that stayed v1 because its upgrade failed (the Error above) is read by the older release as it is.

### Span segment attribute blooms (`traces/*.trc`), hash v1 → v2

Every span segment carries a small bloom filter per block of 4 096 spans, which lets a TraceQL attribute query (`{ .db.system = "mssql" }`) skip blocks that cannot match. From this release the bloom records each value by its **culture-independent text** (`0.375`, `-3`, `1E+21`, `True`) folded the way TraceQL compares strings, instead of the text the server's locale produced — before, a segment flushed under a comma-decimal locale (ru-KZ, sv-SE…) and queried under another one could skip the block that held `{ .sampling.ratio = "0.375" }`. The segment format version (v3/v4) does not change: the new blooms follow a marker at the end of the segment's bloom section, behind one empty legacy slot per block.

**Upgrading needs nothing, and costs query time on old segments.** Segments written by an older release keep their old blooms and stay fully readable, and nothing rewrites them for this reason. The old bloom recorded each value lowercased by the casing tables of whichever host wrote it, with numbers in that host's locale, and neither was recorded, so this release trusts an old bloom's *value* only for a literal that is plain ASCII and not number-shaped (`{ .db.system = "mssql" }`). For every other string comparison it checks only that the attribute key is present, which means it reads every block of an old segment that carries the key:

* a literal with **any non-ASCII character**. That includes **every Cyrillic or Kazakh literal** (`{ .city = "Алматы" }`), and Greek, accented Latin, CJK and emoji ones. On a deployment whose attribute values are mostly Cyrillic, that is most value queries.
* a literal that looks like a number with a sign, decimal point, exponent, `NaN` or `Infinity` (`{ .ratio = "0.375" }`, `{ .skew = "-3" }`).

No query loses a row. The cost is read time: measured at about 3.6 ms per 4 096-span block (Release, warm cache), a full 50 000-span segment is about 13 blocks, roughly 45 ms per segment a query reads in full instead of one or two blocks. This lasts until retention expires the old segments (traces retention, `TracesDays`: 14 days by default; see Retention above, or Settings → Retention after first run). Compaction rewrites only small segments, so plan on the whole retention window, not on compaction. Segments written by this release skip blocks for these literals as well. The one exception is a host whose case tables are newer than the ones compiled into the build (a later ICU or .NET): there, a literal containing a character whose casing that host changed checks only the key. The build detects this on its own. It was measured not to happen on Windows with ICU or under the Docker image's invariant globalization; a host with an older ICU than the build's tables is fine as well.

**Rolling back is safe for the data.** An older release finds an empty bloom in each legacy slot, which every release treats as "no bloom — read the block", so on segments written by this release its TraceQL attribute queries read every block — slower, and the same rows. Nothing is rewritten, flagged or deleted by the rollback, and upgrading again restores the skip.

One visible change comes with it: a quoted string compared with a numeric attribute now always compares the number's invariant text, whatever locale the server runs under — `{ .ratio = "0.375" }` matches, and `{ .ratio = "0,375" }` no longer does on a comma-decimal host.

---

## Full `config.yml` reference

```yaml
Ameto:
  NodeId: 0
  DataDirectory: data
  HttpPort: 5341
  BasePath: ""              # URL prefix, e.g. "/ameto"; empty = served at /
  SslCertPath: ""
  SslCertPassword: ""

  Limits:                   # ignored in a container
    CpuCores: 0               # logical processors; 0 = no limit
    MemoryMB: 0               # megabytes, 512 or more; 0 = no limit

  RamTargetPercent: 85

  HotTier:
    MaxSizeBytes: 67108864    # 64 MB
    MaxAge: "00:05:00"        # hh:mm:ss
    FlushConcurrency: 0       # 0 = auto (cores/2, 1-3, within the memory for builds and tiers)
    SpillEnabled: true        # flush behind and every slot busy: spill to wal/*.spill (false: wait, then 503)
    SpillMinFreeDiskBytes: 1073741824   # 1 GiB left free on the data volume by a spill

  Indexing:
    MaxPropertyFlattenDepth: 5

  Ingestion:
    MaxBatchBytes: 4194304        # 4 MB  (CLEF /api/events)
    MaxEventPayloadBytes: 65536   # 64 KB (per-event properties)
    MaxEventMessageBytes: 1048576    # 1 MB (per-event message template; never more than 8 MB)
    MaxEventExceptionBytes: 1048576  # 1 MB (per-event exception; never more than 8 MB)
    MaxOtlpBatchBytes: 8388608    # 8 MB  (/otlp/v1/*); above 8 MB bodies are no longer pooled
    # MaxOtlpMetricPoints:        # unset (or ≤ 0) = request-body share / 128 B, never below 131 040: ~157 000 at 512 MB; a batch decoding past that many points' worth → 413
    BackPressureWait: "00:00:02"  # how long a log request waits for room before 503 / dropped
    # RingCapacity, PayloadPoolBytes: no longer used (the log ingest ring is gone); ignored if set

  Query:
    # RegexCacheBytes:            # unset = min(64 MB, 12% of the managed-heap limit); patterns asked for longest ago go first
    Timeout: "00:01:00"
    MaxConcurrent: 0              # 0 = auto (cores, 2-16); negative = unlimited
    QueueWait: "00:00:05"

  Metrics:
    # HotTierBytes:               # unset = min(32 MB, 5% of the managed-heap limit)
    # MinFlushBytes:              # unset = a tenth of the tier budget
    # WalInitialBytes:            # unset = the tier budget, capped at 8 MB
    # RewriteBudgetBytes:         # unset = the trace merge share, min(73 MB, 6% of the managed-heap limit), never below 16 MiB
    MaxHotAge: "01:00:00"
    FlushCheckInterval: "00:01:00"
    # ExemplarsPerMetric:         # unset = derived to fit half the tier, clamped [64, 4000]
    MaxExemplarMetrics: 256       # names that may own an exemplar ring
    MaxLabelValuesPerKey: 2000
    MaxTrackedSeriesPerMetric: 50000

  Traces:
    # HotTierMaxBytes:            # unset/0 = min(27 MB, 5% of the managed-heap limit), at least 8 MiB
    # MergeBudgetBytes:           # unset/0 = min(73 MB, 6% of the managed-heap limit), at least 16 MiB
    # RingCapacity:               # unset/0 = 65536 slots (80 B native each)
    # RingMaxBytes:               # unset/0 = RingCapacity x 560 B, scaled by the host's tier share
    IndexBackfill: "Idle"         # Off | Idle | Eager
    SegmentFormatV4: false        # one-way door — see the Traces section
    IndexEnabled: true

  Alerts:
    Enabled: true                 # needs Metrics and Tracing enabled as well
    EvaluateOnDegradedStore: false   # true = evaluate rules on a degraded store's partial data

  Mcp:
    Enabled: true                 # /mcp for AI assistants, and /api/mcp; the rest is set in Settings → AI / MCP

  Retention:
    VerboseDays: 90
    DebugDays: 3
    InformationDays: 90
    WarningDays: 90
    ErrorDays: 90
    FatalDays: 90
    MetricsDays: 90
    TracesDays: 14

  LogMigration:
    Enabled: true             # write the log files of an older format again in the background
    KeepOldFilesDays: 7       # days the old file is kept as *.seg.migrated afterwards (0 = none)

  Replication:
    Enabled: false
    LocalAddress: "http://localhost:5341"
    SeedNodes: []             # e.g. ["http://node1:5341"]
    ProbeInterval: "00:00:10"
    PushTimeout: "00:01:00"
    MaxSegmentBytes: 536870912  # 512 MB — largest segment body this node ACCEPTS
```
