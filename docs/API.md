# REST API Reference

Base URL: `http://localhost:5341` — port from `Ameto.HttpPort`, plus the prefix from
`Ameto.BasePath` when one is configured (default: none). **Every path below is relative to
that prefix**, so with `BasePath: "/ameto"` the ingest endpoint is `POST /ameto/api/events`.
The prefix is additive — the un-prefixed paths keep answering as well — but a reverse proxy
scoped to the prefix will only forward the prefixed form. See
[CONFIGURATION.md](CONFIGURATION.md#serving-under-a-url-prefix).

All responses are JSON unless noted.

## Authentication

### Ingest endpoint (`POST /api/events`)

Uses an **API key** validated from the in-memory `ApiKeyCache` (no JWT, no DB hit on hot path).

Pass the key in any of these ways:

```
X-Seq-ApiKey: <key>
Authorization: apikey <key>
?apiKey=<key>
```

### All other endpoints

Use **JWT Bearer**. Obtain a token via `POST /api/auth/login`, then:

```
Authorization: Bearer <token>
```

SSE endpoints (`GET /api/events`, `GET /api/events/live` and the others that stream) also take `?ticket=<ticket>` in its place, because browsers cannot set `Authorization` headers on `EventSource`: `POST /api/auth/sse-ticket` (with the bearer token) returns a single-use ticket.

### Who may call what

A signed-in user has a role, `viewer`, `manager` or `admin`, and view scopes, Logs, Metrics, Traces and Stats. Which role has what is one table: [ROLES.md](ROLES.md). Below, the **Auth** line of an endpoint names

- a **view scope** (*the Logs scope*): a user who has it, whatever the role, or an **API key** with the right to read that signal, sent as for the ingest endpoint. A key that reads the logs opens what takes the Stats scope too. An administrator has every scope;
- a **role** (*`manager`*): a user of that role or of one above it. No API key;
- **any signed-in user**: every role, and no API key.

A request without a credential the endpoint takes is answered `401`, and one whose credential is good and not enough `403`.

---

## Auth

A sign-in has two parts. The **access token** (a JWT, 15 minutes) goes in the `Authorization` header. The **session** lasts 30 days from its last use and lives in an HttpOnly cookie, `rd_session_<8 hex>` (SameSite=Strict, path `/api/auth`). The suffix is per server, so two servers on one host do not sign each other out. `POST /api/auth/refresh` trades the cookie for a new access token.

A session ends on sign-out, when an admin ends the user's sessions or blocks the account, when the account is deleted, and after 30 days unused. For Google and Microsoft sign-ins, it also ends when the provider stops accepting the account (disabled, deleted, sessions revoked); the provider is asked at most once an hour. A token issued under an ended session is refused on its next request, and an open live tail is cut.

A token that carries more than its user has now, a higher role or a view scope taken from them, is refused the same way, but the session goes on: `POST /api/auth/refresh` gives a token with the rights the user has. What an admin adds comes with the next token.

### `POST /api/auth/login`

Sign in with a local account. Sets the session cookie.

**Body:**
```json
{ "username": "admin", "password": "<password>" }
```

**Response `200 OK`:**
```json
{ "token": "<jwt>", "expiresIn": 900, "role": "admin", "permissions": 15 }
```

**Response `401 Unauthorized`:** wrong username or password.  
**Response `403 Forbidden`:** the account is blocked.

### `POST /api/auth/refresh`

Continue the session named by the session cookie. No bearer token needed, since the access token may already have expired. Replaces the cookie with the session's next one.

**Response `200 OK`:** same shape as login.  
**Response `401 Unauthorized`:** the session has ended. The cookie is cleared.

### `POST /api/auth/logout`

End this browser's session on the server and clear its cookie.

**Response `204 No Content`.**

### `GET /api/auth/oauth/{provider}`

Start a Google (`google`) or Microsoft (`microsoft`) sign-in. The callback sets the session cookie and redirects to `/oauth-callback`, where the page calls `POST /api/auth/refresh`. No token travels in the URL.

---

## Users (admin role required)

### `GET /api/users`

List all users.

### `POST /api/users`

Create a user.

**Body:**
```json
{ "username": "bob", "password": "s3cret", "role": "manager", "permissions": 9 }
```

Roles: `viewer` (the default), `manager`, `admin`: what each may do is in [ROLES.md](ROLES.md). `permissions` is the set of view scopes, as a sum: Logs `1`, Metrics `2`, Traces `4`, Stats `8`; left out, all of them. An administrator has every scope whatever is set.

**Response `200 OK`:** created user object.  
**Response `409 Conflict`:** username already exists.

### `DELETE /api/users/{id}`

Delete a user by ID. Cannot delete your own account. Ends the user's sessions at once.

**Response `204 No Content`** on success.

### `GET /api/users/{id}`

One user, with `blocked` and the user's live `sessions` (signed in, last used, expiry, user agent, IP).

### `PATCH /api/users/{id}/blocked`

Block or unblock an account. Blocking ends every session at once and refuses every sign-in until the account is unblocked. Unlike deleting, it keeps the user's row, so an OAuth domain rule cannot add the person back. You cannot block your own account.

**Body:**
```json
{ "blocked": true }
```

**Response `204 No Content`** on success.

### `DELETE /api/users/{id}/sessions`

Sign a user out everywhere without blocking them.

**Response `200 OK`:**
```json
{ "ended": 2 }
```

---

## API Keys

**Auth:** `manager`, within their own view scopes: a manager gives a key no more than they may see themselves, and a key that covers more they see in the list and neither change nor delete. An `admin` is not limited. See [ROLES.md](ROLES.md#api-keys-of-a-manager).

A key's `permissions` are a sum too:

| Signal | writes | reads | takes the view scope |
|--------|--------|-------|----------------------|
| Logs | `1` | `8` | Logs; to read, Stats as well |
| Traces | `2` | `16` | Traces |
| Metrics | `4` | `32` | Metrics |

### `GET /api/auth/keys`

List all API keys. The full key is never returned after creation — only an 8-character preview.

### `POST /api/auth/keys`

Create an API key.

**Body:**
```json
{ "name": "serilog-prod", "description": "Orders, production", "permissions": 1, "key": null }
```

Omit `key` (or pass `null`) to have one generated, 48 hexadecimal digits. Provide a custom value to use your own. Without `permissions`, or with `0`, the key writes all three signals (`7`) and reads none.

**Response `200 OK`:**
```json
{
  "id": "abc12345",
  "name": "serilog-prod",
  "description": "Orders, production",
  "permissions": 1,
  "key": "3f9c0e…",
  "createdBy": "admin",
  "createdAt": "2026-05-20T10:00:00Z"
}
```

The full key is returned **only here** — store it now.

**Response `403 Forbidden`:** the key would cover more than the caller sees; `error` names the view scopes it takes.

**Response `409 Conflict`:** the value given as `key` is in use by another key.

### `PATCH /api/auth/keys/{id}`

Change a key's `name`, `description` or `permissions`. What is left out stays as it is.

**Response `204 No Content`** on success.  
**Response `403 Forbidden`:** the key covers more than the caller sees, or would.

### `DELETE /api/auth/keys/{id}`

Delete an API key by ID. Whoever uses it is refused from then on.

**Response `204 No Content`** on success.  
**Response `403 Forbidden`:** the key covers more than the caller sees.

---

## Ingestion

### `POST /api/events`

Ingest a batch of log events.

**Auth:** API key (see above).  
**Content-Type:** `application/x-msgpack`  
**Body:** MessagePack array of CLEF maps. Max body size: 4 MB.

| Field | Type | Description |
|-------|------|-------------|
| `@t` | ISO-8601 string | Timestamp (UTC). An event without one, or with one that does not parse as a date and time (one longer than 256 bytes of UTF-8, past the whitespace around it, is not read at all), takes the time the server decoded it: the event is kept, not refused. |
| `@mt` | string | Message template, e.g. `"User {UserId} logged in"`. |
| `@l` | string | Level: `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`. |
| `@m` | string | Ingest-only fallback for `@mt`. Never re-emitted by the server. |
| `@x` | string or object | Exception. String is auto-wrapped; or `{type, msg?, stk?, inner?}` recursive up to depth 3. |
| `@service` | string | The service the event came from. `service.name` is accepted too (what the Serilog sink and older clients send); with both present, `@service` wins whatever the order, and an empty or nil `@service` counts as absent, so a `service.name` beside it still applies. Either way it is stored as the event's `@service` header field, never as a property. A value longer than 1 KiB (1 024 bytes of UTF-8) is cut to its first 1 KiB, at a whole character, before it is stored: a service is an identifier, and it is logged and indexed with every event of its batch. A value that is not a string (a number, a map, an array) under either key is a malformed element: the batch is answered `400` with `failedAtElement` pointing at it, and the elements before it are already ingested (see below). Before `@service` was a header key, a non-string `@service` went through as an ordinary property; a non-string `service.name` was already refused. One name is the server's own: `ameto-mcp`, the service its [record of AI calls](MCP.md#the-record-of-calls) is written under. An event that claims it, in any letter case, is stored under `ingested:ameto-mcp` instead. |
| *(any)* | any | Structured properties. Maps and arrays nested more than 64 deep are stored but not read: see `GET /api/events`. |

**Response `200 OK`:**
```json
{ "ingested": 42, "dropped": 0 }
```

The server answers only once the events are written — in the hot tier and its write-ahead log, or, when the flush is behind, in a spill file (see `HotTier.SpillEnabled` in CONFIGURATION.md). A `200` therefore means the `ingested` events survive a crash or kill of the server process; a power loss can still take the last `HotTier.WalFlushInterval` (2 s) of them. `dropped` counts events over the per-event size limit (each leaves an Error marker event in its place: the dropped event's timestamp, written after the batch's own events, when the store has room for it) and, rarely, events after the first one the store had no room for within `Ingestion.BackPressureWait`.

**Response `503 Service Unavailable`:** `Retry-After: 1`, and the same counts:
```json
{ "ingested": 0, "dropped": 42 }
```
The store had no room for any of the batch's events within `Ingestion.BackPressureWait` (the flush is behind and nothing could take the events: spilling is off, or the data volume is at `HotTier.SpillMinFreeDiskBytes`), writing into it kept failing for that long, or the server is shutting down — or the batches the server holds decoded at once (`Ingestion.MaxDecodedLogBytesInFlight`, while requests wait out that wait) left no room for this one, before it was decoded or while it was. **Nothing was written** — not even the Error markers standing in for events over the per-event size limit, which go in after the batch's own events — so resending the whole batch stores it once. A batch whose events are all over the limit is never answered `503`: no retry could store any of them, so it is answered `200` with every one `dropped`. Serilog.Sinks.Seq and other Seq clients retry a non-2xx on their own.

**Response `413 Payload Too Large`:** body > 4 MB — or a batch that decodes to more than `Ingestion.MaxDecodedLogBatchBytes`: refused before it is decoded when its weight already says so (128 B an event, by the element count of its array header, plus its body — an event can be one byte on the wire), and otherwise the moment its decode would hold more — what it holds is counted as it is taken, the strings of an event's `@x` included, which a body only a few MB long can decode to several times. Nothing of it is ingested; split it. Refusals are logged as a warning at most once a second, with the count since the last.

**Response `400 Bad Request`** — two shapes, and they must not be treated alike:

```json
{ "ingested": 742, "dropped": 0, "failedAtElement": 742 }
```

The body stopped being a CLEF array at element `failedAtElement`. **The events before it are already ingested and stay so.** The server has no de-duplication, so resending the whole batch stores that prefix a second time — and again on every retry. Retry from element `failedAtElement` onward, or drop the batch.

```json
{ "ingested": 0, "dropped": 0 }
```

Nothing landed — the body was not a MessagePack array at all, or it ended short of its `Content-Length`, which is refused whole for exactly this reason. Safe to retry entire. Note that `failedAtElement` is **absent** here: a failure at the array header is deliberately distinguishable from a failure inside element 0, which reports `"failedAtElement": 0`.

**Response `500 Internal Server Error`:** the server's failure — out of memory taking the request in, before anything of it was decoded or written — which a Seq client retries, and the retry stores the batch once. That includes the server out of memory in the request pipeline above the receiver (ASP.NET Core's endpoint and path-base middleware, this server's middleware): the receiver begins only once every frame above it is waiting on it, and when one of them fails it touches nothing of the request — no body read, nothing written, no answer of its own. What remains, rarely: out of memory in Kestrel's own wait for the pipeline, or in a request that reaches the receiver after an asynchronous step on its way down (routing building its matcher, on the first requests after a start). Kestrel then answers `500` while the receiver goes on and writes the batch — a retry stores it a second time — and, since Kestrel reuses the request's context for the next request on the connection, the receiver's own answer can land in that next request's response. It takes a heap too full to set up one continuation at that one point; the log receivers on `/v1/logs` and OTLP/gRPC share it, where an exporter, which does not retry a `500`, counts a stored batch as failed. The same is true of the receiver's own wait for the write's end: out of memory setting that wait up (twice over — the runtime catches the first and ends the process) is answered `500` while the write lands, and a retry stores the batch a second time. So is an out of memory writing the answer itself, once the batch is stored — the request is answered `500` by ASP.NET Core, and the retry stores the batch a second time.

### `POST /v1/logs`, `POST /v1/traces`, `POST /v1/metrics`

Native OpenTelemetry ingestion over HTTP — point any OTLP exporter here (no collector required).
These are the paths the OTLP specification names, which is what an exporter builds by appending
to its configured endpoint. The older `/otlp/v1/…` spellings still work and are the same handler.

**Auth:** API key (same as `/api/events`).  
**Content-Type:** `application/json` (OTLP/JSON) or `application/x-protobuf` (OTLP/Protobuf).  
**Content-Encoding:** none (or `identity`), or `gzip` — which the collector's `otlphttp` exporter sends by default; `x-gzip` is accepted as its alias, and the header is read as the list RFC 9110 defines. Any other coding is `415`. An empty body is an empty request whether or not it says `gzip`.  
**Body:** the corresponding OTLP `Export…ServiceRequest` (`resourceLogs` / `resourceSpans` / `resourceMetrics`). Max body: 8 MB (`Ingestion.MaxOtlpBatchBytes`) — on the wire, and for a gzip body **also once inflated**.

```bash
printf '%s' '{"resourceLogs":[…]}' | gzip \
  | curl -X POST http://localhost:5341/v1/logs -H 'Content-Type: application/json' \
      -H 'Content-Encoding: gzip' -H 'X-Seq-ApiKey: <key>' --data-binary @-
```

**Response `200 OK`:** `{ "ingested": N, "dropped": M }`. For logs it is sent once the records are written — in the hot tier and its write-ahead log, or a spill file — as for `/api/events`, so the `ingested` records survive a crash or kill of the server process; `dropped` counts records over the per-event size limit (each leaves an Error marker event, as for `/api/events`) and, rarely, records the store had no room for within `Ingestion.BackPressureWait`. For metrics, `dropped` counts the points refused while the rest of the batch was taken: one stamped more than 24 h in the future, a histogram point of more than 65 535 buckets, the most the metric WAL holds for one point (a point of several million buckets would not fit any block a reader opens), or a point of more than 256 labels — its own attributes and its resource's together, `service.name` included (a resource whose labels pass 256 with its `service.name` — its attributes other than `service.instance.id` and `telemetry.sdk.*` / `telemetry.distro.*` — refuses every point under it; a point of thousands of attributes used to cost the server half a second of one core each). For traces, `dropped` counts the spans from the first one the span ring had no room for, or could never hold: a refused batch is a prefix.  
`resource.attributes["service.name"]` becomes the event's `@service` (the first one, when it is a non-empty string — it is then not repeated among the event's properties), cut to 1 KiB as a CLEF `@service` is, and filed under `ingested:ameto-mcp` when it claims the server's own `ameto-mcp`; `traceId` / `spanId` are indexed for log↔trace correlation.  
A log record's `body.stringValue` is the event's message template (`@mt`). A sender that puts the rendered text there carries the template beside it, in the record attribute `{OriginalFormat}` — .NET's OpenTelemetry logging does with `IncludeFormattedMessage = true` — and the event is then stored under that template, with the attribute not repeated among its properties. That holds when the attribute (the record's first of that name) is a non-empty string and both of these are so. Every `{hole}` in it — 64 at most — names one attribute of the record, by the text before a `:` or `,`, without a leading `@` or `$`; a name two of the record's attributes carry fills no hole. And its text outside the holes is the body's: the body begins with what stands before the first hole, ends with what stands after the last, and holds the pieces between in their order (a template with no hole is the body itself; a record with no string body, or an empty one, is not compared). Otherwise the body stays the template and the attribute stays a property, so a message is never shown with a hole where its body had a value, nor with a text its body did not have — a template cut short by a limit on attribute values at the sender or in a collector, say. What the page shows of an event stored under its template is that template with the values as they are stored: how the sender wrote a value into the body (`{Elapsed:0.00}`, a `(null)`) is not kept. **Changed in this release:** such records used to be stored under their rendered text, each its own; events stored before the change keep it.  
A **span** is stored with its attributes and with what it has besides them: the text of its status, its events — a recorded exception is one, named `exception` — and its links. Of one span at most 128 events and 128 links are kept, as many as an SDK records by default, and 64 KB of all this: 44 KB of events, 12 KB of links, 8 KB of the status text. Where the events have no more room, the last ones are left out, those that are no exception first: they make room for an exception that comes later, when that is enough for it. A text that is too long for the room there is, a stack trace as a rule, is cut and ends with ` … [truncated by Ameto server: kept N of M B; limit 64 KB a span]`; the type and the message of its exception stay whole beside it, but for a message that is too long itself. An exception that would not fit for all it has besides its type, its message and its stack trace is kept with these three alone. A link that finds no room for its attributes keeps its ids. An event or a link whose bytes cannot be read in a protobuf request is left out by itself; a request with more than 32 of them is refused. How many events and links were left out is said with the span (`GET /api/traces/{traceId}/spans/{spanId}/events`, see [Traces](#traces)). **Changed in this release:** the status text, the events and the links used to be passed over, and the spans stored before the change have none.
A span that says it starts more than an hour after it came is stored earlier, by as much as the clock of its sender is ahead. A span is sent once it has ended, so that is what lies between the time it came and its end. If it is a whole number of quarters of an hour, the sender is taken to give its local time for UTC, and its spans are stored under the time they were at; up to five minutes less are taken for such a number too, as a span may have been on its way for as long, and up to a minute more, as clocks are a little off. Any other clock is measured by the first span that comes from it, which is stored as one that ended when it came, and the next ones that ended as far ahead, from ten minutes less to a minute more, are moved by just as much. So a trace keeps its shape, whichever services and requests its spans came with, unless two of them fall on either side of one of these limits. The span of a long job need not start ahead itself: it is moved with the others if the last span that was moved was of the same clock. Any other span that starts no more than an hour ahead is stored as it was sent, and so is one of a clock that is an hour ahead, give or take a minute, if it was on its way for five minutes at the most. One that says it took longer than a day is measured by its start instead of its end. What a moved span said is in its attribute `ameto.start_clamped`, in UTC; its duration and the times of its events, which are counted from its start, stay as they were sent, and log events are not moved. The server log says once a minute how many spans there were, with the service of one of them and by how much its clock is ahead. **Changed in this release:** such a span used to be stored under the time it said, where no window that ends now has it.

**Response `413 Payload Too Large`:** the body is over `Ingestion.MaxOtlpBatchBytes` (8 MB by default) — whether it declared the size in `Content-Length`, proved it by arriving, or, gzip-compressed, **inflated** past it. The inflated size is decided on bytes already written, so a body that would inflate to gigabytes (deflate reaches ~1032:1) is stopped after at most one limit of output: no single buffer is ever rented past the limit, and the request holds at most the compressed body plus one and a half limits of inflate buffer — one limit when the gzip trailer states the size honestly, one and a half when it understates it and the buffer doubles its way up (about 20 MiB in all at the 8 MB default); that refusal is also logged as a warning (`OtlpGzipTooLarge`, shared with the gRPC receiver), since it is a misconfigured exporter or a probe — at most once a second, with the count since the last line and the latest sender: its API key as `GET /api/auth/keys` lists it (`keyPreview`, never the key) and its remote address. The batch is refused **whole**, before any decoding, so nothing was ingested; the response body is empty. The same refusal over gRPC is `RESOURCE_EXHAUSTED` (8). Split the batch or raise the limit; retrying the same bytes will always be refused.

A **metrics** batch is also `413` when it would decode to more than `Ingestion.MaxOtlpMetricPoints` data points' worth (~157 000 in a 512 MB container). It is weighed before a point is decoded, by a walk that allocates nothing — 128 B a data point, and a histogram point's arrays at the most they can decode to: 24 B a bucket count, 16 B a bound, 160 B an exemplar (an ordinary histogram decodes to a third or a quarter of that), and 32 B for each of a resource's attributes past its first 32, on every point under it (a resource's labels cost nothing per point on the wire and are merged and sorted again for every point, so a per-point label cap alone did not bound them: 131 040 empty points under a 255-attribute resource, under 1 KB gzipped, cost 10–30 s of one core) — because a data point can be two bytes on the wire and ~125 B decoded, and a bucket count one byte and 24 B: a batch inside the byte limit could otherwise decode past the server's heap. Nothing of it is ingested; the response is an OTLP `Status` encoded like the request — `{ "message": "the batch decodes to more data points, buckets and resource labels than this server takes in one request; split it" }` — and over gRPC `RESOURCE_EXHAUSTED` (8) with the same message. Split the batch. Exporters do not retry either answer and the Collector does not split the batch, so the refusal is also logged as a warning (`OtlpMetricsOverBudget`, shared with the gRPC receiver): at most once a second, with the count since the last line, the latest batch's data points and decoded size, the limit, and its sender's key preview and address.

A **logs** batch is also `413` when it decodes to more than `Ingestion.MaxDecodedLogBatchBytes` (by default the request-body share of the heap, at least 32 MiB). A log batch is decoded whole before any of it is written, and it can decode to far more than its wire size: ~128 B for the staged record besides its properties, which begin with a copy of its resource's attributes; bytes that are not UTF-8 are stored as U+FFFD, three bytes for each; and a template or service the intern pool does not take is a string of the record's own. The pool has places for 65 536 distinct templates and services and 16 Mi characters of their text, and gives none back, so it does not take every new one: not a text longer than 16 384 characters; not what is past a single request's share (256 new templates and services, or 16 Ki characters of their text); not one of a service that holds a quarter as much as is still free; and past a service's first 256, or once half the pool is taken, not one it sees for the first time — so that no source can spend the pool for every other. So a batch of many distinct short texts — some 160 000 records or more of distinct bodies under ~48 characters, inside the byte limit — can be refused here although the pool has room, as it was once the pool was full; a template that repeats within the request is a string of its own at every record past the share, too. Split such a batch. An 8 MiB body of empty LogRecords decoded to ~4 M records, ~512 MiB; a 25 KB body of one resource attribute of invalid UTF-8 over 1 528 empty records, to ~100 MB. So the decode counts what it holds as it takes it, and stops the moment the batch would pass the limit. Before that, the body is weighed by a walk that allocates nothing, and refused at once when the weight already passes it: per protobuf record, 128 B plus its own bytes plus its resource's attribute bytes; per OTLP/JSON record, 128 B plus its resource's attributes as they decode — a string by its text, a number 9 B — but not the record's own text (JSON spells a record out at two or more times what it decodes to, so a JSON batch is not refused for the length of its text). Either way nothing of it is ingested; the response is the OTLP `Status` `{ "message": "the batch decodes to more log records and attributes than this server takes in one request; split it" }`, over gRPC `RESOURCE_EXHAUSTED` (8). It is logged as a warning at most once a second, with the count since the last. A logs body that is not a well-formed request is `400` — see below for what of it is ingested.

**Response `415 Unsupported Media Type`:** `Content-Encoding` names a coding other than gzip — `deflate`, `br`, `zstd`, gzip applied twice, anything else. Refused before the body is read, so nothing was ingested. The response carries `Accept-Encoding: gzip, identity` and, encoded like the request (protobuf or JSON), an OTLP `Status` whose `message` names what was sent — the collector prints that message in its own log:

```json
{ "message": "Content-Encoding 'br' is not supported; send gzip or identity" }
```

Switch the exporter to gzip or to no compression; retrying the same request will always be refused.

**Response `503 Service Unavailable`:** the server could not take the batch NOW — including a **traces** batch the span ring took nothing of (the drainer is behind and the ring is full, or the trace store is taking no spans): nothing of it was taken, so the retry stores it once; a batch the ring took part of is `200` with the rest as `dropped` (OTLP's partial success, which exporters do not retry), and so is a batch whose first span is heavier than the whole ring (`Traces.RingMaxBytes`): no retry fits it, and the rest of its batch is dropped with it. The response carries `Retry-After: 1` and an OTLP `Status` message saying which of these it was. An exporter with retry enabled retries a 503 with backoff, so the batch is delayed, not lost: the Collector's exporters do by default (`retry_on_failure`); the OpenTelemetry .NET SDK's exporter does only with `OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY=in_memory` (or `disk`), and without it drops the batch, as it would a `500`.

- **It could not inflate a gzip body**: it ran out of memory doing it (its own or zlib's; this used to be a `400`, which exporters never retry, so the batch was lost), or the body arrived while the server was already holding as many inflated batches as it allows — at most `min(CPU cores, IngestBufferBytes / Ingestion.MaxOtlpBatchBytes)` at once across the HTTP and gRPC receivers, where `IngestBufferBytes` is the memory model's share for request bodies (**2 on a 512 MB container** at the 8 MB default; up to 16 on a large host). It waits up to a second for a slot first. Nothing was read past the compressed body, and nothing was ingested. Uncompressed bodies are never held here — inflating is the only step where a small request can make the server hold a lot of memory.
- **It ran out of memory taking the batch in** — reading, parsing or storing it (`the server ran short of memory taking in this batch; retry`). On a 512 MB container this was the metric WAL's append while a compaction filled the heap: it left the handler as a `500`, and the same failure in a log or trace batch was taken for a malformed payload and answered `400` — neither is retried, so the batch was lost. A metric batch whose WAL append failed was not kept at all. One that ran out after the append, while its points were being filed in memory, is in the log but only partly in memory, and the next flush commits the log without writing the points that were never filed: they survive only a crash in between. The retry is what keeps them, and it stores the points already filed a second time. A trace batch is handed to the ingest ring as it is parsed, so a prefix of it may have been kept, and the retry stores that prefix again. A log batch is decoded whole before any of it is written, so one that ran out decoding kept nothing and the retry stores it once; running out while it is being written is the next item's answer. Either way the batch is stored at least once, where the old answer — `500` for metrics, `400` for logs and traces — kept it at most once. The server logs it as an error (`OtlpOutOfMemory`, shared with the gRPC receiver) at most once a second, with the count since the last line, the route, and the latest exception.
- **The server holds as many decoded log batches as it allows** (`the server is holding as many decoded log batches as it allows; retry`): the log batches decoded and not yet written — waiting for room in the store, most likely — hold `Ingestion.MaxDecodedLogBytesInFlight` with this one (by default an eighth of the heap's limit: 48 MiB on a 384 MiB heap). Answered before anything of it is decoded, or the moment its decode would take the total past that; nothing of it is written.
- **The log store had no room for a log batch** (`the log store is behind and had no room for this batch; retry`): the flush is behind and nothing could take the records within `Ingestion.BackPressureWait` — spilling is off, or the data volume is at `HotTier.SpillMinFreeDiskBytes` — or the server is shutting down, or writing into the store kept failing for that long (out of memory: each failed write wrote nothing, and was tried again until the wait ran out). Nothing of the batch was written — the drop markers standing in for records over the size limit go in after its records — so the retry stores it once.

**Response `400 Bad Request`:** the payload could not be decoded — a gzip body that does not inflate (not gzip at all, or corrupt: refused before any parser sees it, so nothing of it is ingested) or that was cut off before its trailer (refused the same way, unless the cut happens to leave four bytes that read as a plausible size — possible when the stream was stored rather than compressed, and its last bytes are zeros or the low half of a `1.0` double; the parser then sees a message cut short and answers as below), malformed protobuf or JSON, or an attribute value nested deeper than 64 levels. The response body is **empty**: there are no counts on this road. As with `/api/events`, **records decoded before the bad byte may already be ingested** — whether any were depends on where the damage is, by one rule for every road: **logs over OTLP/JSON**: nothing — the weighing walk reads the whole document before a record is decoded, and refuses one that is not well-formed JSON (a string in it that is not UTF-8 — raw bytes, or a `\u` escape of a lone surrogate — is no damage: it is stored with U+FFFD for each bad sequence, as protobuf stores one; it used to stop the decode part way, with the records before it written), and one that is not ONE JSON object — an array, `[]` included, or an empty body — though it holds no record to lose. **Logs over OTLP/protobuf** (HTTP and gRPC alike): nothing when the damage is in the request's framing — the walk follows `resource_logs`, `resource`, `scope_logs` and `log_records` and refuses a length or a tag it cannot follow; when it is inside a record — an attribute's bytes, a value nested too deep — the records decoded before it **are written** before the `400` (gRPC `INVALID_ARGUMENT`) is answered. **Traces**: the parsers write into the ring as they walk, so the spans before the damage may have landed. (**CLEF** on `/api/events` writes the events before the bad element too, and says how many: see above.) So treat a 400 as "some prefix may have landed", not as a no-op, unless it is a JSON logs batch. Logs sent as kvlist or array attribute values are encoded rather than dropped (they used to be silently lost on the protobuf road only).

### OTLP over gRPC

Same three signals, same API key, on a **separate port** — set `OtlpGrpcPort: 4317` in
`config.yml` (or `Ameto__OtlpGrpcPort=4317`). It is **off by default**.

```
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
OTEL_EXPORTER_OTLP_PROTOCOL=grpc
OTEL_EXPORTER_OTLP_HEADERS=x-seq-apikey=<your key>
```

The port is separate because gRPC requires HTTP/2, and without TLS there is no ALPN to negotiate
it — a plaintext listener must be told to speak HTTP/2 and then speaks nothing else. Putting that
on the main port would stop the UI, every `/api` call, the live tail and the container health
check from working, since no browser does HTTP/2 without TLS.

**Encodings:** uncompressed and `gzip`. Anything else is answered `UNIMPLEMENTED` (12) with
`grpc-accept-encoding: identity,gzip`, which is what makes an exporter retry uncompressed. A gzip
message is held to `Ingestion.MaxOtlpBatchBytes` once inflated, as over HTTP, and one cut off
before its gzip trailer is `INVALID_ARGUMENT` (3), not a shorter message.

**Status is in the trailers, not the HTTP status line** — every call answers HTTP 200:

| `grpc-status` | when |
|---|---|
| `0` OK | accepted — for logs, answered once the records are written, as over HTTP; the response carries `partial_success.rejected_…` when records were refused (spans: the ingest buffer was full, or a span heavier than the whole buffer and the rest of its batch with it; log records: over the per-event size limit, or no room in the store within the wait), or when metric points were refused (a timestamp more than 24 h ahead, a histogram point of more than 65 535 buckets, a point of more than 256 labels), with a message saying which |
| `3` INVALID_ARGUMENT | wrong content type, malformed frame, undecodable payload |
| `8` RESOURCE_EXHAUSTED | batch over `Ingestion.MaxOtlpBatchBytes`, a metrics batch that would decode to more than `Ingestion.MaxOtlpMetricPoints` data points' worth, or a logs batch that would decode to more than `Ingestion.MaxDecodedLogBatchBytes` |
| `12` UNIMPLEMENTED | unsupported compression |
| `14` UNAVAILABLE | a gzip message arrived while every inflate slot shared with the HTTP receivers stayed taken for a second, the server ran out of memory inflating it, reading it, or decoding and storing it (a decode that ran out used to be `3`; see the `503` above), or the log store had no room for any of a log batch (nothing written), or the span ring had no room for any of a trace batch (nothing taken), or the decoded log batches the server holds at once left no room for this one (nothing decoded); retried by exporters with retry enabled — the Collector's by default, the OpenTelemetry .NET SDK's only with `OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY` |
| `16` UNAUTHENTICATED | missing or insufficient API key |

---

## Query

### `GET /api/events/{id}` and `POST /api/events/export`

**Auth:** as `GET /api/events`.

`GET /api/events/{id}?t=<@t>` returns one event as JSON. `t`, the event's own `@t`, is required: the event is read out of its millisecond. `404` when it is not stored.

`POST /api/events/export` takes `{ "events": [{ "id": "…", "t": "…" }], "format": "json" }`, with the format `json` (the default), `jsonl` or `csv` and at most 2,000 events, and returns them as a file, newest first. The `X-Ameto-Exported` header says how many of them it holds: events deleted by now are left out. `404` when none is stored. At most four exports are made at once, and no more than searches may run (`Ameto:Query:MaxConcurrent`); one more is answered `503` with `Retry-After`.

---

### `GET /api/events` (SSE stream)

**Auth:** the Logs scope. In the browser, an SSE ticket.

| Param | Type | Default | Description |
|-------|------|---------|-------------|
| `filter` | string | *(match all)* | Seq Filter Expression. It may hold a subquery, `@tr in (select @tr where …)` (see `FILTER_EXPRESSIONS.md`); one that reads the spans, `(select @tr from spans where …)`, takes the right to the traces too, and is a `403` without it; when the subquery had more values than it may use, a `query-error` frame that says so comes after the rows in place of `done`. So does one when a pattern of the filter ran out of time on some values: their events are not among the rows (see `regexMatch` in `FILTER_EXPRESSIONS.md`). |
| `from` | ISO-8601 | *(unbounded)* | Start of time range (inclusive). |
| `to` | ISO-8601 | *(unbounded)* | End of time range (inclusive). |
| `count` | int | `500` | Max events to return (1–10 000). |
| `dir` | `backward`\|`forward` | `backward` | Sort direction. |
| `afterId` | string | *(none)* | Keyset pagination cursor — raw `EventId` uint64 from a previous response. |
| `afterTs` | long | *(none)* | Timestamp ticks paired with `afterId`. |
| `levels` | string | *(all)* | Comma-separated level filter, e.g. `Error,Fatal`. |

**Response:** `Content-Type: text/event-stream`. Each frame: `data: <json>\n\n`. Ends with `event: done\ndata: {}\n\n`. With `Accept-Encoding: gzip` the stream is compressed (`Content-Encoding: gzip`), and still arrives row by row.

Event JSON:
```json
{
  "@t":       "2026-05-20T10:00:00.0000000+00:00",
  "@mt":      "Request {Path} failed",
  "@l":       "Error",
  "@x":       { "type": "System.InvalidOperationException", "message": "Boom", "stack": "...", "inner": null },
  "id":       "123456789",
  "@tr":      "4bf92f3577b34da6a3ce929d0e0e4736",
  "@sp":      "00f067aa0ba902b7",
  "@service": "orders-api",
  "props":    { "Path": "/api/users", "StatusCode": 500 }
}
```

`@x`, `@tr`, `@sp` and `@service` are present only when the event has them. **Changed in this release:** the service is sent as `@service`; it used to be sent as `service.name`, in the same place. An OTLP event no longer repeats it as `props["service.name"]` either — events stored before the change still carry that property.

**Property values JSON cannot hold.** A property that is NaN or ±Infinity is answered as the string `"NaN"`, `"Infinity"` or `"-Infinity"`. (One such event used to end the list it was on with a `query-error`.) Maps and arrays are read 64 deep: one nested further is answered as `null`, and as `"<null>"` inside an array, and filters see it the same way. The event is stored as it was sent. With the event and its `props` around them that is 66 levels of JSON in a list, and one more for each array the answer holds its events in; many JSON readers stop at 64 unless told otherwise (`MaxDepth` of `System.Text.Json`), so a client that reads events with values nested that deep raises its limit.

### `GET /api/query`

Runs a query of any kind — of the log events, of the spans, or of both — and answers with one table: rows of fields, or groups with what they came to. The language is in `FILTER_EXPRESSIONS.md`, under *Queries*.

**Auth:** the scope of what the query reads, in its subqueries too: Logs for `from events`, Traces for `from spans`.

| Param | Type | Default | Description |
|-------|------|---------|-------------|
| `q` | string | *(required)* | The query, e.g. `select @t, @mt from events where @l = 'Error' limit 20`. |
| `from` | ISO-8601 | a day before `to` | Start of time range (inclusive). |
| `to` | ISO-8601 | now | End of time range (inclusive). |

```json
{
  "from": "2026-05-19T10:00:00.0000000+00:00",
  "to":   "2026-05-20T10:00:00.0000000+00:00",
  "kind": "groups",
  "columns": [ { "name": "@tr", "role": "key" }, { "name": "code", "role": "value" } ],
  "rows": [ [ "4bf92f3577b34da6a3ce929d0e0e4736", "00" ] ],
  "scanned": 4,
  "more": false,
  "groupsFound": 1,
  "partial": false
}
```

- `kind` is `rows` when a row is an event or a span, `groups` when it is a group of them. A column's `role` is `field`, `key` or `value`. `scanned` counts the events and the spans that passed the filter.
- A cell is the value as the event or the span has it: a string, a number, a boolean, `null`, an object or an array. A value read by `fromJson` keeps the digits it was written with (`1.50`), and one read by `fromXml` is a string.
- `more` is true when `limit` left rows out. `groupsFound` is there for groups, `omittedColumns` when `select *` had more properties than it shows, `partialReason` when `partial` is true — a limit reached, or a pattern of the filter that ran out of time on some values (see `regexMatch` in `FILTER_EXPRESSIONS.md`).
- A grouped answer, or one ordered by anything but time, that is cut short — by the limit of 2 000 000 matching events, by that of 10 000 groups, by memory, or by the time budget — is partial, and the events read are not necessarily the newest ones. Spans are read from the newest files and pages down, so an answer about them is then of the newest, give or take a page.

**Errors:** `400` with `error` naming the mistake and its position, or saying that the server has no traces (`Ameto:Tracing:Enabled` is off); `403` with `error` naming what the caller may not see; `503` with `Retry-After` when the server is at its search limit; `504` when the budget runs out before there is anything to show.

### `GET /api/query/fields`

The fields there are to ask for, taken from the newest 2 000 events of the last day, or with `?source=spans` the attributes of the newest 2 000 spans. The Query page lists and suggests them.

**Auth:** the Logs scope, or Traces for `source=spans`.

```json
{
  "events": 2000,
  "fields": [
    { "path": "Body", "type": "text", "share": 0.5, "document": "xml", "samples": [ "<Reply><ErrorCode>13</ErrorCode></Reply>" ] },
    { "path": "@Properties['1'].ServiceId", "type": "number", "share": 0.25, "document": null, "samples": null }
  ]
}
```

- `path` is spelled as a query reads it. At most 400 fields are listed, those most of the events have first. A property named like a field of the event itself (`Message`, `Id`) is left out: a query reads the name as that field.
- `type` is `text`, `number`, `bool`, `list` or `time`; `share` is the part of the events that have the field, 0 to 1.
- `document` is `json` or `xml` when most of the field's texts are such documents, and `samples` holds up to four of them.

### Saved queries: `/api/query/saved`

The queries a user keeps by name. Every route is held to the caller's own; a query is passed on as a link, `/query?q=…`, which holds its text.

**Auth:** a signed-in user with the Logs or the Traces scope.

| Route | Body | Answer |
|-------|------|--------|
| `GET /api/query/saved` | | `[ { id, name, query, updatedAt } ]`, by name |
| `POST /api/query/saved` | `{ name, query }` | the saved query |
| `PUT /api/query/saved/{id}` | `{ name, query }` | the saved query |
| `DELETE /api/query/saved/{id}` | | `204` |

**Errors:** `400` when the name (up to 120 characters) or the query (up to 8 000) is missing or too long; `404` when the caller has no such query; `409` when the caller already has one of that name, in any case, or has 200 of them.

### Queries from AI: `/api/query/ai`

The queries an AI profile saved for people over MCP (`queries_save`, see [MCP.md](MCP.md#saved-queries)). One list for everybody; each sees the queries over what they may read. To keep one of your own, save a copy: `POST /api/query/saved`.

**Auth:** a signed-in user with the Logs or the Traces scope; to remove one, `admin`.

| Route | Answer |
|-------|--------|
| `GET /api/query/ai` | `[ { id, name, query, profile, savedAt } ]`, the last saved first. `profile` is the name of the profile that saved it. |
| `DELETE /api/query/ai/{id}` | `204`; `404` when there is no such query |

### `GET /api/events/live` (SSE live tail)

**Auth:** the Logs scope. In the browser, an SSE ticket.

| Param | Type | Default | Description |
|-------|------|---------|-------------|
| `filter` | string | *(match all)* | Filter expression applied to new events. A subquery is refused: it is a question to all the events, and the tail sees one at a time. |
| `from` | ISO-8601 | now | Tail start time. |

Streams matching events continuously. Sends `: keepalive` comments every 250 ms when idle to keep the connection open.

### `GET /api/events/props`

Returns a sorted array of distinct property names seen in the last 24 h (up to 5 000 events sampled).

**Auth:** the Logs scope.

### `GET /api/events/services`

Returns the distinct `@service` values seen, for the services dropdown/filter. (Unchanged shape: a sorted array of strings.)

**Auth:** the Logs scope.

### `GET /api/events/counts`

Header-only log-volume aggregation: bucketed `(time, level[, service])` counts over a time range, without materialising events (powers the volume histogram). Params: `from`, `to`, `bucket` (seconds; default about 120 columns, widened past 2 000), `service`.

Header-only is not free where it has to scan: a scan decodes every block it reads, so its cost is the events it reads, not the columns. A segment that lies wholly inside the window is not scanned when `bucket` is a multiple of 900 s (every Statistics preset's is): it is counted from the segment's summary of events per slot, service and level, read from `counts.db` in the data directory at the coarsest resolution the bucket allows (15 minutes, an hour or a day). New segments carry their 15-minute summary in their own file, which is used until `counts.db` has the row. A segment written by an older version gets its row once, ever: from a background pass that summarises every segment without one at a quarter of a core, a minute after the boot catalog scan has finished and then every ten minutes, or from the first counting request that has to scan it. So a wide window decodes only the segments its two edges cut and walks the newest, not-yet-flushed events in memory, after a restart as before one. A segment the backfill has not reached yet is decoded once, by the first such window, which writes its row. Decoded every time: a segment whose summary could not be built (more than 262 144 slot/service/level cells, 4 096 service names, or 64 KB of them), and every older segment without a row while `counts.db` cannot be opened or written. `GET /api/stats` reports how far the backfill has got (`countsSummaries`). The answer is the same either way. `counts.db` is derived data: deleting it costs one backfill pass. Answers are cached for 20 s by bucket grid. A window wider than **7 days** takes a search slot and runs under the search budget, like `GET /api/events/aggregate`: `503` with `Retry-After` when the server is at its search limit, `504` when the budget runs out. A window of 7 days or less never waits for a slot. Of the Statistics page's presets, `1d` and `3d` stay under the threshold; `7d` asks from its bucket grid, so that window is 7 days plus up to one 2-hour step and takes a slot like `14d`, `1m` and `3m`.

**Auth:** the Logs scope. **Response:** JSON `{ from, to, bucketSeconds, total, buckets[], services[], levels[] }`.

### `GET /api/events/counts/stream`

The same buckets and levels for the events a **filter** matches: the chart above the log list. Params: `filter`, `from` (default: a day before `to`), `to` (default: now), `bucket` (seconds; the same default and widening as above). Server-Sent Events.

Every `data:` frame is the whole answer so far, `{ bucketSeconds, buckets[], countedFrom, total, levels[] }`, with `levels` as above (`{ level, count, points[] }`, only the levels that have an event). `buckets` are bucket starts in unix milliseconds; the first holds `from` and the last holds `to`, and an event outside `from`…`to` is not counted even where its bucket is on the axis. `countedFrom` is the start of the oldest bucket that is counted: every bucket from it on is final, every bucket before it holds zeros that are not a count yet. The stream ends with `event: done`; the last frame before it is the answer.

A filter the event headers answer (none, levels, one service, joined by `and`) is the header count of `GET /api/events/counts`, in one frame, and takes a search slot only past the same seven days. Any other filter is a search of the whole window, and such counts hold at most half of the search slots between them (at least one), so the searches they are drawn beside are not kept waiting by them (with a single search slot there is no half to leave, and a count and a search take turns): it takes a search slot (503 with `Retry-After` when none is free) and the search budget, and is read in about twelve slices from the newest end, a frame after each, so the bars arrive newest first.

A count the budget stops ends with one more frame carrying `partial` (the reason, as text) and then `done`: its counts are complete from `countedFrom` on and absent before it, so a client can say how far back the chart reaches. A count whose pattern ran out of time on some values ends the same way, with `countedFrom` at the first bucket: the events of those values are not counted. When the budget stopped it as well, `partial` says both, and the buckets from `countedFrom` on may lack such events. A count stopped before its first slice has nothing to show and ends with `event: query-error`, as a search does; so does a count that fails after the stream has opened (a read error, the log store closing). The frames are sent under the same budget as the scan: the time a client takes to accept them is the request's time. A syntax error in `filter`, an aggregation, or an unreadable `from`/`to` is a 400 before the stream opens.

**Auth:** the Logs scope. In the browser, an SSE ticket.

### `GET /api/events/groups`

The events a **filter** matches, counted by message template: the Groups view of the log list. Params: `filter` (the list's filter; an aggregation or a filter with a subquery is refused), `from` and `to` (ISO 8601; default: a day before `to`, and now), `limit` (rows in the answer, default 200, at most 1 000), `newOnly` (`true` leaves only the templates first seen inside the range).

**Response:** JSON `{ from, to, total, groups, allGroups, rows[], moreGroups, moreEvents, otherEvents?, trackedSince, countedFrom, partial? }`. A row is one template: `{ template, templateCut?, count, level, services[], moreServices?, firstSeen, lastSeen, isNew?, trend[] }`. Rows come largest first (equal counts in the order of their text); `groups` is how many groups answer the request, and `moreGroups` / `moreEvents` sum the ones past `limit`. `total` is every event counted and `allGroups` every group, whatever `newOnly` leaves out, so a row's share is `count / total`. `level` is the level most of the group's events have (of two with as many, the more severe; `Information` when none of them has a level the server knows). `services` names up to eight, the one with most events first; `moreServices` says there were more. `trend` is the range cut into 24 bars, the oldest first. `template` is at most 2 048 characters; `templateCut` says the template is longer. `from` and `to` are ISO 8601, as they were asked; every other time is unix milliseconds.

`firstSeen` is when the server first saw the template, by a journal it keeps in `templates.seen` in the data directory: for each template that arrives at this server's own door, the time of the first event it took of it and the day of the latest. It is the event's own time, and of a day's events the first to arrive decides: one dated earlier that arrives later the same day does not move it back (the answer's `firstSeen` is still never later than the earliest event counted). It may be long before the range. `isNew` is set when it is inside the range.

The journal answers for what it has been told since `trackedSince` — the first start of a version that keeps it, or a start that found the file missing or not a journal — so a template older than that reads as first seen at its next event. It holds 65 536 templates; past that it gives up the ones longest not seen, and a forgotten template that comes again reads as new. A template whose first event the server stored with its own text — the string pool takes a service's first 256 templates at once and a later one when it comes a second time — is told of too, up to 4 096 new ones a day; these are the first the journal gives up. Texts that are no templates (a message rendered into the template, each one new) take that share and no more, and a template that first arrives after them that day is not `isNew`. Nor is one the journal does not hold for another reason: events that came from a peer by replication, or were written by the server itself. Its `firstSeen` is then the earliest event counted. The file is saved every `HotTier:MaxAge` and at shutdown, and the replay of a write-ahead log after a stop that saved nothing tells the journal of the log's events again. A file another program holds at the start is left as it is and read before the next save; deleting the file costs only what it knew.

The request is a search of the range: it takes a search slot (503 with `Retry-After` when none is free) and the search budget, and reads the range bar by bar from the newest end. One answer keeps apart at most 10 000 templates and 16 MB of their text; events of templates past that are counted in `total` and `otherEvents`, with `partial` saying so. The read stops once 2 000 000 events are counted, or when the budget ends: the answer is then the bars that were read whole, `partial` gives the reason and `countedFrom` the start of the oldest of them — every matching event from there to `to` is counted, none before it. A `partial` that says a pattern ran out of time on some values — alone, or after another reason — is of an answer that lacks their events, wherever in the range they are. A budget that ends before the first bar is a 504, as for a search. A syntax error in `filter`, an aggregation, or an unreadable `from`/`to` is a 400.

**Auth:** the Logs scope.

---

## Search history

Per-user recent (10) + pinned (5) queries, kept separately per page: the events Signals panel,
the Traces history panel, the Metrics history panel and the Query page each see only their own
scope. Every route takes a `scope` — one of `logs`, `traces`, `metrics`, `query` (whose entries
may have 8 000 characters, and a longer one is not kept) — as a query parameter on GET/DELETE
and a body field on POST/PUT. An **absent or empty** scope means `logs` (the pre-scope contract,
so older clients keep working); an **unknown** value is a `400`, not a silent default — a typo
that landed history in the wrong bucket would be invisible. Limits and eviction apply per
(user, scope).

### `GET /api/search-history?scope=traces`
Returns `{ pinned: string[], recent: string[] }` for the caller in that scope.

### `POST /api/search-history`
Record a query — body `{ "query": "@l='Error'", "scope": "logs" }`. → `204`.

### `PUT /api/search-history/pin`
Pin/unpin — body `{ "query": "…", "pinned": true, "scope": "traces" }`. → `204`.

### `DELETE /api/search-history?query=…&scope=metrics`
Remove one entry from that scope. → `204`.

What each page stores: **logs** — the filter expression as typed; **traces** — a TraceQL string
(filter-bar searches are recorded as their synthesised TraceQL equivalent, so any entry replays
through the TraceQL box); **metrics** — the committed builder tuple as
`metric=…&agg=…[&q=…][&gb=…][&filters=…]`, the same encoding the page's own URL uses.

A traces filter-bar search is recorded in the spelling a rule's editor gives its fields in TraceQL (see
[Trace rules](#trace-rules-traceql-measure-groups), «From the Traces page»): a duration bound as the page
sends it to the list — `duration <= 0.5ms`, `duration <= 0ms` — and, for the root's fields with no
service, the root test first: `{ nestedSetParent < 0 && duration <= 900ms }`. A search with a span name,
or with an HTTP class (`5xx`), is not recorded, nor is one the list refuses: a negative bound, one
above the longest a span can last, a Min above the Max as the list rounds them — to whole nanoseconds,
so two bounds inside one nanosecond too — and a status or an HTTP status the list does not know.

> **Changed in this release — what a traces filter-bar search records.** A search of the root's duration or HTTP code with no service was recorded as a condition on any span — `{ duration <= 900ms }` — and replayed wider than it ran; it is now recorded with the root test, and replays to the traces the list showed — but for a status beside it, which the replay reads off the root alone, while the list shows a trace as `Error` when any of its spans failed, and for a trace with two roots, which the replay shows when either of them matches, and the list when the one it read does. A bound that is a part of a millisecond, or a maximum of 0, used to keep the search out of the history; it is now recorded as written. Entries recorded before are replayed as they are.

A trace entry recorded before TraceQL's strings had escapes is rewritten, once, when its owner's page
reads the `traces` scope, into text that asks the same ([Traces](#traces), «Strings in TraceQL»). Two
entries that come to the same text become one, pinned if either was and as recent as the later.

> **Changed in this release — an unknown `status`.** A **traces** entry that compares `status` with anything but `error`, `err`, `ok` and `unset` was replayed as `unset`; it now replays to a query error until it is edited, and so does one that compares `duration` with more than 9223372036854775807 ns — see [Traces](#traces).

> **Changed in this release — `=~` and `nestedSetParent`.** A **traces** entry written with `=~` and a string holding any of `\ . * + ? | ( ) [ ] { } ^ $` now replays as a regular expression, anchored and blind to case, and can find other traces; one that is not a valid pattern replays to a query error. One holding `nestedSetParent` now asks for root spans, where it found nothing — see [Traces](#traces).

> **Changed in this release — TraceQL literals and stray characters.** A **traces** entry is replayed as the text it holds, so one that holds a negative number now answers the question it spells, and one that holds `1.2.3`, a stray `-`, a negative `duration` or a character TraceQL has no meaning for (a pasted `−`, a lone `|`) now replays to a query error until it is edited — see [Traces](#traces).

**Auth:** any signed-in user, for their own history.

---

## Statistics

### `GET /api/stats`

The log store's counters: the segment catalogue summed, with the span of time it covers. Answers `503` with a sentence once the log store has shut down (#95), like every other read of it.

**Auth:** the Stats scope.

**Response `200 OK`:**
```json
{
  "segments": 7,
  "totalEvents": 462345,
  "compressedBytes": 134217728,
  "uncompressedBytes": 1073741824,
  "oldestTimestamp": "2026-09-29T06:12:44.0000000+00:00",
  "newestTimestamp": "2026-11-06T13:22:31.1230000+00:00",
  "countsSummaries": { "segments": 7, "summarised": 7, "asOf": "2026-11-10T09:41:02.5170000+00:00" }
}
```

`oldestTimestamp` / `newestTimestamp` are the earliest and latest event any segment holds, `null` while there are no segments (the hot tier is not counted here — it is not on disk yet).

`countsSummaries` is the counts backfill as of its last pass over a fully loaded catalogue: `segments` in the catalogue then, how many of them have their row in `counts.db` (`summarised`), and when the pass ended (`asOf`). `asOf` is `null` until such a pass has finished in this process, and stays `null` while `counts.db` cannot be opened. Until `summarised` equals `segments`, wide `GET /api/events/counts` windows decode the rest once each; `summarised` also counts the segments recorded as having no summary possible, which every wide window decodes.

The Statistics page draws the other two signals from `GET /api/traces/stats` (the `buckets`, `histogram` and `store=true` additions, see [Traces](#traces)) and `GET /api/metrics/stats` (see [Metrics](#metrics)), with the same `from` / `to` window and the bucket it chose for the log counts (`GET /api/events/counts`). One difference: the trace stats' columns are equal slices of `[from, to]`, so the page sends them the grid's own bounds — the first bucket's start and the last bucket's end — and the Traces band's tiles and rows therefore run to the end of the last bucket, up to one step past a closed custom window's `to` (the Logs and Metrics bands stop at `to`). What each costs: the log counts are a header scan of the segments the window's edges cut and the per-segment summaries of the rest from `counts.db`, cached 20 s and guarded like a search past 7 days; the trace stats are read from the totals each segment keeps of its pages, and from the pages the window's edges cut; the metric stats are one pass over the in-memory catalogue. No raw event, point or span reaches the client for any of them.

---

## Diagnostics

### `GET /api/diagnostics`

Server health snapshot.

**Auth:** `manager`.

**Response `200 OK`:**
```json
{
  "diskFreeBytes": 10737418240,
  "diskTotalBytes": 107374182400,
  "systemRamPercent": 42,
  "ramTargetPercent": 85,
  "memoryLimitBytes": null,
  "processWorkingSetBytes": 134217728,
  "processThreads": 18,
  "processStartedAt": "2026-05-20T09:00:00Z",
  "segmentCount": 7,
  "totalEventCount": 462345,
  "totalCompressedBytes": 134217728,

  "logsStorageBytes": 134217728,
  "logsQuarantinedBytes": 0,
  "logsOldFormatBytes": 0,
  "logsMigratedCopyBytes": 0,
  "logsMigrationState": "idle",
  "logsMigrationWaitsFor": "",
  "logsMigrationWaitingFiles": 0,
  "logsMigrationWaitingBytes": 0,
  "logsMigrationLeftFiles": 0,
  "logsMigratedFiles": 0,
  "logsMigratedEvents": 0,
  "logsMigrationLeftOutEvents": 0,

  "logsAvailability": "available",
  "metricsAvailability": "available",
  "tracesAvailability": "available",

  "ingestAcceptedTotal": 1843229,
  "ingestDroppedOversized": 0,
  "ingestNotWritten": 0,
  "ingestRoomWaits": 12,
  "ingestRefusedTooLarge": 0,
  "ingestTruncated": 0,
  "ingestWalAppendFailures": 0,
  "ingestWriteFaults": 0,
  "logsSpilling": false,
  "logsSpillFilesPending": 0,
  "logsSpillFilesOpened": 3,
  "logsSpilledEvents": 49152,
  "logsDespilledEvents": 49152,
  "ingestBufferPooledBytes": 4194304,
  "ingestBufferBudgetBytes": 134217728,
  "indexMalformedExceptionPayloads": 0,
  "indexOverfullPages": 0,
  "indexGroupsWithCutLists": 0,

  "metricsHotTierBudgetBytes": 20132659,
  "metricsMinFlushBytes": 2013265,
  "metricsWalInitialBytes": 8388608,
  "metricsExemplarsPerMetric": 189,
  "metricsMaxExemplarMetrics": 256,
  "metricsRewriteBudgetBytes": 24159191,
  "metricsExemplarMetricsRefused": 0,
  "metricsLabelPoolStrings": 596,
  "metricsLabelPoolMaxStrings": 16384,
  "metricsLabelPoolSaturations": 0,
  "metricsLabelPoolResets": 0,

  "tracesHotTierBudgetBytes": 20132659,
  "tracesRingCapacity": 65536,
  "tracesRingMaxBytes": 27396096,
  "tracesRingBytesInFlight": 0,
  "tracesRingRefusedForBytes": 0,
  "tracesRingRefusedNoSlot": 0,
  "tracesRingRefusedNoArena": 0,
  "tracesRingRefusedHeldUp": 0,
  "tracesUnpooledSpanNames": 0,
  "tracesUnpooledServiceNames": 0,
  "tracesInternPoolSaturations": 0
}
```

The response carries more fields than are shown here (disk, GC, per-signal storage, ingest counters); **new fields are added without notice**, so parse it permissively.

The memory figure worth watching on a constrained host is a ceiling paired with what is held against it: `ingestBufferPooledBytes` / `ingestBufferBudgetBytes` is request bodies (and the decoded batches of log requests) parked between requests. `logsQuarantinedBytes` is inside `logsStorageBytes` and is the one part retention will never free.

The `logsMigration*` fields follow the log files of an older segment format as they are written again in the background after an upgrade (see CONFIGURATION, "Upgrading and rolling back"). `logsMigrationState` is `"off"` (`LogMigration.Enabled` is false), `"idle"` (no file waits), `"working"`, or `"waiting"` — files wait and none is being written; `logsMigrationWaitsFor` then names what for (memory, the storage limit, free space, a merge, events still to be written). `logsMigrationWaitingFiles` / `logsMigrationWaitingBytes` are the files still to be written again, as the last look found them, and `logsMigrationLeftFiles` the ones that will not be (each named in a Warning). `logsMigratedFiles` and `logsMigratedEvents` count what has been served again since the process started, and `logsMigrationLeftOutEvents` the events a deletion by a filter had asked to remove, which were not written. `logsOldFormatBytes` is the disk the files not yet written again hold, and `logsMigratedCopyBytes` the disk of the old files kept after it; both are inside `logsStorageBytes`.

The log ingest figures: logs are written into the store by the request that carries them — there is no ingest ring for logs any more, and its `ingestArena*`, `ingestPending`, `ingestDroppedNoSlab` and related fields are gone. `ingestAcceptedTotal` counts events written (drop markers included); `ingestDroppedOversized` events over the per-event limit, counted once the request is answered with something its client will not retry — a batch answered `503` is counted by the retry that ends it (the Warning naming the sender is logged with that answer too, at most once a second with the drops since the last one; a drop whose marker the store had no room for, after the batch's own events, is named whatever that limit says — that line is its only record — the first 20 of a request by name, and the rest of them in one line with their count and their total size); `ingestNotWritten` the client's events a request gave up on because the store had no room within `Ingestion.BackPressureWait` (or it was shutting down, or writing kept failing for that long) — a request that wrote none of its batch was answered `503` and its client retries it; drop markers the store had no room for are not counted again here (their drops are, in `ingestDroppedOversized`); `ingestNotWrittenCancelled` the same for a request whose client went away part way through its write — not a store short of room; `ingestWriteFaults` writes that threw (out of memory in the hot tier, most likely) and wrote nothing — each is retried within the wait, and the server log says why at most once a second; `ingestRefusedTooLarge` events the store itself refused as too large — properties no hot-tier chunk can hold, or a row no page of a segment can (28 MB): the rest of the request is written, and a Warning names the service and the sizes of the latest, at most once a second with the count since the last one; `ingestTruncated` events stored with a message template or an exception cut to its limit (`Ingestion.MaxEventMessageBytes`, `Ingestion.MaxEventExceptionBytes`), each counted once — an event of a request when it is written, one of a log written under higher limits as that log is read at a start — the event is kept, the cut text ends with `… [truncated by Ameto server: kept N of M B; limit <the setting>]`, and a Warning names the service and the sizes of the latest, at most once a minute with the count since the last one; `ingestRoomWaits` requests that had to wait for room at all — every tier swap makes the requests writing at that moment wait for it, so it climbs with ordinary traffic, about once per tier per busy client; it is a sign the flush is behind only when it climbs together with `logsSpilling` or `ingestNotWritten`; `ingestWalAppendFailures` events written into the hot tier whose WAL append failed (acknowledged, flushed, but not crash-durable until then — the WAL volume refused writes); at most one per WAL, because after it the tier takes nothing more until a swap gives it a fresh WAL, and the requests behind it wait for that (or spill) rather than being acknowledged from memory. `logsSpilling` says ingest is going to spill files right now because every flush slot is busy; `logsSpillFilesPending` is the backlog of spilled blocks on disk not yet in segments — waiting for a flush slot, being despilled, or waiting to be tried again after a despill that failed — whose events are durable but not yet searchable, together with the write-ahead logs a start hands to the same despill instead of replaying them as it starts (one whose flush a crash cut short, one whose replay failed); `logsSpilledEvents` / `logsDespilledEvents` count events into spill files and out of them into segments since start (an earlier run's spill files included).

The `metrics*` and `traces*` budget fields are the **effective** figures the engines enforce — after an explicit `Ameto:Metrics` / `Ameto:Traces` value, the derivation from the memory limits and the floors — so they are what to read after tuning those knobs; each signal also prints them once at startup (`Metric budgets:`, `Trace budgets:`). They are `null` when the signal is disabled. `metricsRewriteBudgetBytes` is what one chunk of a metric compaction, merge or rollup may hold, taken in turn with the merges of trace files. `metricsExemplarMetricsRefused` counts exemplars dropped because `metricsMaxExemplarMetrics` names already own a ring (a correlation hint, never data). `metricsLabelPool*` is the metric label intern pool: `metricsLabelPoolStrings` of `metricsLabelPoolMaxStrings` distinct label strings held. Churning labels (`k8s.pod.name`, `container.id`, …) fill it over time; a full pool drops nothing, but each label it has not seen then costs its own string on every export. When it is full and an hour has passed since the last reset, it is emptied and refilled from live traffic — series are unaffected. `metricsLabelPoolSaturations` counts the times it filled, `metricsLabelPoolResets` the resets; resets climbing every hour mean the *live* label set is larger than the pool. The span ring's refusals are counted by cause, because they are different problems: `tracesRingRefusedForBytes` is a burst heavier than `tracesRingMaxBytes`, `tracesRingRefusedNoSlot` a drainer that fell behind, or one holding spans the trace store would not take (its Error line says so), and `tracesRingRefusedNoArena` a payload mix the ring's 64 KiB chunks pack badly (see `RingMaxBytes` in CONFIGURATION.md). `tracesInternPoolSaturations`, `tracesUnpooledSpanNames` and `tracesUnpooledServiceNames` say a span-name or service intern pool turns new names away (past half its places it takes a name only when it comes again): nothing is dropped, but each span with a name it does not take keeps a string of its own.

`logsAvailability`, `metricsAvailability` and `tracesAvailability` say whether each store's answers are whole: `"loading"` in the first seconds or minutes after a start, while it reads what it holds on disk; `"available"` after that; `"degraded"` when that startup read ended without reaching everything on disk — it failed as a whole, or left behind a file it could not reach (see [Alert options](CONFIGURATION.md#alert-options-ametoalerts)) — which lasts until a restart, with two exceptions: the trace store tries again in the background what it could not read — such a file, or the directory it could not list — and turns `"available"` once nothing is left to try: each file read, or found damaged, gone or of a newer format, whose window its reads report unreadable for as long as it is not read; and the log store turns `"available"` when all it waited for was the output of an interrupted merge that it could not read at the start, once its background maintenance has decided that output — committed it whole, set it aside torn, or found it gone; `"closed"` once the store has shut down. A degraded store's query endpoints answer from what it has, as a loading store's do — only a closed store answers `503` — so this is where the state shows; its alert rules are not evaluated meanwhile (unless `Ameto:Alerts:EvaluateOnDegradedStore` is set), and the server logs an Error (the trace store, a Warning) at startup saying what was left behind. `metricsAvailability` / `tracesAvailability` are `null` when the signal is disabled.

`indexMalformedExceptionPayloads` counts exception payloads the index could not read as an exception map. Those rows are written but their exception type and message are not indexed, so `@x.type` filters and free-text search miss them once they are flushed — a non-zero value means a producer is writing exception maps this reader cannot read. `has(@x)` still finds such a row when its payload at least opens as a map or a non-empty string; one cut off before that reads as no exception at all, to a scan as to the index. It counts **encounters, not distinct rows**: a row is counted when it is flushed and again at each merge that indexes its page anew (a page a merge moves as it is, is not counted again), and the counter resets on restart. Watch whether it moves, not how large it is.

`indexOverfullPages` and `indexGroupsWithCutLists` count the two places where the log index is bounded, since the process started. A page's filters are sized for at most 131 072 entries; a page with more (one event of megabytes, as a rule) is *overfull*: every entry is still in its filters, so no search misses the page, but the filters answer "maybe" more often and the page is read more often than it need be. A group lists at most 65 536 property names; a group whose rows bring more has its lists *cut*, and a filter on a property such a group does not list reads the group's page filters instead of skipping the group. Neither is an error and neither is logged. A count that keeps growing says which kind of event to look for: very large events (see `Ameto:Ingestion:MaxEventPayloadBytes`, `MaxEventMessageBytes`, `MaxEventExceptionBytes`), or property names that are generated per event.

> **Removed in this release — the index cache's fields.** `indexCacheEntries`, `indexCacheBytes`, `indexCacheBudgetBytes`, `indexCacheHits`, `indexCacheMisses`, `indexCacheIdleEvicted`, `indexCacheNativeBytes`, `indexCacheNativeBudgetBytes`, `indexCacheShedEvicted`, `indexCacheNativeEvicted`, `indexCacheStaleReplaced` and `indexBuildPooledBytes` are no longer in the response: the cache of decoded segment indexes and the pools its builder kept went with the index they served (see [Upgrading and rolling back](CONFIGURATION.md#upgrading-and-rolling-back-on-disk-formats)). A scrape or dashboard that reads them finds them absent, not zero.

> **Changed in this release — `processThreads` counts thread-pool threads.** It now reports `ThreadPool.ThreadCount`; it used to report `Process.Threads.Count`, which snapshots every process on the machine on Windows and allocated a `ProcessThread` object per thread — the single largest allocation in this endpoint. Dedicated threads (the drainer, the flushers, the GC) are **not** in the new figure, so it is smaller than before for the same load. A scrape, alert threshold or runbook calibrated against the old meaning will see a step change after upgrading.

---

## Retention

### `GET /api/retention`

Returns current per-level retention settings (days).

**Auth:** `admin`.

### `PUT /api/retention`

Updates and persists retention settings to SQLite.

**Auth:** `admin` — shortening a window deletes stored data irreversibly.

**Body:**
```json
{
  "verboseDays": 90,
  "debugDays": 3,
  "informationDays": 90,
  "warningDays": 90,
  "errorDays": 90,
  "fatalDays": 90,
  "metricsDays": 30,
  "tracesDays": 14
}
```

Every window is a whole number of days from 1 to 36 500 (100 years); 36 500 is how "keep forever" is spelled. A field left out is **reset to its default** (the values in the example above), not left at its current value: send all eight.

**Response `200 OK`:** updated retention object.

**Response `400 Bad Request`:** a window outside 1…36 500 days; nothing of the request is kept. The body names the field (a value that is not a whole number in the range of a 32-bit integer — `1.5`, `3000000000` — is refused by the request binding with a plain 400, without this body; a number in a string, `"30"`, is accepted):
```json
{ "error": "tracesDays must be between 1 and 36500 days", "field": "tracesDays" }
```

A window a database or a configuration file already holds outside the bounds is clamped into them at startup, with a warning in the server log, and written back.

### `POST /api/retention/run`

Force-runs retention enforcement immediately.

**Auth:** `admin` — this deletes every segment past the current horizon.

**Response `200 OK`:** enforcement result summary.

### `GET /api/retention/services`

Returns the retention terms of services: the services that keep their log events for their own number of days, and what each has stored.

**Auth:** `admin`.

**Response `200 OK`:**
```json
{
  "unreadable": false,
  "services": [
    {
      "service": "payments-api",
      "verboseDays": null,
      "debugDays": null,
      "informationDays": 365,
      "warningDays": 365,
      "errorDays": 365,
      "fatalDays": 365,
      "storedEvents": 48213377,
      "oldestEvent": "2026-09-14T08:15:00+00:00"
    }
  ]
}
```

- A cell that is `null` uses the level's term from `GET /api/retention`.
- `storedEvents` counts the service's events in segment files; what is still in memory is not counted, and a file that cannot be read at the moment is left out. `oldestEvent` is the start of the quarter-hour the oldest of them lies in, `null` with none.
- `unreadable` is `true` when the table in the database could not be read. Until it is saved again no log event is removed for its term — the levels' own terms included — because a service that keeps its events for longer can no longer be told from the rest. The server log says so at startup. The server reads the table again by itself, at most twice a minute, and takes it as soon as it reads.

### `PUT /api/retention/services`

Replaces the whole table of services' terms.

**Auth:** `admin` — a shorter term deletes stored events irreversibly.

**Body:** every listed service, in the order to show them; a cell left out or `null` is empty.
```json
{
  "services": [
    { "service": "payments-api", "informationDays": 365, "warningDays": 365, "errorDays": 365, "fatalDays": 365 },
    { "service": "gateway", "verboseDays": 1, "debugDays": 1, "informationDays": 7, "warningDays": 30 }
  ]
}
```

A term is a whole number of days from 1 to 36 500. A service is named exactly as its events name it (case matters), by a name of 1 to 1 024 bytes; at most 1 000 services, each once.

How a term is kept:

- An event of a listed service whose cell is set is kept for that many days, counted in quarter-hours. Every other event is kept as before: its file goes when the file's newest event has passed the level's term.
- A **shorter** term also removes events that are already stored. They go at an hourly pass once they are a day past the term, and the pass then removes everything in that file that is past its term; a file all of whose events are past their terms goes at once.
- A **longer** term keeps what is still stored; it cannot bring back what was removed.
- Removing events from a file means writing the file again without them, between merges. A file too large to be written again within the server's merge memory keeps its events until all of it is past its term; the server log names it.
- An event past its service's term is in no answer from the quarter-hour the term runs out: search, the chart, groups, aggregations, alerts and the MCP tools leave it out, though its file holds it until the pass that removes it has run — up to a day and an hour later. `storedEvents` goes on counting it until then. Hidden, not removed: a term made longer again, or taken away, before that pass shows the event again.
- What is still in memory and not yet in a segment file is not hidden: an event sent with a time already past its service's term is shown until it is flushed to a file.
- `GET /api/events/counts` keeps an answer for 20 seconds, so a chart can count such an event for that long after a term is saved.

**Response `200 OK`:** the saved table, as `GET /api/retention/services` answers it.

**Response `400 Bad Request`:** a table that cannot be saved; nothing of the request is kept. The body names the cell by its path:
```json
{ "error": "informationDays of 'gateway' must be between 1 and 36500 days, or empty", "field": "services[1].informationDays" }
```

A field the table does not have — a misspelt `warningDay` — is refused with `400` as well: read as an empty cell it would put the level's term in the place of the one meant.

**Response `409 Conflict`:** the table could not be read when it was last shown (`unreadable: true`, no services) and can be read now. Nothing is saved — the save was made without the terms that are there — and the table that was read is in force. Read it with `GET` and make the change again.

A cell the database already holds outside the bounds is read as the longest term, 36 500 days, with a warning in the server log: a term taken as shorter than it was would remove events for good.

### `GET /api/storage-limit`

Returns the storage limit of logs, what the log files and the disk take now, and what the limit has done.

**Auth:** `admin`.

**Response `200 OK`:**
```json
{
  "enabled": true,
  "maxLogBytes": 214748364800,
  "minFreeBytes": 21474836480,
  "logBytes": 152793513164,
  "quarantinedBytes": 0,
  "disk": {
    "path": "/data",
    "totalBytes": 549755813888,
    "freeBytes": 338873221939,
    "logsBytes": 152793513164,
    "tracesBytes": 40802189312,
    "metricsBytes": 13314398618,
    "databaseBytes": 644245094,
    "otherBytes": 3328245761
  },
  "lastRemoval": { "at": "2026-12-13T02:00:00+00:00", "files": 6, "bytes": 3328599654 },
  "shortened": [ { "level": "Information", "keptDays": 87, "termDays": 90 } ],
  "unkept": null
}
```

- `logBytes` is every log file on the disk: the segments, the write-ahead logs, and the files set aside as damaged or as written by an older release. It is what `maxLogBytes` is compared with. `quarantinedBytes` is the part of it that is damaged files set aside (`*.seg.corrupt`): counted, and never removed for the limit.
- `disk` is the disk that holds the log files, and `path` the server's data directory on it. `otherBytes` is the rest of what is on it — whoever wrote it, and what the file system keeps to itself — so the six parts with `freeBytes` add up to `totalBytes`. Traces, metrics and the database are shown for comparison: the limit removes log files only.
- `lastRemoval` is the last pass that removed files for the limit, or `null`.
- `shortened` lists the levels whose events the limit removed before their retention term, with the days they are kept for now. A level leaves the list once that has grown back to its term.
- `unkept` is `null` while the limit holds. Otherwise the limit could not be kept at the last pass, because no file with an event of the last day is removed for it, or because the disk has not given back what was removed: `{ "at", "size", "leftLogBytes", "freeBytes", "onlyLastDay", "unfreedBytes" }`. `size` says whether the size is passed (`true`) or the free space is short (`false`); `leftLogBytes` is what the log files take with every file older than a day removed; `onlyLastDay` is `false` when part of that is older events in a file kept for its newest ones, or damaged files set aside. `unfreedBytes` is not 0 when log files were removed for the free space and the disk's free space did not rise by them — a program holds the removed files open, or the volume keeps snapshots; the server then removes nothing more for the same shortfall. A limit that is saved with another size forgets `unkept` until its next pass.

### `PUT /api/storage-limit`

Sets the storage limit. While it is on, the server keeps the log files under `maxLogBytes` and the disk's free space above `minFreeBytes` by removing the log files whose newest event is oldest, whatever their level or service. It checks every hour, and within a minute of either being passed. Events past their retention term go first, and no file with an event newer than a day is ever removed for the limit. A change saved while a pass waits for a merge to end is what that pass removes by.

**Auth:** `admin` — a smaller limit deletes stored events irreversibly, within a minute.

**Body:**
```json
{ "enabled": true, "maxLogBytes": 214748364800, "minFreeBytes": 21474836480 }
```

Both sizes are in bytes, from 0 to 2^50. With `enabled: true`, `maxLogBytes` is at least 1 048 576 and `minFreeBytes` is less than the size of the disk; `minFreeBytes: 0` keeps no reserve. The sizes are kept while the limit is off.

**Response `200 OK`:** the same object as `GET /api/storage-limit`.

**Response `400 Bad Request`:** a size outside the bounds; nothing of the request is kept. The body names the field:
```json
{ "error": "minFreeBytes must be less than the size of the disk, 549755813888 bytes", "field": "minFreeBytes" }
```

### `POST /api/storage-limit/plan`

Says what a storage limit would remove if it were saved now. Nothing is saved and nothing is removed; the Settings page asks it before it saves a limit that is on, and asks the administrator first when the answer names files the limit in force keeps.

**Auth:** `admin`.

**Body:** the same as `PUT /api/storage-limit`, with the same bounds.

**Response `200 OK`:**
```json
{
  "files": 82,
  "bytes": 45741401702,
  "newestAt": "2026-10-11T08:40:00+00:00",
  "savedFiles": 0,
  "unkept": null
}
```

- `files` and `bytes` are the log files a pass would remove for the limit in the body, oldest first, and `newestAt` the newest event among them: nothing later than it is removed. (Files go whole, so an earlier event stays where its file is kept — one that also holds an event of the last day.) `newestAt` is `null` when no file goes. Files past their retention term are not among them — retention removes those whatever the limit is — and the space they give back is counted as free.
- `savedFiles` is the same count for the limit in force. The limit in the body removes more than the one in force when `files` is the larger.
- `unkept` is `null` when the limit would hold once those files are gone. Otherwise the limit would still not be kept with every file older than a day removed: `{ "size", "leftLogBytes", "freeBytes" }`, where `size` says whether the size would still be passed (`true`) or the free space still short (`false`), `leftLogBytes` is what the log files would take and `freeBytes` what the disk would have free (-1 when the disk cannot say).
- A limit that is off, and one that holds now, answer `files: 0` and `unkept: null`. That includes a limit that holds only by the space the disk has yet to give back for files removed earlier; `GET /api/storage-limit` says that state (`unkept.unfreedBytes`) after a pass.

The count is of the moment it is asked for: events that arrive before the limit is saved may cost a file more. It takes the space of files past their retention term as given back at once. On a disk that gives space back late — a snapshot, some network shares — a pass may take files for the free-space reserve that this count does not name.

**Response `400 Bad Request`:** as `PUT /api/storage-limit` answers the same body.

**Response `503 Service Unavailable`:** the server has just started and is still listing its log files; a count of the files listed so far would be taken for the count of them all. Ask again in a moment. The body is `{ "error": "…" }`.

### Deleting events by a filter: `/api/events/deletions`

Removes the log events a filter matches in a time range. It takes two calls: a preview that counts what would go, and a confirmation that repeats the count. A deletion is of what its preview showed — the confirmation carries no filter of its own. Deleted events cannot be restored.

**Auth:** `admin`, for all three endpoints.

#### `POST /api/events/deletions/preview`

**Body:** the filter, and the range as its two ends or as everything stored.
```json
{ "filter": "@service = 'gateway' and @l = 'Debug'", "from": "2026-12-11T00:00:00+00:00", "to": "2026-12-13T14:29:00+00:00" }
```
```json
{ "filter": "@service = 'gateway' and @l = 'Debug'", "allStored": true }
```

- `filter` is a filter of `GET /api/events`, at most 8000 characters, with these left out: a statement (`select …`), a subquery, any comparison of the time (`@t`, `now()`) — the range says when — and a pattern with a lookaround, a backreference, an atomic group or a condition, which may run out of time and so match or not by the load. A filter that says nothing — none, a blank, punctuation alone, a lone `*` — is refused: it would match every event of the range.
- Both ends of the range are included. An end later than now is taken as now: an event that has not arrived yet is not deleted ahead of time.

**Response `200 OK`:**
```json
{
  "preview": 12,
  "filter": "@service = 'gateway' and @l = 'Debug'",
  "from": "2026-12-11T00:00:00+00:00",
  "to": "2026-12-13T14:29:00+00:00",
  "allStored": false,
  "events": 1482906,
  "services": 1,
  "firstEvent": "2026-12-11T00:00:00.1040000+00:00",
  "lastEvent": "2026-12-13T14:28:59.9120000+00:00",
  "files": 31,
  "bytes": 2576980377,
  "seconds": 322,
  "chartFrom": "2026-12-11T00:00:00+00:00",
  "bucketSeconds": 3749.0,
  "counts": [ 24110, 25873, 0 ],
  "samples": [ { "@t": "2026-12-13T14:28:59.9120000+00:00", "@mt": "GET /healthz responded {StatusCode}", "@l": "Debug", "id": "…", "@service": "gateway", "props": { "StatusCode": 200 } } ]
}
```

- `events` is how many events match and are shown to a reader now — the number the confirmation repeats. `services` is how many services they are of, `firstEvent` and `lastEvent` their oldest and newest (`null` with none).
- `files` is the segment files that hold a match, `bytes` their size as stored, and `seconds` a rough time to write them again.
- `counts` is 60 bars of `bucketSeconds` each from `chartFrom`, over what is stored of the range. `samples` is the four newest matches, as `GET /api/events` returns events.
- What the server still holds in memory is written to segment files first, and the preview waits for it up to a minute: the count is of everything the server had taken when the preview was asked for. A server that cannot get those events into files in that time — one that is behind with its writing — answers `503` and counts nothing.
- The server keeps the last preview only, for 15 minutes, and keeps its files out of merges meanwhile. One preview is counted at a time.

**Response `400 Bad Request`:** `{ "error": "…", "field": "filter" }` for a filter that does not parse or is not one a deletion takes, `"field": "range"` for a range that is not its two ends or everything stored. A member the body does not have is refused as well.

**Response `409 Conflict`:** another deletion is still running, or another preview is being counted.

**Response `503 Service Unavailable`:** the server is still reading its log files after a start; it is busy writing the events it holds in memory to files; a merge kept the files for five minutes; it could not read its record of deletions from the database; or it is at its limit of searches (`Retry-After: 5`) — a preview reads as a search does. Try again. **`504 Gateway Timeout`:** the count took longer than ten minutes; narrow the range or the filter.

#### `POST /api/events/deletions`

Confirms the last preview.

**Body:** the preview's number and the count it gave.
```json
{ "preview": 12, "events": 1482906 }
```

From the answer on, the events are in no answer: search, the chart, groups, aggregations, alerts and the MCP tools leave them out. The disk space returns as the files are written again without them, one at a time between merges; `GET /api/events/deletions` says how far that is. A restart goes on from where it stopped, with the events hidden from its first read; a file the server could not open at that start is waited for, not taken for gone.

**Response `200 OK`:** the deletion, as one row of `GET /api/events/deletions`.

**Response `400 Bad Request`:** `events` is not the preview's count (`"field": "events"`), or the preview matched nothing.

**Response `409 Conflict`:** the preview named is not the last one or is older than 15 minutes; a file it counted has since been removed whole (its term, the storage limit); or another deletion is still running. Nothing is deleted: preview again.

What a deletion does not reach:

- An event that arrived after the preview, whatever it matches.
- A file that cannot be written again — damaged, too large for the server's merge memory, one whose matches no longer add up to what the preview counted, or one the server could not take for 24 hours on end. Its matching events stay hidden and go when the whole file is past its term; the deletion ends as `incomplete`, and the server log names the file.
- The copies of the events on replication peers, and the files an older release wrote that are kept until their term.

#### `GET /api/events/deletions`

The deletions made, newest first, at most 100.

**Response `200 OK`:**
```json
{
  "deletions": [
    {
      "id": 7,
      "at": "2026-12-13T14:31:00+00:00",
      "user": "admin",
      "filter": "@service = 'gateway' and @l = 'Debug'",
      "from": "2026-12-11T00:00:00+00:00",
      "to": "2026-12-13T14:29:00+00:00",
      "allStored": false,
      "events": 1482906,
      "filesTotal": 31,
      "filesDone": 19,
      "filesLeft": 0,
      "state": "running",
      "finishedAt": null
    }
  ]
}
```

- `state` is `running` while files are being written again, `done` when every file is, `incomplete` when it has written every file it could and `filesLeft` could not be (they stay hidden), and `stopped` for one a restart could not go on with because its filter no longer reads — the events it had not removed are shown again and stay.
- `from` of a deletion of everything stored is the first moment there is, `0001-01-01T00:00:00+00:00`, with `allStored: true`.

---

## Traces

Distributed-tracing query surface (spans ingested via OTLP). **Auth:** the Traces scope, for all of them.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/traces` | List/search traces (root spans) by service, name, tag filter, duration, time range. `minDurationMs` / `maxDurationMs` bound the root span's duration, both ends included — a decimal number of milliseconds (`250`, `0.5`, `1e-3`, `0`), applied exactly; `status` is `Unset`, `Ok` or `Error`, in any case; `httpStatus` is a class, `1xx` to `5xx`, or one status from `100` to `599`. What cannot be applied is refused with `400` and a sentence naming the parameter — see the note below the table. A row says in `hasRoot` whether the list read the trace's root. `false` is a trace whose root the list did not read; the note below the table names the reasons. How long it lasts is not known — `durationNanos` is 0 and `name` empty — and it passes neither bound. |
| `GET /api/traces/query` | Same, richer query params (tag expressions like `{ db.system = 'mssql' && duration > 200ms }`). A field a span does not carry matches **no** comparison, including a negated one — `{ .attr != nil }` / `{ .attr = nil }` test presence. Nor does a value that cannot be compared: `{ .tenant > 5 }` and `{ !(.tenant > 5) }` both skip a span whose `.tenant` is text (Tempo answers `false` there, so its negation matches; this is deliberate). A quoted string against a numeric attribute compares the number's invariant text — `{ .ratio = "0.375" }`, never `"0,375"` — whatever the server's locale. **Durations:** a literal is a number and a unit — `ns`, `us`, `ms`, `s`, `m`, `h`; without one, nanoseconds — read from its digits, with nothing rounded on the way: `{ duration >= 0.000249ms }` is "at least 249 ns". A span lasts a whole number of nanoseconds, so against `duration` a part of one selects what it says: `>= 1.5ns` from 2 ns, `<= 1.5ns` up to 1 ns, `= 1.5ns` nothing and `!= 1.5ns` every span; a negative one, or one above 9223372036854775807 ns, is a query error. An attribute is compared as a floating-point number, with the one nearest to what the literal spells. **Status:** `status` is compared with `error`, `ok` or `unset`, in any case; `err` is `error`, and anything else is a query error. **Root spans:** `{ nestedSetParent < 0 }` selects the spans with no parent — Grafana Tempo's spelling, the one its Traces Drilldown uses — and `{ nestedSetParent >= 0 }` every other span; `= -1` and `<= -1` also mean a root, `> -1` and `!= -1` a span with a parent, and any other comparison of `nestedSetParent` is a query error (this store keeps no nested-set numbering; `.nestedSetParent`, with the dot, is an attribute). A trace has one root as a rule, so a count of root spans is a count of traces, each placed by its root's start — one sent with two roots is counted twice ([Trace rules](#trace-rules-traceql-measure-groups), «From the Traces page»); a trace whose root has not arrived is not among them. **Exceptions, events and the status text:** `event.exception.type`, `event:name` and `statusMessage`; see Events, below the table. **Regular expressions:** `=~` and `!~` compare `name`, `service` or an attribute with a pattern, **anchored at both ends** as in Tempo — `{ name =~ ".*checkout.*" }` is "contains", and `=~ "ab"` does not find `"xaby"` — and, like every string comparison here, **ignoring case** (Tempo's do not; `(?-i)` in the pattern turns case back on), by .NET's rules, which differ from `=`'s for a few letters: the Kelvin and Angstrom signs match `k` and `å` and `ẞ` matches `ß`, which `=` keeps apart, while the final sigma and the micro sign do not match `σ` and `μ`, which `=` folds together. **In quotes a backslash begins an escape, in backticks it stands for itself** (see Strings, below the table): digits are `` `\d+` `` or `"\\d+"`, a literal dot `` `a\.b` `` or `"a\\.b"`, a word boundary `` `\b` `` or `"\\b"` — `"\b"` is a backspace, which a pattern refuses. `.` stops at a line break, as in Tempo; `(?s)` lets it pass. A string with none of `\ . * + ? | ( ) [ ] { } ^ $` is not a pattern: it is compared as `=` and `!=` compare it. A number or a boolean attribute is matched by the text `=` compares a quoted string with (`"500"`, `"True"`); `.http.status_code =~ "5.."` reads the attribute under that key as it was sent, while `.http.status_code = 500` compares the status the server took from `http.status_code` or `http.response.status_code`. An attribute the span does not carry matches neither `=~` nor `!~`. Matching takes linear time: lookarounds, backreferences, atomic groups, conditionals and `\G` are a query error, and so is a pattern longer than 1 024 characters. A match that runs longer than 250 ms on one value — the mark of a counted repetition inside another, `(.{0,30}){30}`, or of a long one after `.*`, `.*a.{0,800}b.*`, which spends most of it on its first long value — ends the query: `400` with `TraceQL error: …` here, a `query-error` frame on the stream. So do a query's matches that run longer than **5 s all together** — a pattern inside its 250 ms but slow on long values, `.*a.{0,100}b.*` over thousands of 10 KB statements that it does not match — in words that name the slowest match; a stream's pages are one query, and so is an alert rule's read. A query whose client has gone stops at the next span it matches. **A row is of the spans that matched:** `hasRoot` is `true` where the trace's root is among them, and `null` — never `false` — where it is not, as the query cannot tell whether the trace has one; `name` and `durationNanos` are then those of the earliest span that matched. |
| `GET /api/traces/stats` | Aggregate trace stats over a window: `totalTraces`, `errorRate`, `p50LatencyMs` / `p95LatencyMs` / `p99LatencyMs` / `maxLatencyMs`, `throughputRps`, `spanCount`, `serviceCount`, `totalSparkline` / `errorSparkline` (`buckets` **equal slices of `[from, to]`**, default 20, at most 2 000 — not aligned to any clock, so a caller that wants them on a grid sends the grid's own bounds, as the Statistics page does), `histogram` (`boundsMs`, `counts`: the merged duration histogram, the last bucket open — a percentile is placed within the bucket its rank falls in, whose edges are drawn in to the shortest and the longest span counted, so it is never above `maxLatencyMs`) and, with `store=true`, `store` (`spans`, `hotSpans`, `segments`, `fileBytes`, `services`, `oldestStartMs`, `newestStartMs` — the whole store, window or no window; `null` without the flag), and `spanRead`: what the span figures (`spanCount`, `serviceCount`, the percentiles, `maxLatencyMs`, `histogram` — not the trace counts and sparklines) vouch for — `exact` (every span that started in `[from, to]` is counted, and no other), `outsideAtMost` (how many of the spans counted may have started outside the window: always `0`, as every span is placed by its own start), `coveredFromMs` / `coveredToMs` (the window itself) and `unreadable` (part of the window could not be read: the spans there are missing from the counts, not estimated). While the store is still loading what it holds on disk after a start, every window is `unreadable`: the segments on disk are not counted until the load has ended. Spans are counted by their start, both ends inclusive, from the totals each segment keeps of its pages; of the spans themselves only the pages an edge of the window cuts are read. A trace is counted once, whatever segments its spans are in, where its row in the list stands: at its root's start, or its earliest span's when no root has come — to ten seconds, for a trace that lies in segments. |
| `GET /api/traces/latency` | Latency distribution / percentiles by service, over the same counts as `/api/traces/stats`. Each row — `service`, `spanCount`, `errorCount`, `p50Ms` / `p95Ms` / `p99Ms` / `p999Ms` (between the service's shortest and longest span counted), `buckets` — says what it vouches for: `exact`, `outsideAtMost` (`0`, as in `/api/traces/stats`) and `unreadable` (the window's, the same on every row: a row cannot know which service a file it could not read held). The window's word is also in the **`X-Ameto-Span-Unreadable`** response header, `true` or `false` with every array of rows — the only place it is said when no row came of the window: an empty array with `true` is a window that could not be read, not one without spans. A store that is shutting down answers `503` without it; a server that sends its rows without the header predates it. |
| `GET /api/traces/service-graph` | Service dependency graph inferred from spans: `nodes` (`serviceName`, `spanCount`, `errorRate`, `p95Ms`) and `edges` (`from`, `to`, `callCount`, `errorCount`, `errorRate`, `p95Ms`). A `p95Ms` lies between the shortest and the longest of the durations it is of. A call is a span whose parent is a span of another service; nodes and edges are both of the window: a span counts, and so does a call, when it started in it, both ends inclusive. A node whose service has no span in the window, but an edge — the caller began before it —, says `spanCount` 0; a service without an edge is not in the graph. The graph has no word for a part of the window that could not be read: `spanRead` of `/api/traces/stats` for the same window tells. |
| `GET /api/traces/compare` | Compare two traces / time windows. Its spans are those of the next row without what they have besides their attributes. When either was not read whole, the header `X-Ameto-Trace-Incomplete` says which and why: `a=retry`, `b=unreadable`, `a=retry, b=retry` — see the next row. |
| `GET /api/traces/{traceId}` | Full span tree for one trace. When spans of it may be missing from the answer, the header **`X-Ameto-Trace-Incomplete`** says why: `retry` — a storage file that may hold some did not open this time (another process has it, or the store is still loading after a start), and the same request later may find them; `unreadable` — such a file is damaged, gone, left out at the start or of a newer format, and asking again does not help, though a file held at the start is read once it is let go of. A file that did not open is said of every trace of its time, and of one that was not found. One that is open is a reason for the header only when what it could not give may hold spans of the trace. No header: the answer is every span the store holds of the trace. An empty array with the header is a trace that may exist all the same. **What a span has besides its attributes** is said in brief behind them, each member only by a span that has something to say in it: `statusMessage`; `eventCount` and `events`, the first 32 of them as `{ name, at }`, exceptions before the others — `at` is the time from the span's start in nanoseconds, `null` for an event that was sent without one —; `exception`, the `type` and the `message` of the first; `linkCount`. A count of 0 says that the span had some and that none of them is here; the next row says how many. A text is its first 300 characters, a name its first 100, with `…` where there is more; the next row has all of it. |
| `GET /api/traces/{traceId}/spans/{spanId}/events` | All that one span has besides its attributes: `{ statusMessage, events: [ { name, at, attributes } ], links: [ { traceId, spanId, attributes } ], droppedEvents, droppedLinks, leftOutEvents, leftOutLinks }`. Every member is always there, `statusMessage` as `null` when the span has none; the values of the attributes are strings, as in the answer about the trace, where a list or a map is an empty one, and an exception is an event named `exception` with `exception.type`, `exception.message` and `exception.stacktrace`. `dropped…` is how many the sender says that it dropped itself, `leftOut…` how many this server did not keep: see `POST /v1/traces` for its bounds. `404` for a span the store does not hold; with `X-Ameto-Trace-Incomplete`, as above, when it may lie in a file that was not read. |
| `GET /api/traces/{traceId}/flamegraph` | Flamegraph layout for the trace: the root node `{ spanId, name, service, kind, status, totalMs, selfMs, children: [ …nodes ] }`, the root being the first span without a parent (`404` for an unknown trace). A span whose parent was not received stands after the root's own children with `"orphan": true`; a second span without a parent stands there too, without the flag. Neither counts in the root's `selfMs`. `X-Ameto-Trace-Incomplete` is sent as with the trace itself, on a `404` too: the trace was not found, and may be in a file that was not read. When the trace has no span without a parent, the top is an empty node with `"noRoot": true`: no span, its `spanId`, `name` and `service` empty, its `totalMs` what the spans cover, cut down to the microsecond — the trace lasted at least that. `orphan` and `noRoot` are sent only when true. Spans whose parents form a cycle are in no graph; when the trace has no others the answer is `null`. Any depth up to 4 096 levels; a node on level 4 096 that still has children is sent with `children: []` and `"truncated": true` (the only node that ever carries the field), its own `totalMs` / `selfMs` still counting them. |
| `GET /api/traces/{traceId}/logs` | Logs correlated to the trace (via `@tr`). |
| `GET /api/spans/{spanId}/logs` | Logs correlated to a single span (via `@sp`). |

The trace list also streams as Server-Sent Events: `GET /api/traces/stream` (the filters of `GET /api/traces`) and `GET /api/traces/query/stream?ql=` (TraceQL). Each row is one `data:` line carrying **the same JSON bytes** the REST answers carry for it — ASP.NET Core's relaxed encoder: non-ASCII text, `<`, `&`, `'` and `+` go out as UTF-8; `"` and `\` as `\"` and `\\`; control characters as `\n`, `\r`, `\t` or `\uXXXX`; U+2028, U+2029 and characters outside the BMP (a surrogate pair) as `\uXXXX` — so a `data:` line never contains a raw line break of any kind. The stream ends with `event: done` or `event: query-error`.

A TraceQL list — `POST /api/traces/query` and its stream — has **each trace once**. Its row is of every span of the trace the query selects in the window: `spanCount`, `services` and an `Error` status are of all of them, and the span shown is the earliest without a parent, or the earliest. The rows stand by the start of the trace's **earliest** selected span, the newest first; as a rule that is the span shown, whose start is `startTimeUnixNano`. A row that may lack spans of its trace says why in `partial` — `retry` and `unreadable` as above, `limit` for a trace of more than 100 000 selected spans, whose row is then of the newest of them, the root as a rule not among them; for a page whose traces have more than 500 000 between them; and for a page whose traces have more than 1 000 000 spans in all, selected or not. A row without the field is whole. What the search itself could not read — a file that may hold traces of which nothing was found — the stream says in its last event; the `POST` answer has no place for it. The `POST` looks as deep as 100 000 spans of those its filter has to be asked about, and answers with the traces it has met by then: an answer shorter than `limit` may not be all there are. The stream goes on to the end of the window. The stream sends rows as it finds them, so a query over long traces may be silent at first: a trace's row waits until the search has come down to where the trace began. Stopped by its time limit, it sends the rows that waited before it says so.

> **Changed in this release — a trace longer than a page of a TraceQL list, and an answer that is not of the whole trace.** The stream made its rows from the 2 000 newest selected spans at a time, and a trace with spans above and below that cut was a row of the part above: fewer spans than it has, no error when the error was below. Now every row is of the whole trace, at the place of its earliest selected span, so a long trace stands lower in the list than it did. More than 200 traces that begin in one millisecond no longer end the stream as truncated. And a trace whose storage file could not be read was answered as if it had only the spans of the other files: `X-Ameto-Trace-Incomplete` now says so.

> **Changed in this release — the flame graph of a trace with a lost parent.** `GET /api/traces/{traceId}/flamegraph` took the last span without a received parent for the root and dropped every other one, with all that was under it: one lost span in the middle of a trace replaced the whole graph, the real root included. It now sends every such span, under the root or, when the root was not received, under an empty top node. So for a trace without its root **the top node is no longer a span** — `"noRoot": true` tells it — and the nodes with `"orphan": true` are not calls of the node they stand under. A trace with one root and every parent received is sent as it was.

> **Changed in this release — TraceQL durations, an unknown `status`, `httpStatus`, and `=~` over long values.** Each answered a different question from the one written, without a word.
>
> - **A duration is read exactly.** It went through a floating-point number and was cut to whole nanoseconds whatever the operator: `duration = 0.000249ms` asked about 248 ns, and `duration >= 1.5ns` took a span of 1 ns. Now `duration = 1.5ns` finds nothing and `duration != 1.5ns` every span, since a span lasts a whole number of nanoseconds. A `duration` compared with more than 9223372036854775807 ns — it was cut to that — is a query error, and so is an attribute compared with a duration no floating-point number holds (`{ .x < 1e305s }`).
> - **An unknown `status` is a query error.** `{ status = eror }` was read as `status = unset`, and found every span whose status was never set. The message names the word and the three statuses; a number (`status = 2`) is refused the same way.
> - **`httpStatus` is applied or refused.** On `GET /api/traces` and `/api/traces/stream` a value that is neither a class, `1xx` to `5xx` in any case, nor one status from 100 to 599 — `5x`, `50O`, `200,404` — listed no trace, as if none had matched. It is now a `400`, and a `query-error` frame on the stream, with a sentence that says so; `1xx`, which also listed none, is a class like the others. An empty parameter is still an absent one.
> - **`=~` and `!~` read a value to its end.** A pattern with a long counted repetition after `.*`, such as `.*a.{0,100}b.*`, could stop after the first thousand characters of a longer value — once its first values had grown the pattern's automaton to its limit — and answer "no match": `=~` missed such a span and `!~` found it. At that limit the last character of a value of any length could be left out of the answer. And of a value longer than 100 000 characters one character in every 100 000 was read twice, whatever the pattern: `.*TimeoutException.*` missed the word where it lay there, and `.*\d{4}.*` found three digits. A query with such a pattern, or over such values, can return other rows after upgrading, with no error — and a saved alert rule with one may start or stop firing; it can also take longer, or end at the 250 ms or the 5 s it is bounded by.
>
> What this does to a saved alert rule is said under [Trace rules](#trace-rules-traceql-measure-groups); a [Search history](#search-history) entry, a shared link and a saved view replay as the text they hold.

> **Changed in this release — `nestedSetParent`, `=~` and `!~`.**
>
> - **`=~` is a regular expression.** It used to be `=`. A string with any of `\ . * + ? | ( ) [ ] { } ^ $` is now a pattern and can find other spans: `"a.b"` also finds `"axb"`, `"a+"` no longer finds `"a+"` but finds `"aaa"`, `"foo()"` finds `"foo"`, and one that is not a valid pattern — `"a("`, `"(?=a)"` — is a query error. A string without them answers exactly as before. **A query written with `=~` and such a string returns different rows after upgrading, with no error** — in a [Search history](#search-history) entry, a shared `/traces?ql=…` link, a saved view, and in a saved alert rule's filter, which may start or stop firing. `!~`, its negation, is new: it used to be a query error.
> - **`nestedSetParent` is the root test.** It used to be read as the name of an attribute no span carries, so `{ nestedSetParent < 0 }` matched nothing, without a word. It now selects root spans, and any form but the six above is a query error.
> - **Rolling back** to an earlier release reads `nestedSetParent` as that attribute again: `{ nestedSetParent < 0 }` matches nothing, without an error, so an alert rule on it counts 0 — a `count <` rule fires and a `count >` rule goes quiet. It reads `=~` as `=` again, and `!~` is a query error there.

> **Changed in this release — the trace list's duration bounds and status.** `GET /api/traces` and `/api/traces/stream` dropped, without a word, a `minDurationMs` / `maxDurationMs` that was not a whole number above 0, and a `status` that `Enum.TryParse` could not read: the list ran wider than the search asked. The Traces page sends a bound as it is typed, so "at most 0.5 ms" listed every trace.
>
> - **Now applied.** A bound is a decimal number of milliseconds — `250`, `0.5`, `1e-3`, `0` — applied exactly to the root span's duration, both ends included. A part of a nanosecond rounds so the condition stays the one asked: up as a minimum, down as a maximum (`0.0000015` is "at least 2 ns" and "at most 1 ns"). `maxDurationMs=0` lists the traces whose root took no time. **A link or a request with such a bound returns fewer rows after upgrading, with no error** — the rows it asked for. The page's Min and Max fields take 0 and fractions, and send them.
> - **Now refused.** A bound that is not a number, is negative or is above 9223372036854.775807 ms (`long.MaxValue` nanoseconds); a minimum above the maximum, or both inside one nanosecond; a `status` other than `Unset`, `Ok` and `Error` in any case — a number (`2`) and a list (`Ok, Error`) included, which used to be read as a status. `GET /api/traces` answers `400` with a sentence naming the parameter, such as `No span lasts at least 5 ms and at most 2 ms: minDurationMs is above maxDurationMs`; the stream sends the same sentence in a `query-error` frame on a `200`, and the Traces page shows it in its banner. An empty parameter is still an absent one.

**Events in TraceQL.** What a span has besides its attributes is asked for by three names, in any case of their letters, with the operators of an attribute and compared as one is:

| Written | Asks about |
|---|---|
| `event.exception.type` | An attribute of the span's events. A recorded exception is an event, with `exception.type`, `exception.message` and `exception.stacktrace`: `{ event.exception.type = "System.TimeoutException" && service = "orders" }`, `{ event.exception.message =~ ".*did not answer.*" }`. The key behind `event.` is written as the sender writes it |
| `event:name` or `event.name` | The name of an event: `{ event:name = "exception" }` is the spans with an exception |
| `statusMessage` | The text of the span's status |

- **One event is enough.** A comparison or a pattern selects a span when it is true of one of its events. `!=` and `!~` select a span when none of its events has that value and one has another: `{ event.exception.type != "System.TimeoutException" }` is the spans with other exceptions alone. Two conditions joined by `&&` are each asked by themselves, and two events of a span may meet them.
- `= nil` and `!= nil` test presence: `{ event:name = nil }` is the spans with no event, `{ event.exception.type != nil }` those with an event that has an `exception.type`. Nothing else selects a span that does not have what is asked about.
- What was left out or cut when the span was stored is not found: see [Ingestion](#ingestion).
- Of a storage file, a query for a value reads the pages whose index has that value. A text longer than 1 KB, a stack trace as a rule, is not in the index: a query for one reads every page that has such a long text under that name. And a file that an earlier release wrote has no events, but its index does not say so: until its term is over, a query about events looks through its spans in the window as well, and they count towards the number a query may look at.
- Nothing else of an event can be asked about — `event:timeSinceStart` is a query error — and spans are not grouped by an event or by the status text.

> **Changed in this release — `event.…` and `statusMessage` in TraceQL.** A word without a dot in front that TraceQL does not know is the name of an attribute, and these were such words: `{ event.kind = "x" }` asked about an attribute `event.kind` of the span, and asks about its events now. **Such a query returns different rows after upgrading, with no error**, in a saved alert rule's filter too. With the dot, `.event.kind` and `.statusMessage` are the attributes, as they were. A trace rule grouped by `event.kind` without the dot is no longer checked, and the rules list says why.

**Strings in TraceQL** are read as Tempo reads them, by Go's rules.

| Written | Read as |
|---|---|
| `"…"` | Its escapes: `\\` `\"` `\a` `\b` `\f` `\n` `\r` `\t` `\v`, a byte `\x41` or `\101`, a character `\u00e9` or `\U0001f600` |
| `'…'` | The same, with `\'` for `\"`. Tempo has no such string |
| `` `…` `` | As written, to the next backtick; it may hold a line break, and a carriage return in it is dropped |

Any other escape, an unfinished one, a line break in quotes and bytes that are not UTF-8 text are a query error that gives the position. Strings are compared without regard to case, for equality and for order: `<` and `>` on `name` and `service` work as on an attribute. `status` and `kind` are words with no order: they take `=` and `!=` alone, and a `kind` is `server`, `client`, `producer`, `consumer`, `internal` or `unspecified`.

> **Changed in this release — strings, kinds and the order of names in TraceQL.** A backslash used to stand for itself in every kind of quotes.
>
> | A query | Before | Now |
> |---|---|---|
> | `=~ "\d+"`, `=~ "a\.b"` | digits; a literal dot | a query error that says how to write it |
> | `=~ "\\d+"`, `=~ "a\\.b"` | a backslash, then… | digits; a literal dot, as in Tempo |
> | `= "a\"b"` | `a\"b`, with its backslash | `a"b` |
> | `= "C:\new"` | `C:\new` | `C:`, a line break, `ew` — **with no error** |
> | `=~ "\bpay\b"` | the word | a query error |
> | a line break inside `"…"` or `'…'` | part of the text | a query error |
> | `kind = abc` | spans of no kind | a query error |
> | `status > error`, `kind < server` | nothing | a query error |
> | `name > "a"`, `service < "b"` | nothing | the spans whose name comes after, whose service comes before |
>
> **A trace entry in [Search history](#search-history) is rewritten** when its owner's page first reads it, into text that asks the same: `"\d+"` becomes `` `\d+` ``. **A trace alert rule** saved before is read the same way when the server starts, and its row keeps the old text until the rule is saved; the log names each such rule. Its open incidents stay open. One with `kind = abc`, or with an order of `status` or `kind`, is no longer checked, and the rules list says why; an incident it had open stays open until its filter is corrected. A shared `/traces?ql=…` link and a script are not rewritten: one with a backslash or a line break in quotes has to be written anew.
>
> **A rule sent back with the text its filter had** — by a page left open over the upgrade, or by a script that puts the whole rule — keeps what it asks: `PUT /api/alerts/{id}`, and `validate`, `preview` and `test` with its `id`, read exactly that text as it was read then. A request with `"stringEscapes": true`, as the rule editor sends it, says that its filter is written by the rules above, and is read by them. So is any other text, a new rule's filter included.
>
> **After a rollback** text in backticks and text with no backslash mean the same to the older release. `"\\d+"` does not, in a search or in a rule saved since: it asks there for a backslash and finds nothing, without an error. A rule not saved since reads as it did; the groups of one whose text had been translated close once with "rule changed".

> **Changed in this release — traces are stored anew, and what is asked of a window is answered of the window.** Traces an earlier release wrote are no longer read: see [Span segments](CONFIGURATION.md#span-segments-tracestrc-v2-to-v4--v5-traces-written-by-earlier-releases-are-not-read).
>
> - **The service map shows fewer calls over a short window.** Its edges counted every call of every stored segment the window touched, up to a day of them; they are now the calls that started in the window, as its nodes are the spans that did. A call whose caller was written to disk before the called span, or after it, is counted too.
> - **A trace is one row of the trace list, and counted once.** Its row was made of what each stored segment had of it. It now stands at its root's start, with all its spans and services, wherever they are: a trace that began before `from` is not in the window's list, where the part of it inside was a row without a root.
> - **Statistics are exact at both edges of the window** wherever its spans are stored: `outsideAtMost` is `0` in every answer.
> - `GET /api/traces/index`, the coverage of the trace-id index, is gone with that index: every segment now says itself which traces it holds. `tracesMergeBudgetBytes` is gone from `GET /api/diagnostics` with the setting it reported.

> **Changed in this release — a trace whose root the list did not read passes no duration bound.** Its root has not arrived yet: a span is written when it ends, and a root ends last. Or it is in a file, or a part of one, that could not be read. Or the trace began in a system that sends no spans here. Its duration was carried as 0, so every `maxDurationMs` listed it. Its duration is not known, so neither bound does now, and the row says so: `hasRoot: false`. **Under a `maxDurationMs` the list returns fewer rows after upgrading, with no error.**

> **Changed in this release — percentiles lie between the shortest and the longest span.** One was placed between the edges of its histogram bucket, whatever the bucket held: a hundred spans of 6 ms had a p95 of 9.75 ms, above the `maxLatencyMs` beside it. The bucket's edges are now drawn in to the shortest and the longest span counted — in `/api/traces/stats`, `/api/traces/latency`, the service graph, trace alert rules and the MCP tools — so a percentile may read lower, or higher in the bucket the shortest span is in. The last bucket, 30 minutes and up, has no upper edge and was taken to end at an hour: it ends at twice the shortest span in it now (or at that hour, if the shortest is in an earlier bucket), and no later than the longest. **An alert rule on a percentile may fire, or resolve, at the first check after the upgrade on the same data:** `p95 > 8 ms` no longer fires over spans of 6.

> **Changed in this release — TraceQL literals and stray characters.** The lexer had no sign, skipped every character it did not know, and read text that was not a number as `0`; each of those answered a different question from the one written, without a word. A literal now either means the number it spells or the query is refused, and so does a character.
>
> - **Now parses.** A `-` directly before a digit is part of the number: `{ .x = -3 }` asks for −3 and `{ .code < -1 }` for "below −1" — they used to drop the sign and ask `.x = 3` / `.code < 1`. **Such a query returns different rows after upgrading, with no error.** An exponent is part of the literal: `1e3`, `2.5E-1`, `-1e3` (it used to lex as a number followed by a name). A `+` directly before a digit is still a sign that changes nothing (`+3` is 3). An *attribute* compared with a negative duration (`{ .clock.skew < -5ms }`) is an ordinary number comparison against its nanoseconds.
> - **Now a query error.** Text that does not spell a finite number — `1.2.3` (it used to become `0`), `1e999`; a `-` or `+` not directly followed by a digit, outside quotes and attribute names — `.x = - 3` (it used to read as `3`); a negative value against the `duration` intrinsic — `duration > -1ms`, `duration > -5`, and `duration > -0.5ns`, which used to be cut to `0` (no span lasts less than zero, so it used to select every span or none); and **any character TraceQL has no meaning for, outside a quoted string** — the `−` (U+2212 MINUS SIGN) that documentation and chat tools paste, so `{ .x = −3 }` used to ask `.x = 3`; an en dash; `;`; an invisible U+200B; a lone `&` or `|`, so a Tempo pipeline such as `{ … } | count() > 2` is refused where its pipeline used to be ignored. The message names the character and its code point. The REST query (`/api/traces/query`) answers `400` with `TraceQL parse error: …` naming the literal or character; `/api/traces/query/stream?ql=` ends with a `query-error` frame on a `200`, as for any parse error.
> - **Where old text lives.** The traces page replays query text exactly as written: a bookmarked or shared `/traces?ql=…` link, and a per-user trace entry in [Search history](#search-history) (recent or pinned), that holds a refused form now opens on the query error until the text is corrected. Text the page writes itself does not hit the refusals: the filter bar and the attribute menu (`tqlPredicate` in `client/src/app/pages/traces/traces.ts`) already emit a value unquoted only when it matches `-?\d+(\.\d+)?` — the sign glued to its digits, no exponent — or is `true`/`false`, and quote anything else. An entry recorded from a negative value (`.x = -3`) used to replay as `3`; it now replays as what was clicked. A negative **Min/Max ms** typed into the filter bar, a Min above the Max, or a bound above the longest a span can last is not recorded, and the list refuses it — see the note on the duration bounds above; neither is it made into a rule (see [Trace rules](#trace-rules-traceql-measure-groups), «From the Traces page»).

---

## Metrics

Metric query surface (points ingested via OTLP). **Auth:** the Metrics scope, for all of them.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/metrics/names` | Distinct metric names. |
| `GET /api/metrics/catalog` | Metric catalog (name, type, unit, label keys). |
| `GET /api/metrics/stats` | The store for the Statistics page: `from`, `to`, `bucket` (seconds; default about 96 columns, widened past 2 000). Answers `{ from, to, bucketSeconds, buckets[], window: { metrics, bytesWritten, peakBucketBytes, rawBytes, rollupBytes }, store: { metrics, series, segments, segmentsRaw, segments5m, segments1h, bytes, bytesRaw, bytes5m, bytes1h, hotSeries, hotPoints, hotBytes, oldestMs, newestMs }, kinds: [{ kind, metrics, series }], byMetric: [{ name, kind, unit, series, bytes, points[] }], otherBytes, otherPoints[] }`. Every figure comes from the in-memory catalog and the cold tier's segment list: a segment's bytes are spread over the buckets its time range covers, in proportion to the overlap, so a three-month window costs one pass over the catalogue and no file is opened. `byMetric` holds the ten metrics with the most bytes in the window; the rest fold into `other`. `window.metrics` counts metrics with a segment in the window, plus the hot tier's when the window reaches now. `503` with a sentence once the store has shut down; `400` for a malformed bound or `from` after `to`. |
| `GET /api/metrics/query` | Time-series query: `metric`, `agg` (avg/sum/min/max/count), `gb` (group-by label), `filters`, time range. |
| `GET /api/metrics/expr` | Evaluate a metric expression (arithmetic over series). |
| `GET /api/metrics/{name}` | Series for one metric. |
| `GET /api/metrics/{name}/labels` | Label keys for a metric; `…/labels/{key}/values` for a key's values. |
| `GET /api/metrics/{name}/heatmap` | Heatmap buckets for a histogram/gauge metric. |
| `GET /api/metrics/{name}/exemplars` | Exemplars (trace-linked sample points) for a metric. |

**Values JSON cannot hold.** A point's `value` or `sum` that is NaN or ±Infinity — legal in OTLP (an exporter dividing by zero, an empty histogram's mean) — is answered as `null`, per point; the rest of the series and of the answer is unaffected. The same holds for an exemplar's `value` and a heatmap's `bounds` / `counts`. (These used to fail the whole request with a 500, or drop the connection part-way through a large `GET /api/metrics/{name}`.) Aggregations (`sum`, `avg`, `min`, `max`, expressions) reduce over the finite values only; a timestamp where no series has one is `null`. So do a stepped read (`step`) and the 5-minute / 1-hour rollups: a gauge bucket averages its finite samples, a counter or histogram bucket keeps its latest finite sample, and a bucket with none is `null`. `rate` / `increase` keep one point per sample after the first: a non-finite sample's point is `null`, and the next rate runs from the last finite sample. `last` reads each series' latest sample only — a series whose latest sample is non-finite contributes nothing (never an older value), and a group with no finite latest sample is `null`; top-K ranks such a series last. A metric alert rule skips such points, and a window holding nothing else leaves the rule's state unchanged; the server logs it once per rule. `POST /api/alerts/preview` then answers `"value": null, "wouldFire": false`.

**Label keys are unique within a series.** OTLP forbids an attribute key twice on one data point, but exporters send it — the same attribute twice, or `service.name` on the point as well as the resource. At ingest the last value of a repeated point attribute wins, and a point attribute wins over the resource's value for the same key, so a series never carries a key twice. A series stored before this rule is answered with the key once, with its **ordinal-greatest** value — the order the values were sent in was never stored, so this is not necessarily the value ingest keeps today — and `filters`, `groupBy` and alert-rule `labels` match and group it on that same value. For example, a series stored with the point attribute `service.name=api` under a resource `service.name=gateway` is answered and filtered as `service.name=gateway`, while the same series ingested now is `service.name=api` (the point wins): the two are different series.

---

## Alerts

Threshold rules over logs/metrics with webhook/SMTP dispatch and silences. Mapped under the alerts group; all take a signed-in user. Key endpoints: rule CRUD (`GET/POST/PUT/DELETE`), `GET …/state` (firing state), `POST …/{id}/ack`, `DELETE …/{id}/groups/{group}`, `POST …/test`, `POST …/preview`, `…/silences`, `…/maintenance`, `…/history`, and the rules an AI assistant proposes, `…/drafts`.

Three privilege tiers:

| Tier | Role | Endpoints |
|------|------|-----------|
| Read | any signed-in user | `GET` rule list/detail, `…/state`, `…/history`, `…/silences`, `…/maintenance` |
| Ops | `manager`+ | `POST/DELETE …/silences`, `POST/PUT/DELETE …/maintenance`, `POST/DELETE …/{id}/ack`, `DELETE …/{id}/groups/{group}` |
| Manage | `admin` | `POST/PUT/DELETE` a rule, `POST …/test`, `POST …/preview`, `POST …/validate`, `POST …/draft`, `GET …/drafts`, `POST …/drafts/{id}/approve`, `DELETE …/drafts/{id}` |

Rule writes are admin-only because a rule owns its channels, and a channel holds a credential and names the host the server dials on dispatch.

**A rule over a store that cannot answer for everything it holds is not evaluated** — while that store is still loading after a start, while it is **degraded** (its startup read left data on disk unread; this lasts until a restart — or, for the trace store, until its background retries have read or settled what it left, a window of a file it settled read in part from then on, and said so; for the log store, until its maintenance decides an interrupted merge's output — commits it whole, sets it aside torn, or finds it gone — when that is all it waits for), and once it has closed. The rule keeps its state and nothing is sent; see [Alert options](CONFIGURATION.md#alert-options-ametoalerts). `POST …/preview` answers such a rule with `503` and an `error` sentence, with `Retry-After: 5` only while the store is loading. With `Ameto:Alerts:EvaluateOnDegradedStore: true`, rules over a degraded store are evaluated, and previewed, on the data it has.

**Secrets in channels.** Every response redacts channel secrets to `********`. Sending that sentinel back on an upsert means "unchanged" and the stored value is merged in — but only while the channel's destination is unchanged too (webhook URL, SMTP host/port, Telegram chat id, or the whole HTTP-flow step list). Moving the destination while leaving a secret masked returns `400`; re-send the secret to point a channel somewhere new.

Each channel in a response carries `ref`, its place in the stored rule. Send it back with the channel (and `-1` for a channel added since): a masked secret is then kept from that stored channel, so removing a channel before it does not hand it another channel's secret. A channel sent without `ref` is matched with the stored channel at the same position, as before. A mask with nothing stored to keep it from — a webhook header or an HTTP-flow secret under a new name, or any masked secret whose stored channel is not of its kind or holds none — is refused (`400`, `field: "channels"`) rather than saved as `********`; type the value again.

**A secret the server cannot read.** Channel secrets are stored encrypted with the master key ([CONFIGURATION.md](CONFIGURATION.md#alert-options-ametoalerts)). Under another master key, or when the stored value is damaged, such a secret stays in the rule as it is stored. In a response it is `********` like any other, and the channel carries `unreadableSecrets`, the names of those it has: the field (`botToken`, `webhookUrl`, `routingKey`, `password`), a webhook's header, or an HTTP flow's secret. The field is absent from a channel that has none. A rule sent back with the `********` keeps the stored value, so the old key reads it again; a value typed anew replaces it. Nothing is sent to such a channel, and the server log says so for each notification; the rule's other channels are sent to. An email channel without a `username` needs no password and is sent to whatever became of it.

**`POST …/test`** sends a test notification to every channel of the rule in the body and answers `{ "sent": 2, "unreadable": 1 }`: the channels it was handed to, and those that were sent nothing for a secret that cannot be read. When that is all of them, it answers `400`.

### Log rules: filter, measure, groups

A log rule is set by the same filter as the Logs page. Beside it, two optional fields say what to compute, and a third splits the rule into one incident per group:

| Field | Meaning |
|-------|---------|
| `filter` | The Logs page's filter expression — the where-part of the query. |
| `measure` | `{ "kind": "count" \| "countOf" \| "sum" \| "min" \| "max" \| "avg", "property": "Elapsed" }` — the aggregates of `select` on the Logs page. Absent: `count`, the events the filter matches. Every kind but `count` names a property, spelled as on the Logs page (`Elapsed`, `Headers['X-Id']`). A kind is read in any case (`countOf`, `CountOf`); responses write it `CountOf`, `Avg`. |
| `groupBy` | Properties to group by, as in `group by` on the Logs page (up to 4): `["@service"]` — each one property, with no `as` or `limit`. On a log rule it takes effect with `measure` or with `perGroup` (below). |
| `perGroup` | With `groupBy`: one incident per group — its own state, notification, acknowledgement and silence. Without it, the rule compares one value: the worst group's (the largest for `>`/`≥`, the smallest for `<`/`≤`) — send a `measure` for that, `{ "kind": "count" }` for a count. |
| `maxGroups` | How many groups a `perGroup` rule tracks: default 20, at most 100. A value outside 1–100 is taken to the nearer bound, not refused. |
| `noData` | The dead-man's switch: the rule fires when **no** event matches — its condition is `count < 1`, whatever `comparator` and `threshold` say, and it is stored so: `comparator: "LessThan"`, `threshold: 1`. Its measure must be a count. |

> **Changed in this release — `noData`.** The flag was stored and never read: a log rule saved with it was checked by its `comparator` and `threshold` like any other, so "count ≥ 5" fired on five events, not on none. It is now the switch it was labelled as, `count < 1`. Look at such rules before upgrading: one that did what its comparator and threshold say should have `noData` cleared.

> **Rolling back** to a build before this one: it reads this one's rules without an error, but not as written — a measure as the count of the filter, a split rule as one count, a group's silence as the whole rule's. Disable the rules with a `measure` or `perGroup` before rolling back, and do not save them under the older build: it drops both fields. A `noData` rule is stored as `count < 1` (above), which the older build reads as such.

A rule with a measure, or with `groupBy` and `perGroup`, is read as the Logs page's own query — `select avg(Elapsed) where @l = 'Error' group by @service` — parsed by the page's parser and run by the page's executor, with its caps (2 000 000 events, 10 000 distinct groups). The select must parse back to the rule's filter, measure and keys: a free-text filter whose words would end the where-clause (`rate limit 5 exceeded`) is refused; write it as an expression. A rule with neither is the plain count every log rule was before, read as it always was — **including one saved before measures existed with a `groupBy`**: the field was accepted then and never read, and a `groupBy` with no measure and no `perGroup` still is not.

A trace rule takes a `measure` of its own kinds and a metric rule none (below); `perGroup` works for all three, but for a trace rule that [counts traces](#trace-rules-a-count-of-traces).

**Groups.** A group's id is a hash of its key (16 hex digits). A key's value longer than 256 characters is shown cut — its first 200 characters (UTF-16 code units; 199 when the 200th opens a surrogate pair), an ellipsis and 16 hex digits of the SHA-256 of the whole value's UTF-8, `<its first 200 characters>… #3f2a9c0d11e4b5a6` — in the API, the history and every notification, while a log or a metric group keeps the id of its whole value, as a log group's always was, and its row the whole value (so a value that is itself the cut form of a longer one is another group, shown alike), and a trace group is known by its cut key, so spans whose value is the cut form of a longer one count to that group. The groups a rule tracks are the ones it has seen; a group the window holds no event of counts **0** for `count`/`countOf` — so `noData` with `groupBy: ["@service"]` fires for the service that went quiet — and has **no value** for any other measure: it keeps its state, and after twice the window (at least 10 minutes) of checks that did not see it a firing one resolves with the note `no data since HH:mm UTC` and is forgotten. Time the server was down is not counted, nor the checks that passed the rule by — a store that did not answer, no search slot, a span read out of its budget, a filter that no longer parses, a check that failed — nor the time since the check before one whose read may have missed the group — one cut short (see Partial reads): only checks that could have seen the group add to its absence, and what they added stays. Nor does one check add more than its window — or the check interval, 15 seconds, when the window is shorter: a check that does not find the group shows it had no event over its window, not over all the time since the check before, so a pause of the process between two checks — a virtual machine paused, a host asleep — is not counted either. A quiet count group not seen for a day — the reads cut short in it counted — is forgotten too. When `maxGroups` is reached, a new group past the threshold takes the slot of the quietest Ok group not past the threshold itself — a count group the window did not hold is at 0, so under `count < N` it is past the threshold and keeps its slot; the rest are counted in `groupsOverLimit`, and every group the check saw and does not track — past the threshold or not — in `groupsNotTracked`. Under `count < N` such a group is one whose silence the rule would not notice; raise `maxGroups` rather than trust the limit. A group under `count < N` that is gone for good keeps firing, and its slot, until an operator forgets it (see Forgetting a group, below) or the rule is edited; a silence mutes it and keeps its slot.

A group is written to the database as it is taken in — whether or not the check that took it in could decide it — with its acknowledgement and escalation: after a restart a rule tracks the groups it tracked — a split dead-man's switch keeps watching the healthy ones — a pending group keeps the time it has been pending, an acknowledged one is not re-sent and an escalated one not escalated again. A check writes what it changed as one transaction, the rows of the groups it forgot deleted with it; when that write fails, the next check writes every one of those groups again, whole, and deletes those rows, so a restart after it neither fires a group again nor resolves it twice. Past a thousand rows to delete while the writes fail, a rule keeps no list of them: its next write that goes through deletes every row of the rule but those of the groups it tracks and those a restart could not read (below). A rule not split works the same way: its row keeps its incident too — when it began firing, its acknowledgement and its escalation — so after a restart an acknowledged rule is not re-sent, an escalated one is not escalated again, and an escalation is counted from when the rule began firing, not from the restart; a state whose write failed is written by the rule's next check, though the state has not changed since; and the state a rule had as a whole, when its delete fails as the rule starts to be split, is deleted by the rule's next check, with nothing sent again. A write that fails is said in the server log once a minute per rule, with the rule and how many of its writes failed since the last such line — not at every check of every rule while the database refuses them. An acknowledgement, or its withdrawal, is written at once, one write of a rule's rows at a time — its groups', or its own state's: a check's write never overwrites it with an older row, nor does it bring back the row of a group a check forgot, or of a rule's state that was closed (the rule disabled, deleted or split). When its write fails, the acknowledgement is in effect all the same and the rule's next check writes it; the server log says that a restart before then loses it. A row whose key cannot be read — written by a later build, or damaged — is skipped at a restart, and the server log names its rule and group; the check that takes that group in again writes its row anew. Such a row is not deleted at the restart: rolled back to, a later build reads it again.

**Changing a rule closes what it had open.** A new filter, measure or group-by forgets the groups it tracked, and a firing one is resolved — in the history, and at the channels with the note `rule changed`, so the incident a receiver opened under the group's id is closed; the history keeps the note (`note`). The same when a rule stops being split (its firing groups resolve, `rule changed`) or starts to be (the state it had as a whole resolves, with `note: "rule changed"` in the webhook body). After a restart a rule's groups are taken as tracked under the rule as it is stored then, so an edit after the restart closes them as any edit does — even one made before a check has read the rule, as no check reads a rule whose filter no longer parses. An edit that no check saw before a restart is seen after it: a group's row keeps a hash of the definition it was tracked under — what the rule reads, computes and groups by — and a group tracked under another one is held under its id until the first check that reads the rule's window, which resolves a firing one with the note `rule changed` and forgets them all. So is a group whose row no longer gives its id — a trace group of a rule split by `service` that is now split by another key. The server log says how many there were. A row the release before this one wrote keeps no such hash: at the restart into this release its group is taken as tracked under the rule as it is stored then, and the rule's first check writes that definition's hash into the row, whether or not it changes the group. So the one edit not seen is one made before that restart and read by no check — once, at the upgrade: a split `count < N` whose keys were edited just before it fires for the groups the old keys named until it is silenced or edited again, as that release does. An edit after the rule's first check is seen at any later restart. A rule no check reads — its filter no longer parses — holds them until it is edited.

**Disabling or deleting a rule closes what it had open.** The next cycle resolves the rule's firing state, or each firing group of it — a disabled rule at its check, a deleted one at the end of the cycle — and forgets the state and the groups, their rows with them. The resolve is in the history, and goes to the channels with the note `rule disabled` or `rule deleted`, so the incident a receiver opened under the rule's or the group's id is closed; the history keeps the note (`note`). A disabled rule is closed through its channels as it is now, a deleted one through its channels as the checks last read it. A state or a group that is not firing — pending, or not breached — sends nothing, but for a pending group whose incident a silence kept open (see A silence, and what goes through it, below): it is closed as a firing one is. A rule enabled again starts afresh.

**Forgetting a group.** `DELETE …/{id}/groups/{group}` makes a rule split by groups stop tracking one of them — a group gone for good, such as a retired service under `count < 1`, which fires until it is silenced and holds one of the rule's places. It answers `204`, and `404` when the rule does not track that group: no such rule, a rule not split, a group forgotten already or gone on its own. Naming the group takes the view permission of the rule's source (`403` without it, whatever the id), as acknowledging it does. The group leaves the rule at once — its place is free for the next check, its acknowledgement goes with it, and `…/state` no longer shows it — and nothing is sent then. A firing group's resolve, with the note `group forgotten by <login>` (`group forgotten` when no login is known), goes with the rule's next check that reads its window: usually within 15 seconds, later while the rule's store does not answer or the checks pass the rule by — until then it is neither sent nor in the history. That check records it, with its note, and sends it to the rule's channels, so the incident a receiver opened under the group's id is closed: PagerDuty resolves the one it opened for the group. A check that fails before it has handed the resolve to the channels leaves it to the next check, which sends it, and records it again if the failed check had. A check whose write did not go through has sent the resolve but left the row marked: a restart before a write that goes through gives the resolve back, and the first check after the restart sends it again — twice rather than never. A pending group, or one not breached, has nothing open and sends nothing — but for a pending one whose incident a silence kept open (next paragraph), which is closed as a firing one is. The group's row is not deleted at once: it is kept, with the group's last state, marked as forgotten, so a restart before that check neither takes the group back nor loses its resolve; the check deletes it. A group the window still holds is tracked again by that check as a new group — its own start of firing, not acknowledged — and fires again if its condition holds: with no silence the resolve goes, then the new trigger — with that check, or, for a rule with `for`, once the group has stayed past the threshold that long, as any new group's (under a silence, see the next paragraph). A silence of the group stays, and covers it again. A rule disabled, deleted or no longer split before that check sends the resolve with the closes of its other groups, each with its own note. When the mark's write fails, the group is forgotten all the same and the rule's next check sends its resolve and deletes its row; the server log says so each time, and that a restart before then takes the group back, with nothing sent. Every forget is said in the server log as Information: the rule, the group's id, the login and the state the group was in.

**A silence, and what goes through it.** A silence of a rule or of a group, and a maintenance window, mute what the rule sends: a trigger, a re-send, an escalation and a resolve. The history still records a trigger and a resolve. One thing goes through them: the resolve of an incident that something went out of — a trigger, a re-send or an escalation, before the silence or between two — as nothing after it would close what a receiver opened. It does so whatever ended the incident: the condition no longer met, a group gone (`no data since …`), a rule changed (`rule changed` — split now, no longer split, a new definition, whether a check saw the edit before a restart or after it, or a group whose row no longer gives its id), disabled (`rule disabled`) or deleted (`rule deleted`), or a group forgotten (`group forgotten by <login>`). An incident that was muted whole opened nothing, and its resolve keeps to the silence; once the silence is over, its resolve goes out as any does. "Went out" is handed to a channel that takes it, not confirmed by it: a receiver that answered with an error, or not in time, may have opened the incident all the same. A rule with no channel that takes its notifications — none, or each with a higher least severity — opens nothing. **To whom:** a resolve that goes through a silence goes to every receiver of the rule but those known to have been handed nothing of the incident — an escalation channel when it was not escalated, the others when only the escalation was heard. A channel added after the trigger, or whose address was changed, gets it. **The severity:** with a silence and without, a resolve goes to the channels the rule's severity lets it reach as it is then, as every notification does — and to each receiver that was handed something of the incident, whatever the severity is by then: the rule's lowered after the trigger, or the channel's least severity raised, leaves no incident open there. Its re-sends do not go to that receiver any more. A channel taken out of the rule gets nothing. Put back before the incident ends, it gets the resolve, unless another receiver was first told of the incident while it was out: then it goes by the severity. **A group that goes on:** the check that sends the resolve of a rule changed with its keys kept, or of a forgotten group its window still holds, may take the group again under the same id, pending or firing. The incident then goes on under that id, so that resolve keeps to the silence with what the check decided for the group, and the group has the incident open in its turn: its own end closes it, through the silence, also when it goes back to normal before it fires — that resolve has no entry in the history, which has the incident's resolve from the edit, and nothing fired since. What went out is kept on the row of the rule or the group, so a restart changes nothing of this.

**When the rows of a closed rule stay.** A delete of those rows that does not go through is done again at every cycle, with nothing sent again, and the server log says so once a minute. A restart before it goes through finds the rows: a rule still disabled resolves a firing one once more; one enabled again by then takes it back as firing and notified, though its receivers were told it resolved — a re-send opens the incident there again, and its resolve closes it once more; one deleted is not known to the restart, and is dropped as one deleted before a stop. A rule deleted after the last check before a stop is not known after the restart: what it had is dropped with nothing sent, and the server log names the rule when some of it was firing, or had an incident open at a receiver — that incident stays open, unless its resolve went out before the stop. A rule whose row the server could not read at its start — one a later build wrote, or a damaged row — is not taken as deleted, nor is any rule when the read of the rules failed: its state and its groups are kept on disk as they are, nothing is sent for it, the server does not check it, and the server log names the rule once. Deleted by its id, such a rule's rows are dropped with nothing sent — by the server's first cycle, if it is deleted before it, or else by the next restart.

> **Changed in this release — a rule disabled or deleted closes its incidents, and a rule's acknowledgement survives a restart.** Both sent nothing before, so an incident a receiver opened stayed open; a rule not split lost its acknowledgement and its escalation at every restart, so it was re-sent and escalated again, its escalation counted from the restart. An earlier release kept on disk the state of a rule disabled while it fired, and of a rule deleted: at the upgrade the first check resolves such a disabled rule, `rule disabled`, and drops a deleted one's state with nothing sent (the server log names it when it was firing). Rolled back to, an earlier release reads the rows of this one and keeps an acknowledgement in memory only, as it did; upgraded again, a rule takes back the acknowledgement and the escalation on its row only with the incident they were written for — an incident that release began has neither. Such an incident, and one whose row says nothing of when it began, is taken as begun at the restart that reads it, and that is written: its escalation is counted from that restart, not from each one after it, and an acknowledgement made before its first check survives the next restart. The resolve of a rule changed while it was silenced, or in a maintenance window, was muted before, and the incident a receiver opened under it stayed open; it goes out now when the incident's trigger did (A silence, and what goes through it, above), but for a group the same check takes again under the same id, pending or firing, whose incident goes on.

> **Changed in this release — a silence no longer keeps an incident open at its receiver.** A silence made after a trigger muted the resolve too, when a check decided it, so the incident the trigger had opened — at PagerDuty, say — was never closed. That resolve goes through a silence now. And a resolve an operator's act makes — a rule changed, disabled or deleted, a group forgotten — went through a silence whether or not the trigger had: **it now keeps to the silence when all of the incident was muted**, so a receiver no longer gets a resolve of something it never heard of. Every resolve follows the one rule: it goes through when something of its incident went out. The rule needs no change, and neither does a silence. At the upgrade a rule or a group found firing is taken as one whose trigger went out, and so is one whose row an earlier release wrote over, after a rollback and an upgrade again. One case is not told: an earlier release does not write a firing row for a re-send, so an incident muted whole by this release, whose re-send that one sent, is still taken as one nothing went out of — unless a re-send or an escalation of it is heard after the upgrade, its resolve keeps to a silence, and the receiver's incident stays open until it is closed there. Rolled back to, an earlier release reads this one's rows and mutes as it did.

> **Changed in this release — a resolve reaches every receiver that was told of the incident.** A resolve went by the rule's severity as it was at that moment, so a rule lowered from critical after its trigger, or a channel whose least severity was raised, left the incident open at a receiver that had got the trigger. That receiver gets the resolve now; every other channel gets it by the severity, as before. An incident an earlier release notified of says nothing of whom, so its resolve goes by the severity, unless a re-send or an escalation after the upgrade reached the receiver.

**Partial reads.** When a read runs out of its budget or reaches a cap, or the filter's pattern runs out of time on some values, a count is a floor: it may keep a `>` rule firing (or resolve a `<` rule), never the opposite; any other measure decides nothing at that check. This holds on every log road, a plain count's scan included. A count by its worst group under `<` decides nothing on such a read: the group with the fewest events is the one least likely to be among those read, so the smallest count read proves no recovery — unless no group can be past the threshold. A group is in the window by its events, so under `count < 1` a group the read missed is no more past it than one it read, and a read that holds a group resolves the rule; a `countOf` group can be at 0, and waits. A check that decides nothing that way says so in the rule's state — `skipped: { "reason": "partial" }`, see [State](#state-acknowledgement-silences) — so a rule that is always read in part does not look checked and Ok.

> **Changed in this release — a count cut short.** A plain count whose scan ran out of its budget was taken as whole, so a `<` rule — a dead-man's switch above all — could fire on the events the scan did not reach. Such a read now decides only what a floor can: a `<` rule is left as it was until a check reads the window whole.

> **Changed in this release — the worst group under `<`, read in part.** A rule by its worst group under `<` resolved on a read cut short when the smallest count read was at the threshold or above — though the group that would be worst may be one the read did not reach. Such a read now leaves it as it was (`skipped: partial`) until a check reads the window whole — unless no group can be past the threshold, as under `count < 1`.

> **Changed in this release — a group's absence over reads cut short and checks that passed the rule by.** A check whose read was cut short counted toward the time a group of a measure had not been seen, though the group may have been in the part it did not read — and so did a check that passed the rule by (no search slot, a store that did not answer), which read nothing: after a run of such checks, the first whole read could resolve it `no data since …` at once. Neither adds time now: the time since the check before a read cut short is not counted, nor the run of checks that passed the rule by, and what the checks that could see the group counted stays counted. Nor did anything bound what one check added: a check after a pause of the process as long as twice the window resolved every group of a measure not in its window at once, `no data since …`. One check now adds at most its window, or 15 seconds when the window is shorter.

**Cost.** Every read that scans the log store takes a search slot from the server's search limit (`Ameto:Query:MaxConcurrent`), as a search from the Logs page does: one slot per check cycle for all its scanning log rules, given back after the last of them. A plain count that names no level — volume over the window, of one service or all — is read from event headers and takes none. A check cycle waits for a slot as long as one rule may take (10 s) — longer than a search from a page waits (`Ameto:Query:QueueWait`), since it keeps nobody waiting; a preview waits as a page does. When none comes, the cycle's scanning log rules keep their state and nothing is sent, said in the server log once a minute and in each rule's state (`skipped`, below). A history check, which reads up to 144 windows, has a slot for a quarter of a second at a time: between two windows it gives it back, so that a search or a check that waits finds it free, and asks for another.

**A filter that no longer parses** — accepted by an older build — leaves the rule unevaluated: `GET …/state` carries the parser's message in `error`, and the server log says it once.

> **Changed in this release — a trace rule on a status no span has, or on a duration past the longest.** A rule saved with a TraceQL filter such as `{ status = eror }`, which was read as `status = unset`, or with a `duration` above 9223372036854775807 ns, which was cut to that, no longer parses: it is not checked, and keeps the state it had, until its filter is corrected. It is not rewritten: what was watched is not what was written, and only its author knows which was meant. **Look for such rules after upgrading** — `error` in `GET …/state`, and one warning a rule in the server log. An earlier release, after a rollback, reads the filter as it used to.

### Trace rules: TraceQL, measure, groups

A trace rule with a `measure` is set by the Traces page's TraceQL and read by its engine:

| Field | Meaning |
|-------|---------|
| `filter` | A TraceQL span filter, as on the Traces page: `{ service = "checkout" && status = error }`. Empty: every span. Parsed by the page's own parser; one it refuses is refused here (`field: "filter"`). |
| `measure` | `{ "kind": "count" \| "errorRate" \| "p50" \| "p95" \| "p99" \| "max" \| "avg" }` — of the spans the filter selects: how many, the percent of them with status `error`, a percentile, the longest and the mean duration in ms. No `property`: a trace measure reads the spans' durations. Responses write the kind `ErrorRate`, `P95`. |
| `groupBy` | Up to 4 keys: `service`, `name`, `kind`, `status`, `.http.status_code`, or a span attribute written as in TraceQL — `.http.route`. Each key is read by the engine's parser (`field: "groupBy"`); `duration` is a measure, not a key. A span whose attribute is missing, or is an array or a map, falls in the group with no value for it — `(none)` — as in a log group. A service is one group in any case, as `service = "x"` compares it and the statistics count it: one id whatever spelling a read meets, on either road and after a restart, so its acknowledgement, silence and incident stay with it. The case is folded by upper-casing, which agrees with that comparison on every letter but a rare few: the long `ſ` upper-cases to `S`, which the comparison keeps apart from `s`, so services told apart by such a letter alone are one group here, their spans counted together; and upper-casing follows the host's ICU, which for a few recent letters may lack a mapping the comparison has, so on such a host a service spelled with one could change its group with the spelling a read meets. A read names it by the least of its spellings in ordinal order (`Checkout` before `checkout`); the group keeps the name it was first tracked under. A name and an attribute are grouped by their exact text. |
| `perGroup` | One incident per group, as for a log rule; without it the rule compares its worst group. |

**From the Traces page.** The page's Alert button opens the rule editor with the search on screen: in TraceQL mode the query as typed, for a rule on spans; in Filter mode its fields, for a rule that counts the traces the list shows (see [A count of traces](#trace-rules-a-count-of-traces)). The editor has both modes too. Switched to TraceQL, it writes the fields as a query, with `traceqlFromFilters` (`client/src/app/shared/utils/traceql.ts`), in the bar's order — and that is another rule: the list shows **traces** — by their root span's name, duration and HTTP code, and by a service or an error on any of their spans — and a filter selects **spans**, each meeting every condition on its own. So, in TraceQL:

- **The root's fields** — name, Min ms, Max ms, HTTP — with no service go over after the root test: `{ nestedSetParent < 0 && name =~ ".*pay.*" && duration >= 200ms && .http.status_code >= 500 && .http.status_code < 600 }`. The rule counts one span a trace, its root: the traces the list shows. A trace with two roots — two spans with no parent — is the exception: the list reads one of them, the first it meets as it reads the store, and not always the earliest to start; the rule reads each, so it may count a trace the list leaves out, or count one twice. The name is a part of the root's name, in any case, as the list matches it — the text as typed, spaces around it included, since the list trims neither a name nor a service (`pay ` finds `pay now` and not `GET /pay`), and a blank one is none — a pattern with every sign it reads escaped, in backticks when it holds a backslash and neither a backtick nor a line break (`` name =~ `.*pay\.v2.*` ``), in double quotes otherwise (`name =~ ".*pay.*"`); a duration is the number the page sends the list, a part of a millisecond and 0 included (`duration <= 0.5ms`, `duration <= 0ms`), and a Min of 0 adds the root test alone, as the list leaves out a trace whose root it has not read at any bound. Two rare names still differ: a root whose name holds a line break, which `.` does not cross, and the few letters `=~` folds otherwise (see Regular expressions, under [Traces](#traces)).
- **A status beside them** is the root's own: the list shows a trace as `Error` when any of its spans failed, so under Error the rule does not count a trace whose root is OK and another span failed, and under OK it counts it.
- **A service**, with anything, goes over without the root test — a service deep in its traces has no root span, and the rule would count 0 for ever: `{ service = "checkout" && status = error && name =~ ".*pay.*" }` counts the spans of `checkout` that meet every condition.
- **A status alone, or nothing**: the rule counts spans.

The editor says under the fields, or the query, which of the two the rule counts. The name of a rule of the fields is made of them, as the bar shows them — `Traces: “pay”, ≥ 200 ms, 5xx` — and is the notifications' title. A **Min ms** past half of the 5 minutes a new rule watches sets the window to twice it, up to a whole minute — 20 minutes for a Min of 600 000 ms — and the editor says why under the window: a trace is counted by the start of its root, and the root arrives once it has ended, so a trace longer than the window is never counted live, while the rule's history, which replays past windows, counts it. Without such a Min the window stays as it is, and the same holds: a trace rule of either kind does not see a root, nor any span, that lasts longer than its window. A search the list refuses — a negative bound, one above the longest a span can last, a Min above the Max as the list rounds them, a status or an HTTP status off the page's address that the list does not know, text in a bound that is no number — opens no editor: Alert runs it, as Apply does, and the page shows its refusal. The table `client/src/app/shared/utils/traceql-filter-spellings.json` holds the spellings; `AlertFromTracesMatchTests` reads each one, and counts the same traces with the list, with the rule of the fields, and with the rule of the query where it is one of the root's fields alone.

A trace rule without `measure` is the rule every trace rule was before: `service` and `traceMetric` (`ErrorRatePct`, `SpanCount`, `P50Ms`, `P95Ms`, `P99Ms`, `AvgDurationMs`), `0` for a window with no span — read as a TraceQL rule the statistics can answer is read (see Two roads), but `AvgDurationMs`, which only its spans answer. Such a rule takes no `filter`, `groupBy` or `perGroup`: they are refused (`field: "measure"`) rather than stored to be ignored.

**Two roads.** A rule reads the window's spans — one the per-service statistics can answer, only when they cannot vouch for the window (below) — newest first, asking its filter about each: its reading is the newest **10 000** spans the filter selects. What the filter requires of the service (`=`), the status (`=`), the duration (`>`, `<`), the HTTP status code (`=`) and the root (`nestedSetParent < 0`), joined by `&&`, is checked first, on the span's own fields — a span that fails it is not asked about — and any other condition — an attribute, the name, the kind — is asked of every span that passes. So a filter of `.http.route = "/pay"` alone reads the newest 10 000 `/pay` spans of the window, asking about the spans of every route on its way; `service = "checkout" && .http.route = "/pay"` asks only about checkout's, and `status = error` only about the errors. A read stops once it has asked about some **200 000** spans, as at its limit (below) — some, not at most: it goes through the page it is at to its end, up to 8 192 spans, and through every span of the instant it is at, so `scanned` may be past 200 000. A read that takes the whole window is exact at both of its edges. Percentiles come from the duration histogram the Traces page draws (between the bounds of its buckets), `max` and `avg` are exact.

A rule the per-service statistics can answer — a filter of every span or one service, `{}` or `{ service = "checkout" }`, keys none or `service`, a measure other than `avg` — reads them first: the figures of the Traces page's service table and Latency tab, which count every span that **started** in the window, both ends inclusive, with no span limit and at next to no cost (`spanRead` of `GET /api/traces/stats` says what they vouch for). They are exact unless they say otherwise, and an exact read is a whole one: no floor, no sample, nothing said in the notification. They say otherwise for a part of the window they could not read, whichever service its spans were of. When they cannot vouch for the window, the rule reads its spans as any rule does (above) and takes that read when it took the whole window. When it did not — the window holds more than 10 000 spans, or trace data the store cannot read, or the read ran out of the rule's budget — the statistics are its reading after all, and decide only what they can vouch for:

- **Part of the window they could not read.** Its spans are missing from the counts, not estimated, so the statistics are taken as a span read that met such data is (below): a count is a floor — never below the spans the span read that sent the rule to them counted, the rule's or a group's, a group they do not hold included. Any other measure is that of the spans counted — but a service the span read placed in the window has one only where a span of it was counted: one they do not hold is in the reading with no value, its state kept; so is a rule saved before measures whose service they count no span of while the span read placed some in the window, though its empty window reads 0. By its worst group, a rule waits for a service in the window with no value: it fires when a group with a value is past the threshold, and otherwise has no verdict at that check (`skipped: partial`). The note says `part of the window's trace data could not be read`.

A segment the span read could not open right now is not data the store cannot read: the read asks again, and what it still cannot read it says, on the spans road (below). A service is the same group on both roads, whatever spelling each meets (see `groupBy`) — the statistics of its spellings are added up — and both name it by the least of its spellings, so a rule that changes roads keeps its groups and their names. The preview says which road its read took (`road`).

**A read that stops at 10 000 spans**, of a rule the statistics cannot answer, reads every span of the window after the point where it stopped: the newest part of the window. Its error rate, percentiles, max and mean are those of the spans read and decide — fire and resolve — as the whole window's would; its count is a floor and decides only what a floor can (a `>` rule may fire, a `<` rule may resolve). A read stops so as well once it has asked its filter about some 200 000 spans of the window (see Two roads for why it may be more): only a filter with a condition the read cannot check first (see Two roads) gets there — one it can check whole is asked only about the spans it selects — and it has then read fewer than 10 000: `by the newest 80 spans of the window`. The spans that share the instant a read stops at are read up to 10 000 past its limit, so it may have read more than 10 000; past those the instant is cut, and the read is a sample all the same. A read that left part of the window's data unread is taken the same way: a segment the store cannot read — of a newer format, or damaged past its header — or one it could not open right now (a compaction handing a segment over, a file another process held), which any read that meets one asks for once more within the rule's budget — one that stopped at its limit too — and leaves unread only if the second ask cannot open it either; when the budget runs out before the second ask ends, or it fails, the first read stands — unless it fails for its filter's own fault, a pattern past its clock (below), which is said as it would be of the first. Such a read went on past that segment to the older ones, so it covers no newest stretch of the window; a rule the statistics can answer takes it too when the segment only could not be opened. The message and the webhook say how it was read: `by the newest 10,000 spans of the window — its last 42 s`, `part of the window's trace data could not be read`, or both, joined by `; `. The time runs from the point where the read stopped — the start of the first span it did not take — to the window's end, and the longest a span read can have run (below) is reckoned from there too. A segment the read went past unread may lie inside that stretch: the time is then the stretch's, not all of it read, and the note says both — `by the newest 5 spans of the window — its last 1 min; part of the window's trace data could not be read`. The newest spans are the ones that have ended: a span is stored once it ends, so on a busy server, where the part read may be seconds long, a span that ran longer than that part is not in it — a p99 of spans that last seconds reads low there, and so does an error rate when the failures are the slow ones: a request that times out after 30 s is not among spans that cover the last 10.

**A threshold the spans read cannot reach.** No span in a read that stopped at 10 000 can have run longer than the time from the point where it stopped to the check: each started at or after that point — at it only when the read cut that instant — and had ended by the check. A rule on span durations — a percentile, `max` or `avg` — whose threshold is at least that long cannot see it passed there: a value short of the threshold decides nothing (the rule keeps its state, `skipped: partial`), a value past it fires as usual, and a rule that fires below such a threshold is decided by no value, since every span read is below it. A threshold equal to that time is the one edge: a span of a cut instant may have run exactly that long, so a `>=` rule there can be seen to fire, but a value short of the threshold still decides nothing — such a rule waits to resolve. A group of a split rule is not gone for its absence from such a read either: a group whose spans all run that long is never in it. The preview says so (`spansShorterThanThreshold`). A history point measures that time up to the replay, not to its window's end — its window is in the past, and its long spans have had time to end — so a history check sees long spans that a check then could not, and the history of a duration rule may show it firing earlier than it would have fired live.

A check whose read in part decides nothing — a count's floor that proves nothing, a duration short of a threshold the spans read cannot reach, a service in the window the statistics give no value (above) — passes the rule by and says so in its state: `skipped: { "reason": "partial" }`; a check that decides some groups of a split rule and leaves others without a verdict says how many it left, `"groups": 1`. So over a window that is always read in part, a firing `count > N` stays firing until a check reads the window whole, and a `count < N` does not fire; both show as `partial`. A count by its worst group under `<` decides nothing on such a read: the group with the fewest spans is the one least likely to be among the newest — unless no group can be past the threshold: under `count < 1` a read that holds a group resolves the rule, since every group the window holds has a span. (A measure's worst group decides by the spans read, as any measure does, and on statistics that could not read part of the window by the spans counted — unless a service in the window has no value there and no group with one is past the threshold: above.) A rule split by groups: a group of a measure, or of a count under `>`, that is not among the spans read for `max(2 × window, 10 min)` is gone, as on a whole read — a firing one resolves, `not among the newest spans read since 13:40 UTC` — `not among the spans read since …` when the read of the check that closes it stopped short of its limit, at data it could not read, so the spans read were not the newest; the note is that check's, whatever the reads before it were. The time is its last sighting, which a restart keeps: it is written once a minute while a read holds the group, a count's too, whether its floor decides or not. A count's group under `<` waits for a whole read, since its absence is what the rule watches for. A check that cannot show a group gone — a read that cannot reach a duration threshold — adds no time to its absence: the time since the check before it is not counted, as the time a server was down is not, nor a check that passed the rule by — its span read out of its budget, a store that did not answer.

A span read runs under the rule's budget (10 s); one that runs out of it passes the rule by — `skipped: { "reason": "budget" }`, said in the server log once a minute — unless the statistics can answer the rule: their reading stands, saying what they could not vouch for (above). The budget bounds the read's matching as well as its reading: a read whose filter is slow to match stops at the next span. A regular expression past its clock on one value (250 ms), or a read's matches past theirs (5 s all together, see [TraceQL](#traces) — a read and its second ask together, as one query), is the filter's fault: a check passes the rule by — `skipped: { "reason": "failed", "error": "<words>" }`, said in the server log too — and a preview answers `400` on `filter`, both in words that name the pattern.

**Cost.** Trace rules take no search slot: the slots guard the log store, and a span read is bounded by its span limit and the rule's budget. A rule the statistics can answer reads them on every check — and at every history point — from the totals the segments keep of their pages, and of the spans only the pages its window's edges cut; it reads all its spans only when they cannot vouch for the window. Any other rule reads its spans on every check: until 10 000 match, asking its filter about some 200 000 (see Two roads).

> **Changed in this release — a span read takes the spans its filter selects.** A read took the window's newest 10 000 spans that passed what it checks first, and asked the rest of the filter only among them: a filter on an attribute, the name or the kind, over a window of more than 10 000 spans, was a sample of the newest 10 000 of every value. It now reads on until 10 000 match, asking about some 200 000 spans (see Two roads), so such a rule reads more of its own spans. A count that was a floor may now be the window's own, and a `count >` rule may fire, or a `count <` rule resolve, at the first check after the upgrade on the same data. Its error rate, percentiles, max and mean were those of its spans among the newest 10 000 of every value, and are now those of its own newest spans: they may move at that check too, and so may a rule on them.

> **Changed in this release — trace rules saved before measures.** Three corrections, nothing else. Such a rule reads the statistics it always read as a TraceQL rule they can answer does: the window's — every span that started in it, where they counted every stored segment that overlaps the window whole — and its spans when they cannot vouch for the window and one read takes it. So a count over a short window, or on a quiet server, may read far fewer spans than it did, and an error rate or a percentile is the window's own. A rule with no `service` read the first service the statistics listed — whichever that was — and now reads every service of the window. And `AvgDurationMs` was the spans' median — it is now their mean, read from the spans alone (up to 10 000; in a window with more, the mean of the newest 10 000, as the notification says). A rule of any of these kinds may fire, or resolve, at the first check after the upgrade on the same data. The rest read as they did — the same service match (any case), `0` for an empty window.

> **Rolling back** to a build before this one: it reads a trace rule with a `measure` as a rule of the old kind with no service — the first service's error rate — whatever its filter. Disable trace rules with a `measure` before rolling back. Nor is such a rule split there: its first check drops the rule's groups and resolves a firing one `rule changed` — all but the groups of a rule split by `service` whose service is not spelled all in capitals. Their rows do not give the ids that build reckons from them, so it drops them without a word, and an incident a receiver opened under such a group's id stays open: close those by hand.

### Trace rules: a count of traces

A trace rule with a `traceSearch` counts **traces**: every one that the Traces page lists in Filter mode for the same fields.

```json
{ "name": "Slow payments", "source": "Trace", "windowSeconds": 300, "comparator": "GreaterOrEqual", "threshold": 10,
  "traceSearch": { "service": "checkout", "name": "pay", "status": "Error", "minDurationMs": 200 } }
```

| Field of `traceSearch` | Meaning |
|-------|---------|
| `service` | A service with a span in the trace, in any case. |
| `name` | A part of the root span's name, in any case, the spaces around it included. |
| `status` | `Ok`, `Error` or `Unset`, in any case: `Error` is a trace with a failed span, and any other trace has the status of its root. |
| `minDurationMs`, `maxDurationMs` | The root span's duration in milliseconds, both bounds included; a part of one counts (`0.5`). |
| `httpStatus` | The root span's HTTP status, `404`, or a class of them, `5xx`. |

Every field may be left out, and `{}` counts every trace. They are read as the parameters of `GET /api/traces` are (see [Traces](#traces)), and refused in the same words (`field: "traceSearch"`); a field of another name is refused too. The rule has no other `measure` than a count (`field: "measure"`), is not split by groups (`field: "groupBy"`), and takes no `filter` of its own (`field: "filter"`), only the one it is stored with (below).

**What is counted.** A check walks the list of the window to its end, with no limit to the number of traces, so its number is the number of traces the page shows for the window. A trace stands at the start of its root, or of its earliest span as long as no root has come; without a root it has no name, no HTTP status and no duration. Each trace is one, whatever files its spans are in: one with parts that lie more than a day apart may have several rows in the list, and is counted once (as long as no more than 131,072 other rows lie between them).

**A count that is not whole.** When the rule's budget (10 s) runs out, or a part of the window's data cannot be read, what was counted is taken for the least there can be, and the rule decides only what such a number can: see Partial reads, above. A trace with a part in data that cannot be read counts by the rest of it, as the page lists it. Data that could not be opened right now is asked for a second time within the same budget. A notification then says `its evaluation budget expired`, `part of the window's trace data could not be read`, or both.

**`null` and nothing are not the same.** `"traceSearch": null` says that the rule has none. A body without the field, in a `PUT` of a rule that has one, keeps it as long as the `filter`, the `measure` and the keys it sends are the stored ones: so a script from before this release, or a page that was open over the upgrade, can turn such a rule off without making another of it. With another filter, measure or key it is a rule on spans from then on.

**Its `filter` and `measure`** are in every answer, and nothing reads them here: they are the nearest query TraceQL has — the spans of the root, or those of the service when one is asked for — and a count, for a release that does not know the field. So a rule can be put as it was answered, both of them included.

**Cost.** Such a rule takes no search slot, as no trace rule does. It reads what the page reads to list the traces: the more of them there are in the window, the longer. Nothing but the rule's budget bounds what one check reads of the files, and the rules are checked one after another, so a few that count over a long window of a busy store keep the others waiting. A replay of a day reads the list once for each of its points, within the search budget.

> **Changed in this release — the Alert button in Filter mode.** It made a rule of the nearest query, which counts spans: those of the service, or the roots of the traces. It now makes one that counts the traces of the list. A rule saved before stays as it was, and the editor opens it in TraceQL.

> **Rolling back** to a build before this one: it reads such a rule by its `filter` and its `measure`, and counts the spans it always counted for such a search. Saved under that build, the rule has no `traceSearch` any more.

### Metric rules: labels, groups

| Field | Meaning |
|-------|---------|
| `metric` | The metric's name. |
| `aggregation` | One of the metric engine's: `none`, `rate`, `increase`, `avg`, `min`, `max`, `last`, `sum`, `quantile` (any case). Absent: `last`. |
| `quantile` | With `aggregation: "quantile"`: above 0 and up to 1 — `0.95`. |
| `labels` | A label filter, compared by the metric engine as on the Metrics page: `{ "env": "prod" }`, or alternatives — `{ "env": "prod\|staging" }`. A series without the label does not match. |
| `groupBy` | Label keys. Without `perGroup` the rule compares its worst series over the window, as before; with it, one incident per combination of the keys' values — a series without a key is the group with no value for it, `(none)`. |

The window is folded per series as it always was: the peak for `>`/`≥`, the trough for `<`/`≤`, points that are NaN or infinite skipped. A group whose window holds no series has no value: it keeps its state, as a log group with a measure does. Changing the metric, aggregation, quantile, label filter or keys of a split rule closes its groups (`rule changed`) — as the engine reads them: the metric's name or the aggregation in another case (the engine finds a metric by its name in any case), or a quantile kept on a rule whose aggregation is not `quantile`, closes nothing.

> **Changed in this release — metric rules are checked on save.** An aggregation the engine does not have (`median`, `p95`) was stored and read as `last`; it is now refused (`field: "aggregation"`), and so are a quantile outside (0, 1] (`field: "quantile"`) and an unnamed label (`field: "labels"`) or key. A rule saved with one stays as it is, read as before, and can be edited — renamed, turned off — as long as its metric definition is not changed.

> **Rolling back** to a build before this one: it reads a split metric rule as it reads one with `groupBy` and no `perGroup`, by its worst series: its first check resolves the firing groups `rule changed` and drops them all, and the rule fires, or not, as a whole.

### `POST /api/alerts/validate`

**Auth:** `admin`. Body: a rule, as for `POST /api/alerts`. Runs every check a save runs, whether or not the rule changed, and reads nothing.

**Response `200 OK`:** `{ "ok": true, "query": "select count(*) where @l = 'Error' group by @service", "road": null }` — `query` is the Logs page query the rule reads, for a rule read as a select (see above); `road` is where a trace rule's numbers come from, as a check reads it (see [Two roads](#trace-rules-traceql-measure-groups)) — `"spans"` (its spans: the newest 10,000 its filter selects), `"traces"` (the list of traces, for a rule that [counts them](#trace-rules-a-count-of-traces)) or, for a rule the statistics can answer, `"statsOrSpans"` (the window's per-service statistics; its spans when they cannot vouch for the window and one read takes it; the statistics, saying what they could not vouch for, when it cannot) — and `null` for any other rule.  
**Response `400`:** `{ "error": "…", "field": "filter" | "traceSearch" | "measure" | "groupBy" | "aggregation" | "quantile" | "labels" | "channels" }` — the parser's own message, and the part of the rule it is about. `POST` and `PUT` answer a refused rule the same way.

### `POST /api/alerts/draft`

**Auth:** `admin`. Body: `{ "query": "<what the Logs page shows>" }`. Takes a Logs page query apart into a rule's parts with the page's own parser: a search is the filter; a `select` is the filter, its columns and its keys.

**Response `200 OK`:**
```json
{ "filter": "@l = 'Error'",
  "measures": [ { "kind": "Avg", "property": "Elapsed", "column": "avg(Elapsed)" } ],
  "groupBy": [ "@service" ] }
```
**Response `400`:** `{ "error", "field": "query" }`.

### `GET /api/alerts/drafts`

**Auth:** `admin`. The rules an AI assistant has proposed over MCP and nobody has decided on, newest first ([MCP.md](MCP.md#alert-tools)). They are not rules yet: nothing checks them, and `GET /api/alerts` does not list them.

**Response `200 OK`:**
```json
[ { "id": "e489edae", "profile": "Support assistant", "savedAt": "2027-01-01T13:13:32Z",
    "why": "Errors of one provider came in bursts three times this week.",
    "rule": { "name": "Errors of payments by provider", "source": "Log", "…": "as GET /api/alerts gives one" } } ]
```
`profile` is the name the profile has now, or the one it had when it is gone. The filter holds stored values where the assistant wrote tokens.

### `POST /api/alerts/drafts/{id}/approve`

**Auth:** `admin`. Body: the whole rule, as for `POST /api/alerts`, channels included. That rule comes into force under the draft's id, whatever the draft says by then, and the draft is gone.

**Response `201 Created`:** the rule. **Response `400`:** `{ "error", "field" }`, as for `POST /api/alerts`; the draft stays. **Response `404`:** `{ "error" }` — there is no such draft any more: it has been approved or rejected.

### `DELETE /api/alerts/drafts/{id}`

**Auth:** `admin`. Rejects the draft: `204 No Content`, or the same `404`.

### `POST /api/alerts/preview`

**Auth:** `admin`. Body: a rule, and optionally `"range": "1h" | "6h" | "24h" | "7d"`. Reads the rule's window now, exactly as a check reads it, under a search slot of its own.

**Response `200 OK`:** `{ "value", "threshold", "wouldFire" }` as before — `value` is `null` when the window holds no value, and for a rule with groups it is the worst group's. A rule read as a select adds `scanned` (events read) and `query`; one of them with a group-by adds `groups` (up to 20: `id`, `key`, `label`, `value`, `wouldFire`), `groupsFound` and `groupsPast` (how many of all the groups found are past the threshold); a partial read — a select's, or a plain count's scan cut short by its budget or its cap — adds `partial: true` and `partialReason`, and its `value`, and each group's, is what a check acts on: a count's floor where the floor decides (past a `>` threshold, or at or above a `<` one), `null` for anything else — a percentile over part of a window cut short is no group's value and is past nothing. A trace rule's span read that stopped at its limit, or left part of the window's data unread, is the exception (see [Trace rules](#trace-rules-traceql-measure-groups)): its error rate, percentiles, max and mean are values, of the spans read. A trace rule adds `road`, the road this read took: `"stats"` — the window's per-service statistics, for a rule they can answer — or `"spans"`, with `scanned` — the spans its filter was asked about: the window's, of a service it can select, that passed what the read checks first (see Two roads), so under `status = error` the errors alone; a span met twice while a flush or a merge moves it is counted twice — and `spansRead`, the N of "by the newest N spans", when the read stopped at its limit or at its budget of some 200 000 spans, with `spansCoverSeconds` — the time of "its last …", from the point where the read stopped to the window's end — `unreadData: true` on either road when part of the window's data could not be read and the read says so (see [Trace rules](#trace-rules-traceql-measure-groups) for the read that does not), and `spansShorterThanThreshold: true` when the rule is on span durations and its threshold is one no span read can have reached (its `value` short of the threshold is then `null`, see [Trace rules](#trace-rules-traceql-measure-groups)); with keys it adds `groups`, `groupsFound` and `groupsPast` as a select does. So does a metric rule split by labels (`perGroup`). For a rule that [counts traces](#trace-rules-a-count-of-traces) the road is `"traces"`; when its count is not whole, `atLeast` says how many were counted, also where that decides nothing and `value` is `null`.

With `range`, `history` replays the rule: its window is read at points `stepSeconds` apart — the window itself, or wider so that there are at most 144 — newest first, under the server's search budget and one search slot at a time (see Cost above), and the rule's state machine is stepped over them oldest first. It carries `points` (`at`, `value`, and `groups` — values of the up to five `groups` listed beside them), `firings` (how many times the rule, or a group of it, would have fired), `firingSeconds`, `coveredSeconds` (less than the range when the budget ran out, or no slot came free again: the most recent part is the part read, and a window whose read was cut is no point of it), `partial` and `partialReason` — every reason it is not whole, joined by `; `: why it stopped short, why the first point read in part was, and up to how many spans a point's statistics could not place — `median`, `p95` and `peak` of the value — a point's values are what a check would have compared, so a window read in part has one only where the read decides, as the preview's `value`, and only those make the median, p95 and peak, and `busy` or `error` when it could not run. A spike shorter than the step may fall between points.

**Response `503`:** the store cannot answer (as before), every search slot is busy (`Retry-After: 5`), or a trace rule's span read ran out of the rule's budget — a check would pass it by.

**Response `400`** on `filter` also when a trace rule's regular expression runs past its clock on one value of the window, or the read's matches past their 5 s: the filter's fault, said in words that name the pattern, as a filter that does not parse is. A point of `history` that meets it ends the replay there: the newest point with that `error`; an older one keeps the newer points read, and `partialReason` says where it stopped — `the filter failed on an older window: `, then the same words.

### State, acknowledgement, silences

`GET …/state` keeps one row per rule. For a rule with `perGroup`, the rule's `state` is its worst group's (Firing, then Pending, then Ok), `lastValue` the worst group's value, `ackedAt` set only when every firing group is acknowledged, and it adds `groups` (each: `id`, `key`, `label`, `state`, `value` — `null` when the last check had none — `pendingSince`, `firingSince`, `lastFiredAt`, `lastSeen`, `ackedAt`, `ackedBy`), `groupsTotal`, `groupsFiring`, `groupsPending`, `groupsOverLimit` and `groupsNotTracked` (see Groups, above). Every rule may carry `error` (see above), and `skipped: { "reason": "busy" | "budget" | "partial" | "failed" | "loading" | "degraded" | "closed", "since": "<time>", "groups": null, "error": null }` while the checks pass it by — every search slot busy, a trace rule's span read out of its budget, a read of part of its window that left the rule, or any group it tracks, with no verdict, a check that failed (the server log says why, with its stack, once a minute per rule, and how many of its checks failed since), or its store unable to answer — `since` the first check of the run that did; `groups`, for `partial` on a rule split by groups, is how many of its tracked groups the last check left with no verdict while it decided the others (`null` when it decided none); `error`, for `failed`, is the last check's words when the fault is the filter's own — a pattern of a trace rule past its clock on a value, or a read's matches past theirs (see [Trace rules](#trace-rules-traceql-measure-groups)): they name the pattern and what to change — and `null` for any other failure, whose words may name a path or an internal of the server and stay in its log; it all goes at the first check that reads the rule and decides it, and a filter's fault as soon as the rule is saved with another filter. A rule that is not checked keeps its state and cannot fire.

**A group's key is data from the rule's source**, so `groups` is returned only to a user who may view that source (the Logs, Metrics or Traces view permission); anyone else gets `groups: null` and the counts. So are the words of a filter's fault, which give the length of a value the filter met: anyone else gets `skipped` with `error: null`. In `…/history` and `…/silences` such a user sees a group's entry with `groupId: ""` and `group: "(a group)"`.

`POST/DELETE …/{id}/ack?group=<id>` acknowledges one group; without `group`, every firing group of the rule. `DELETE …/{id}/groups/<id>` forgets one group (see Forgetting a group, above). `POST …/silences` takes `"group": "<id>"` to silence one group of a rule it tracks (`400` for a group it does not); a silence without `group` mutes the whole rule, its groups included. A silence mutes what the rule sends, but for the resolve of an incident that something went out of before it (see A silence, and what goes through it, above). Naming a group takes the view permission of the rule's source, as seeing it does: without it the answer is `403`, whatever the id. `…/history` entries of a group carry `groupId` and `group` (its label). An entry of a resolve an operator's act made carries `note` — `group forgotten by <login>`, `rule changed`, `rule disabled` or `rule deleted` — which a user who may not see the group reads too; every other entry has `note: null`.

> **Changed in this release — forgetting a group, and the note of an operator's close.** A group gone for good — a retired service under `count < 1` — could only be silenced: it fired for good and held its place, so a new service could go untracked. `DELETE …/{id}/groups/<id>` now forgets it (see Forgetting a group, above). The history kept no reason for a resolve an operator's act made: its entries now carry `note`, null on every entry written before this release.

> **Rolling back** to a build before this one: it reads the row of a forgotten group whose resolve no check has sent yet as a group it tracks — the forget undone, nothing sent, the group firing at its receivers as before — and its writes of the group leave the row marked: upgraded again, the group is forgotten once more, and the first check sends its resolve if the row says it fires. Let the rule's next check run after a forget before rolling back: it deletes the row. The older build does not read the history's `note`, and keeps it.

### Notifications of a rule split by groups

One message per rule and check, listing the groups that fired — or resolved, were re-sent, or escalated — together: the first five by name with their values, then a count of the rest, the number of other groups still firing, and the groups past the threshold that were not tracked. Template placeholders: `{{groups}}` (those lines), `{{group}}` (the worst group's label), `{{count}}` — a split rule's; in the template of any other rule they stay as written. A webhook body keeps its fields — `value` is the worst group's — and adds `rule` (`id`, `measure` — `"p95(duration)"` (in ms), `"error rate %"`, `"max(http_latency)"`, `"count"`, `"traces"`, or `null` for a log count and a trace rule of the old kind — `groupBy`), `readNote` (`by the newest 10,000 spans of the window — its last 42 s`, `part of the window's trace data could not be read`, or both, when a trace rule decided on part of its window, else `null`), `groups` (`id`, `key` as an object of group-by names, `label`, `value`, `note`), `otherFiring`, `groupsOverLimit` and `note` (why a rule as a whole resolved other than by its value, or `null`); **every rule's webhook body now carries these fields**, a rule not split with `groups: []`. PagerDuty gets one event per group, its `dedup_key` the rule's id and the group's, so each group opens and resolves its own incident; the groups go four at a time, each on its own, so one that fails keeps no other from its own. An event has 15 seconds, its tries included, and each try 5 of them to be answered: one PagerDuty answers with `429` or a `5xx`, does not answer within a try's 5 seconds, or whose request fails, is sent again after a wait that doubles from one second, and no wait is begun that would end past its 15 seconds — answered `503` at once, an event is given up at its fourth try, 7 seconds in; not answered at all, at its third, cut at 15 seconds. One it refuses with any other `4xx` is not sent again. Once one of a notification's events is not taken within its 15 seconds, PagerDuty is down for the rest of that notification: each of its events not sent yet is tried once. So a notification's part for PagerDuty ends within one event's 15 seconds and then 5 seconds for each four of its other events: 2 minutes 15 seconds for a hundred groups PagerDuty does not answer, 7 seconds for a hundred it answers `503` at once. A PagerDuty slow to take events, but taking them, may take each one's 15 seconds, four at a time — 6 minutes 15 seconds for a hundred; that is not cut, as cutting it would drop events PagerDuty takes. An event that does not go is said in the server log with the rule, the group's id, PagerDuty's last answer, what the last try came to when that was not its answer — `500 (InternalServerError), then no answer within 5 s`, the time that try had — and how many tries it had; one not sent again because PagerDuty was down says so. An incident's title — the rule's name, the group's label, the value against the threshold — is cut to PagerDuty's 1 024 characters, the name and label shortened with an ellipsis, so a long label does not have the trigger refused.

What one check sends reaches each channel in the order the check decided it — a resolve (a rule's or its groups' close for `rule changed` first), then a first notification, a re-send, an escalation — one after another: a channel gets the next only once it has answered the last, or failed — PagerDuty once it has answered every group of the last. The channels go side by side, so one that does not answer holds back only its own. A rule's checks are ordered with one another at each channel too: what a check sends to a channel goes once that channel has answered, or given up, what the rule's check before it sent there — so a channel slower than the checks, at least 15 seconds apart, does not get a group's resolve of one check before the trigger of the check before it, and the rule's other channels do not wait for it. A channel is known by where it sends — its type and its URL, routing key, bot and chat, mail server and address, or its steps' methods and URLs — not by its place among the rule's channels or what else it says: an edit that keeps where a channel sends keeps the order of what it is sent across the edit, two channels of a rule that send to one place get it in one order, and a channel whose destination an edit changes is a new receiver, with an order of its own. Each send has a limit: an HTTP request is given 15 seconds to answer — a webhook's, a chat's, Telegram's, each step of an HTTP flow — a PagerDuty event 15 seconds with its tries (above), and an email 30 seconds to be handed to its mail server, its connection included, held to that by the server itself: the system's own time-out for a connection being made — 21 seconds on Windows, about two minutes on Linux — does not hold it longer. Past it the email is given up, and said in the server log. While a channel takes its limit on every send, up to four of a rule's checks wait their turn at it; past them the oldest waiting goes at once, beside the one the channel has not answered, and the newest waits at the end — none overtakes one decided before it — and the server log says, once a minute per rule and channel, naming the channel by its place in the rule and its type, that that receiver may get its notifications out of order. A stop of the server waits up to 5 seconds for what the last checks handed to the channels; a notification waiting its turn behind one its channel has not answered goes only if that answer comes within them, which holds back no other channel. The server log says how many checks' notifications, and of which rules, were not waited for, and they may not reach their receivers.

> **Changed in this release — the order of a check's notifications.** Each notification went out on its own, so a channel could get them in any order. A rule changed while a group fired, its keys kept and no `for`, resolves the group and fires it again in one check: PagerDuty could take the trigger first — joined to the incident still open — and the resolve after, which closed that incident while the group fired, with nothing more said unless the rule re-sends. A chat could end on "resolved" for a group that fires. Each channel now gets them in order — and a rule's checks one after another at each channel, so a slow receiver no longer gets one check's resolve before the check before it's trigger, and holds back no other channel. An email had no time limit: a mail server that did not answer held every notification after it. It now has 30 seconds. A PagerDuty event was sent once, a split rule's groups one after another, and one whose request failed kept the rest of the check's groups from theirs: each group's event now goes on its own, and one PagerDuty did not take for now — `429`, a `5xx`, no answer — is sent again within its 15 seconds.

A group's key values are thus sent to the rule's channels — data from the logs, spans and metric labels, set by whoever sent them (a request path, a user agent, a span attribute). In Slack, Discord and Teams a label or note is escaped for the chat's markup, so `<!channel>` or `[x](http://…)` in a key is shown as written, not acted on, and Discord is told to ping no one; a webhook's JSON, Telegram's and email's plain text carry it as it is.

An HTTP flow writes every `{{alert.*}}` value as text of the place it goes into: URL-encoded in the URL and in a `form` body, as a JSON string's content in a `json` body — so `"text": "{{alert.message}}"` is valid JSON, line breaks and all — as XML text in an `xml` body (a line break as `&#10;`, so it reads back the same in an attribute), and on one line in a header, where each control character becomes a space (a line break there kept the request from being sent at all). A `text` body takes the value as it is. Secrets (`{{secret.NAME}}`) and values captured from earlier steps go in as written: they are the admin's own, and may be a whole URL.

> **Changed in this release — HTTP flow values.** `{{alert.*}}` values were inserted as they were: a quote in a group's label broke a JSON body or added fields to it, an `&` in it added a URL or form parameter, and a line break in a header lost the notification. They are now escaped by place, `{{alert.name}}` and `{{alert.at}}` included (the `+` of a time zone is `%2B` in a URL, where it used to read as a space). A value written into a JSON body outside quotes — `"value": {{alert.value}}` — is a number and comes out as before.

> **Changed in this release — every incident is announced.** A rule with no wait before firing (`forSeconds: 0`) that fired, resolved and fired again announced only its first incident: the next one was neither sent nor written to the history — or went out as a repeat, with `repeatSeconds` set — until the server restarted. Every incident is now sent and written; one that begins within the cooldown of the last message is sent when the cooldown is over. The same holds for each group of a split rule.

### The link of a notification

A notification of a rule that [counts traces](#trace-rules-a-count-of-traces) leads to the Traces page with the same search, over the window that was counted. The server has to be told at what address people open it, [`Ameto:PublicUrl`](CONFIGURATION.md#server-options): without it there is no link, and a notification of any other rule has none.

Each channel gets it as it reads one. In Slack, Discord and Teams it is the words **Open in Traces** at the end of the message; in Telegram and email the address itself. PagerDuty gets it in the `links` of each event that opens an incident or sends it again, and a webhook in `link` (`null` when there is none). An HTTP flow has it as `{{alert.link}}`, which is empty when there is none. A message by a `template` has it where the template says `{{link}}`, and nowhere else; in the template of any other rule `{{link}}` stays as written. A message that would be longer than 4,000 characters with the link goes out without it, as Telegram and Discord refuse one of more than 4,096.

The window is in the address in UTC, to the second (`cfrom=2027-01-01T07:10:30Z`), and the page shows it in the time of the browser.

---

## AI access (MCP)

`POST /mcp` is a [Model Context Protocol](https://modelcontextprotocol.io) endpoint for AI assistants: read-only log tools — six built in, and the saved queries you publish as tools — with confidential values replaced by tokens in every answer, and every call recorded. It is described in [MCP.md](MCP.md), together with its settings API under `/api/mcp`.

**Auth:** `Authorization: Bearer <profile key>`. A profile key is created under Settings → AI / MCP and is accepted on `/mcp` only: it is not an API key and opens no other route. An API key or a user's token is not a profile key.

**Response `401 Unauthorized`:** no profile key, or one that belongs to no profile.  
**Response `503 Service Unavailable`:** the endpoint is switched off in Settings, or the server cannot read the secret its masking tokens are made with ([CONFIGURATION.md](CONFIGURATION.md#ai-endpoint-ametomcp)); `error` says which.

Registered only when `Ameto:Mcp:Enabled` is `true` (the default).

---

## Auth providers (OAuth)

| Endpoint | Purpose |
|----------|---------|
| `GET /api/auth/providers` | Configured OAuth providers (for the login screen). |
| `GET /api/auth/oauth/{provider}` | Begin the OAuth flow for a provider. |
| `GET/POST/DELETE /api/users/oauth-domains` | Admin: manage the OAuth email-domain allowlist / auto-provisioning. |

Per-user **view permissions** (Logs / Metrics / Traces / Stats) are set on the user object (`POST/PUT /api/users`) and enforced server-side per request.

---

## Replication

The endpoints of the peers, `ping` and `segments`, are registered only when `Ameto.Replication.Enabled = true`.

### `GET /api/replication/nodes`

List this node and the peers it has heard from, by `id`, with their health. Without a cluster (`Enabled = false`) the list is empty.

**Auth:** `manager`.

**Response `200 OK`:**
```json
[
  {
    "id": 1,
    "address": "http://node1:5341",
    "lastSeenUtc": "2026-05-20T10:05:00Z",
    "healthy": true,
    "local": false
  }
]
```

`local` marks the node that answers: it is always `healthy`, and its `lastSeenUtc` is the time of the answer. A peer is `healthy` while its last ping is at most 30 s old. A seed node that has never answered is not listed.

### `POST /api/replication/ping`

Peer-to-peer presence exchange. **Auth:** the `X-Ameto-Replication` header must carry the configured replication secret; a blank secret fails closed, so an enabled-but-unconfigured node accepts nothing.

**Body:**
```json
{ "nodeId": 1, "address": "http://node1:5341", "timestamp": "2026-05-20T10:05:00Z" }
```

**Response `200 OK`:** this node's own `PeerPayload`.

### `POST /api/replication/segments/{nodeId}/{segmentId}`

Receive a replicated cold-tier segment from a peer. **Auth:** the `X-Ameto-Replication` header must carry the configured replication secret (same as `/ping`).

**Body:** raw `.seg` file bytes (`application/octet-stream`).

| Status | Meaning | Retry? |
|---|---|---|
| `204 No Content` | Registered. A re-push of a segment this node already holds also returns 204: the entry and the bytes already held are **kept** and the pushed body is discarded — the push is idempotent, not a refresh. The header carries no digest, so "already holds" is decided on the header fields; keeping the served copy is the safe side of that comparison. | — |
| `400 Bad Request` | Either the route did not bind — `{nodeId}` is a `uint` and `{segmentId}` a `ulong`, and a URL carrying anything else is rejected by model binding **before the secret is checked**, with no body of ours — or the body was read but is not a segment file, in which case nothing was registered and the received bytes were discarded. | No — neither the URL nor the bytes change on their own. |
| `401 Unauthorized` | The `X-Ameto-Replication` header is missing or does not match the receiver's configured secret. Note the row above: an unroutable URL never reaches this check. | No. |
| `409 Conflict` | Three causes. The machine-readable cause is in the **`X-Ameto-Conflict`** response header — `different-segment`, `allocated-locally` or `unreadable-incumbent` — which the sender branches on (the body is prose for humans); an absent header means a pre-header receiver, whose only causes were the two NodeId ones. Two mean two nodes are configured with the same `NodeId`: a **different** segment already holds this `(nodeId, segmentId)` on the receiver, or the id falls inside the span the receiver's own allocator has handed out — a local flush, merge or WAL replay holds it or is about to publish under it — or at or past the highest id that allocator can be raised to (the last 2³² usable block ids), where nothing keeps it from handing the id out later. The third says nothing about NodeId: the path is occupied by a file the receiver **could not read**, so it refused to adjudicate and kept what is on disk. In every case the pushed segment was **not** registered. | For the two NodeId causes: no — permanent until one of the nodes is renumbered. For the unreadable-incumbent cause: yes, after the file on the receiver is removed or repaired. |
| `413 Content Too Large` | The body is larger than `Ameto:Replication:MaxSegmentBytes` on the **receiver** (default 512 MB). Nothing was written. | No — the same bytes are the same size. Raise the limit on the receiver, or the sender will never place this segment. |
| `500` | The receiver could not take the body: a disk error writing or placing the file, or a body that stopped arriving mid-push. | Yes — both causes are transient, and the same body over a healthy connection will land. |

Segment ids are monotonic **per node**, so `(nodeId, segmentId)` — not `segmentId` alone —
identifies a segment across a cluster. A 409 carrying either NodeId cause is a deployment
fault rather than a push failure (the `unreadable-incumbent` cause is neither — it is a local
file problem on the receiver, and clears with the file):
the receiver cannot tell which of two senders claiming one `NodeId` is the stranger, so it
refuses the second and reports it to the sender, which is the only party positioned to tell a
duplicate-NodeId deployment from a healthy push.

The pair a 409 is decided on comes from the **file header**, not from the route. The receiver
reads the segment it was sent and takes `(nodeId, segmentId)` out of it, so a sender that
addresses a body to a URL the body itself disagrees with gets a verdict about what it sent — and
the message names the id in the URL, which is then not the id the receiver compared. A push
built by `SegmentReplicator` always addresses the segment it is sending, so route and header
agree; a hand-made push need not, and this is the one place that shows.

`413` is worth setting deliberately rather than leaving to the framework, whose own default is
30 MB. What a peer pushes is a hot-tier **level segment** — replication is triggered by a flush
publishing and by nothing else, so merged segments are not offered to peers — and one flush
starts from a 64 MB budget (`Ameto:HotTier:MaxSizeBytes`, configurable upward) with the segment's
own compression the only thing between that and the wire, so 30 MB can be cleared without anything
unusual happening. The
default ceiling of 512 MB is the merge target measured before compression: larger than anything
this system builds, so a legitimate body is never what it refuses. The receiver raises the limit
for this endpoint alone, and only after the secret matches.

The `Retry?` column states what a sender **should** do, not what this one does. `SegmentReplicator`
pushes each segment once per healthy peer, fire-and-forget; a non-success status is logged as a
warning and that segment is not offered to that peer again. So `500` is retryable in the sense
that the same bytes would land, not in the sense that this implementation will resend them.

---

## Health

### `GET /health`

No auth required. Always returns `200 OK`:

```json
{ "status": "ok", "utc": "2026-05-20T10:00:00Z" }
```
