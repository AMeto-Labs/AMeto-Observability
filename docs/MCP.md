# AI access (Model Context Protocol)

Ameto serves a [Model Context Protocol](https://modelcontextprotocol.io) endpoint at `/mcp`, so an
AI assistant — Claude Code, Cursor, VS Code, an agent of your own — can investigate logs and
traces: look at the shape of a time window, read events, count and group them, open one event with
what happened around it; find traces with TraceQL and read one as a tree of spans; see which alerts
fire and propose a rule.

Three things make it different from handing an assistant a read API key:

- **The assistant gets tools, not the REST API.** Six read-only log tools, four
  [trace tools](#trace-tools), and the tools you publish yourself: a saved query with parameters,
  which the assistant calls by name. Answers are written for a model: grouped by message template,
  cut to a size budget, with a cursor to continue. Where an admin allows it, the assistant also
  [saves queries](#saved-queries) for the people who use Ameto, and reads the
  [alerts](#alert-tools) and proposes rules for an admin to approve.
- **Confidential values are hidden on the way out.** Field rules and value detectors replace them
  with tokens before an answer leaves the server — in events and in spans alike. The store, its
  indexes and the UI are untouched.
- **Every call is recorded** in the log store itself, with what was asked and how much was hidden.

It covers logs and traces. Of the metrics it has the names and the labels, for a rule over one; their
values are not exposed yet.

The endpoint is on by default and useless until an admin creates a profile: without a profile key
every request is answered `401`. `Ameto:Mcp:Enabled: false` removes it altogether (see
[CONFIGURATION.md](CONFIGURATION.md#ai-endpoint-ametomcp)).

## Connecting a client

Create a profile under **Settings → AI / MCP** (or `POST /api/mcp/profiles`) and copy its key. The
key is shown once.

**Claude Code**

```bash
claude mcp add --transport http ameto https://ameto.example.com/mcp --header "Authorization: Bearer $AMETO_MCP_KEY"
```

**A repository's `.mcp.json`**, shared with the team; each developer keeps the key in the
environment variable, so it never goes into the file:

```json
{
  "mcpServers": {
    "ameto": {
      "type": "http",
      "url": "https://ameto.example.com/mcp",
      "headers": { "Authorization": "Bearer ${AMETO_MCP_KEY}" }
    }
  }
}
```

**Anything else:** the transport is Streamable HTTP and the credential is
`Authorization: Bearer <profile key>`. Under `Ameto:BasePath` the address is `<prefix>/mcp`.
Settings → AI / MCP → Connection writes the snippet for Claude Code, Cursor and VS Code with the
server's own address in it.

To check a key from a terminal — the tools it is offered:

```bash
curl -s https://ameto.example.com/mcp \
  -H "Authorization: Bearer $AMETO_MCP_KEY" \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -H "MCP-Protocol-Version: 2026-07-28" \
  -H "Mcp-Method: tools/list" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}'
```

A request of revision `2026-07-28` has no session to lean on, so it names its method in the
`Mcp-Method` header (and, for `tools/call`, the tool in `Mcp-Name`) and carries the revision and
the client's capabilities in `_meta`; the server answers `400` with the missing piece named when
one is left out. An MCP client library does all of this itself.

Two generations of the protocol are served on the one address. A client on revision `2026-07-28`
is served per request, with no session. A client that opens with `initialize` (`2025-11-25` and
earlier) gets the session it expects; such sessions end after 30 idle minutes, and at most 200 idle
ones are kept.

| Answer | Meaning |
|--------|---------|
| `401` | No profile key, or a key that belongs to no profile. An ingest or read API key is not a profile key, and neither is a user's token. |
| `503` | The endpoint is switched off in Settings, or the server cannot read [the secret of its tokens](#tokens). `error` says which. |

## In the UI

**Settings → AI / MCP** (administrators) is the whole of this document as a page, in five tabs:

| Tab | |
|-----|---|
| Connection | The endpoint's address and its switch, a ready snippet per client, the last 24 hours in four figures, and the server-wide [limits](#limits). |
| Profiles | The [profiles](#profiles): a list, and the card of one — its tools in a group per signal, services, masking mode and limits. A key is shown once, when a profile is created or its key rotated. |
| Masking | The [field rules](#field-rules) with the signals each applies to and how often each hid a value in the last day, the [rule packs](#rule-packs), what a span or a series never has hidden, the [detectors](#detectors), the token secret, and a preview: one real event — or span — as it is stored next to the same one as an answer would carry it, with what hid each value. |
| Tools | A switch per built-in tool for the whole server, in a group per signal and one each for the [saved queries](#saved-queries) and the [alerts](#alert-tools), the [published tools](#published-tools) with their editor and its test run, and the tool list one profile's key is offered. |
| Activity | [The record of calls](#the-record-of-calls), newest first, by signal or those about the alerts if asked, and one call taken apart: arguments, the filter — or the TraceQL — as written, what was hidden and by what, what it saved. |

The rules an assistant proposes are on the **Alerts** page, above the rules in force, for administrators: see
[Alert tools](#alert-tools).

Everything the page does goes through the [settings API](#settings-api) below.

## Profiles

A profile is a key and what that key may do.

| Setting | Default | Meaning |
|---------|---------|---------|
| Tools | the six log tools | Which tools the profile is offered. A tool that is switched off is not in its tool list and cannot be called. The [trace tools](#trace-tools), `metrics_catalog`, and the tools of the [saved queries](#saved-queries) and of the [alerts](#alert-tools) are each profile's own choice: a new profile is not given them. In Settings the switch of a whole group leaves a tool marked `writes` as it is: what saves something is switched on by itself. |
| Tools mode | built-in and published | `publishedOnly` offers no built-in tool: the profile can call the [published tools](#published-tools) it was granted and nothing else. |
| Services | all | The services whose events and spans the profile sees. Events and spans of other services are neither returned nor counted. |
| Masking | Standard | `standard` or `strict` — see [Hidden values](#hidden-values). One mode for every signal. |
| Free-form filters | on | Off withdraws `logs_search`, `logs_aggregate`, `logs_query`, `traces_search`, `queries_save`, `alerts_preview` and `alerts_create`, the tools that take a filter the assistant writes. |
| Rows per call | 200 | The most rows one answer returns: events, or the traces of a trace search. |
| Time window | 24 h | The widest window one call may ask for. A wider one is narrowed to its most recent part, and the answer says so. |
| Calls per minute | 30 | Counted per calendar minute; every call counts, one that is refused included. A call past it is refused with the seconds left. |

The server-wide limits (Settings → AI / MCP → Connection) are ceilings: a profile can only be
stricter.

A profile key is accepted on `/mcp` and nowhere else. It is not an API key: it cannot read
`/api/events` or any other route, so there is no unmasked road for it. Rotating a key replaces it
at once; deleting a profile ends its access at once.

No profile sees the service `ameto-mcp`, where the calls themselves are recorded, unless it is
listed among the profile's services.

A client is told about the tools of the signals its profile is offered tools of, and of no other:
the server's instructions to a profile with log tools alone say nothing about traces.

## Tools

| Tool | What it answers |
|------|-----------------|
| `logs_overview` | The shape of a window: events by level and by service, the most frequent message templates, the exception types. |
| `logs_search` | Events matching a filter, grouped by message template. |
| `logs_aggregate` | A table: `select count(*) where @l = 'Error' group by @service`. |
| `logs_query` | A table of fields of events, or of values picked from each group of events — out of a JSON or an XML body too, and by a subquery. For a profile with `traces_search` as well, of spans and of events and spans together. See [Queries](#queries). |
| `logs_context` | One event in full, the events of its service just before and after it, and the events of its trace. |
| `logs_fields` | The properties found in recent events: how often, which type, sample values, whether hidden — `= only` for a field hidden in every service the profile reads, `= only, no token` for one that some of them show as stored (see [Tokens](#tokens)). Ends with a filter-syntax reference. |
| `queries_save` | Keeps a query by name for people to open and run. Off until an admin switches it on. See [Saved queries](#saved-queries). |
| `queries_list` | The queries the profile has saved. |
| `alerts_list` | The alert rules over what the profile reads, with their state, and its own drafts. See [Alert tools](#alert-tools), for the three below too. |
| `alerts_history` | When those rules fired and were resolved. |
| `alerts_preview` | What a rule would say now and when it would have fired, without saving it. |
| `alerts_create` | Saves a draft of a rule for an admin to approve. Off until an admin switches it on. |
| `metrics_catalog` | The names, kinds and units of the metrics, and the labels of one: what a rule over metrics is written with. No values. |

A built-in tool can be switched off for the whole server (Settings → AI / MCP → Tools, or
`disabledTools` in `PUT /api/mcp/settings`). It is then offered to no profile, whatever the
profile's own list says: not in a tool list, and refused when called by name.

**Time.** `from` and `to` take ISO-8601 timestamps or relative values: `-15m`, `-2h`, `-1d`, `-1w`,
`now`. The default window is the last hour. Times are UTC.

**Filters** are the [filter expressions](FILTER_EXPRESSIONS.md) of the Logs page, with two
differences. Both are there for the hidden values (see
[What a filter may ask](#what-a-filter-may-ask-about-a-hidden-field)).

- **Plain words search the message template and the exception** — its type and its message — and
  not the property values. On the Logs page they search everything; here that would let any
  hidden value be asked for one substring at a time. To search a property, name it:
  `ci_contains(Note, 'refund')`.
- **A filter is built from a short list**: `=`, `!=`, `<`, `<=`, `>`, `>=`, `in`, `like`,
  `has()`, `isDefined()`, `startsWith()`, `contains()`, `endsWith()` and their `ci_` forms,
  `length()`, `regexMatch()`, and a value inside a document — `fromJson(Body).order.id = 5`,
  `fromXml(Body, '/Reply/Code') = 'E42'` — joined with `and`, `or`, `not` and parentheses. The other
  functions of the language (`toJson()`, `elementAt()`, `substring()`, …) are refused by name:
  several of them read a value by a road a field rule does not name.

A filter or a query is at most 4 000 characters, with parentheses nested at most 32 deep, and
holds at most 24 plain words in all, however they are grouped.

### Queries

`logs_query` runs a query of the [language of the Query page](FILTER_EXPRESSIONS.md) and answers with
its table. A query lists fields of events, or picks values from groups of them:

```sql
select @tr,
       first(Body where has(Url))               as request,
       first(fromXml(Body, '/Reply/ErrorCode')) as code,
       max(Elapsed) as ms, count(*)
from events
where @tr in (select @tr where ['1'].ServiceId = 9)
group by @tr
limit 20
```

```
2026-12-09 08:14:31 … 2026-12-09 09:14:31 UTC · 6 events read · 2 groups

@tr                               request                                                 code  ms  count
4bf92f3577b34da6a3ce929d0e0e4736  {"order":{"id":501,"CardNumber":"h:8022f3a7a876"}}      E1    21  3
7a9c31f0d2e84b6c9f15a0b3c4d5e6f7  {"order":{"id":500,"CardNumber":"h:c4496e1be0e8"}}      E0    20  3
```

- **What it takes** is what `GET /api/query` takes, but for `select *`: the fields are named, and
  `logs_search` shows whole events. Every condition in it — the `where`, one inside an aggregate, one
  of a subquery — is held to what a filter here is, and all of them together to 24 plain words.
- **It reads spans for a profile that has `traces_search` too**, and there is no switch of its own for
  it: see [Spans in a query](#spans-in-a-query). To any other a query `from spans`, of its own or in a
  subquery, is refused with the name of the tool it lacks.
- **A subquery reads the profile's services alone**, as the query around it does: a trace is not found
  by an event the profile does not see.
- **A row that shows an event counts as one**: rows of events, and groups with `first`, `last` or
  `list`, are at most the profile's rows per call. A table of counts and measurements is at most 200
  rows, as `logs_aggregate`'s is.
- **A grid while every value is short** — 80 characters —, else each row on its own with a value to a
  line, a long one cut. The answer keeps to the budget, and says how many of its rows are below. There
  is no cursor: a query is narrowed, or its `limit` lowered.
- **An XPath is a plain way down**, with `//` once at most — `/Reply/Code`, `//Code`, `/Reply/*/Code[2]/@id`,
  `//*[local-name()='Code']` — with `text()` at its end if need be. A condition on a value, `..`,
  `|` and the functions of XPath are refused: each of them asks about a value the path does not name.
  Where a value is compared, put in order or grouped by, the path has to lead to one text of its own:
  an element with others inside it has all of theirs together for its text, hidden ones too.

#### Spans in a query

A profile that has both `logs_query` and `traces_search` may query spans, and events and spans in one
table, as the Query page does (`from spans` and `from events, spans` in
[the language](FILTER_EXPRESSIONS.md)). The tool's description and the server's instructions speak of it to
those profiles alone.

```sql
select @name, count(*) as n, p95(@duration) as ms from spans where @service = 'api' group by @name order by ms desc
select @t, @service, @mt from events where @tr in (select @tr from spans where @status = 'Error')
select @tr, first(@name where @duration > 500) as slow, first(@mt where @l = 'Error') as said from events, spans group by @tr
```

- **A span is hidden as the trace tools hide it**: its attributes by the rules for traces, its name by a rule
  on `@name`, and its time, service, status, kind and duration by none. A name that begins as a JSON or XML
  document does is looked into here, which the trace tools do not do: what the rules for attributes hide is
  hidden in it, and in Strict mode, where there are such rules, the values its JSON objects and XML elements
  hold that no `keep` names.
- **In a table of both, a value is hidden by the rules for its own row**: of an event by those for logs, of a
  span by those for traces, as each is hidden `from events` and `from spans` alone. So one column may show the
  events' values as stored and the spans' as tokens. A group is of rows that show the key alike, so a value
  that one source hides and the other shows is two groups; and so is the hidden value of a property and of an
  attribute whose name begins with `@` where a rule may be about it, or about what stands in it, though both
  show one token. Where only one of the two sets of rules hides anything at all, a hidden value that begins as
  a document does is two such groups as well. A `keep` on a place inside a document counts there when it is of
  both sets of rules, and in a document that is hidden whole every rule of both counts.
- **What is asked of a table of both is asked of both.** On a field that either set of rules hides, a condition
  is `=`, `!=`, `in` or `has()`; there is no order by it and no sum; and it takes no token when one of the two
  shows it as stored.
- **`@name`, `@duration`, `@status`, `@kind` and `@parent` are the span's own there**, in Strict mode too. An
  event that carries a property called so is not among the rows of a table of both, for the logs have rules of
  their own for it; `from events` has it.
- **A subquery is judged by the rules of what it reads**, and a field hidden there is not compared with one
  that is shown here.
- **`@parent` is for a profile that sees every service.** The span another was called from may be of a
  service the profile does not see, and a query that asks for it is refused to a profile of some services.
- **Plain words are looked for in the name of a span**, beside the template and the exception of an event,
  and in no attribute. Where a rule hides `@name` they are refused.
- While the trace store is reading its disk after a start, or could not read a part of it, the answer says
  so, also of a trace asked for by its id, `@tr = '…'`; after it has shut down such a query is refused, and
  one that reads events alone is not.

### Saved queries

With `queries_save` the assistant keeps a query, under a name, for the people who use Ameto. They find it on
the **Query** page in the list **From AI**, with the profile's name and the time it was saved, open it, run it,
and save a copy of their own if they want to change it. It is one list for everybody, of which each sees the
queries over what they may read: the Logs scope for a query of events, Traces for one of spans. An admin
removes a query from it.

**Nobody's assistant saves anything until an admin allows it.** `queries_save` and `queries_list` are switched
on in a profile by name, and `queries_save` goes with its free-form filters. A query over events is saved by a
profile that has a tool which reads the logs, and one over spans by a profile with `traces_search`: saving
opens no signal.

**A query is judged before it is kept, as one that `logs_query` runs**, and refused in the same words. What is
kept is the text as the assistant wrote it, but for its conditions, which are written out anew where they have
to say something else:

- **A token becomes the value it stands for**, where a search would take it, and nowhere else. People run the
  query with their own rights and are shown the values, and a token means nothing on the Query page. A token
  the server no longer remembers is refused: the assistant runs the search again and saves with the new one.
- **The services of a limited profile are written into the query**, and into its subqueries:
  `and @service in ['payments', 'orders']`, unless it names some of them itself. One that asks for
  another service is refused, and the assistant is told which it may ask for. A query of a profile that
  sees every service is given nothing.
- **Plain words** become the conditions the search ran with: on the message template and the exception.

The assistant reads its queries back with `queries_list`, its own and no other profile's, **by the rules of
that moment**. A token it wrote the query with is that token again. Any other value that a rule or a detector
hides stands as `(hidden)`, also one a rule hides since: it is not turned into a token, or a list of made-up
values would come back as the tokens of them all. Saved back with that word in a string, a query is refused: it would
look for the word, in the place of the query that had the value. The assistant writes the value or its token there. Where the profile sees less than it did — it is limited to
services the query goes beyond, or lost the logs or the spans — the text is not shown.

**What is kept shows what it holds.** A character that does not show — one that turns the direction of the
writing, a blank letter, a soft hyphen — is refused in a name and in a query, but for the two that Persian and emoji
are written with.

A profile keeps at most 50 queries. One saved under a name it has used, in any case, takes the place of
that query. A query outlives its profile and keeps its name. Each save is in
[the record of calls](#the-record-of-calls), with what it saved.

### Alert tools

| Tool | What it does |
|------|--------------|
| `alerts_list` | The rules over what the profile reads: what each watches, its threshold, its value at the last check, the groups that fire, the silences, and the kinds of channels it is sent by. Then the profile's own drafts that wait. `firing: true` for those that fire now, `rule` for one by its id. |
| `alerts_history` | When those rules fired and were resolved, newest first, with the value they fired at. The last day by default. |
| `alerts_preview` | What a rule would say now and, with `range` (`6h`, `1d`, at most `7d` and the profile's window), when it would have fired. Saves nothing. |
| `alerts_create` | Saves a draft of a rule. `name` and `why` — the reason, for the admin — are required. |
| `metrics_catalog` | The metrics with their kinds and units; with `metric`, the labels of one and up to 20 values of each. No values of the metrics themselves. It is the tool a profile needs for rules over metrics. |

**A rule an assistant proposes does nothing until an admin approves it.** It stands on the **Alerts** page, above the
rules in force and for administrators alone, with the profile's name and its reason. *Review* opens it in the
rule editor with the preview of the last day; the admin changes what they like, adds the channels and approves it,
or rejects it. What comes into force is the rule as it stood in the editor then, and not what the assistant may have
written over the draft meanwhile. From then on it is the admins': the assistant reads it as any other rule and cannot
change it, turn it off or delete it. An approved rule without a channel fires on the Alerts page only.

**No tool takes or gives anything about a channel** but its kind and how many there are: `sent by: Telegram, Email ×2`.
An assistant does not acknowledge, silence or switch off a rule either.

**A rule is written in the words of the searches**, for any of the three signals, and each needs a tool that reads
that signal: one that reads the logs, `traces_search`, `metrics_catalog`.

| `signal` | What is compared with `threshold` |
|----------|----------------------------------|
| `logs` | `filter` as `logs_search` takes it, and `measure`: `count` (the default), or `count_of`, `sum`, `min`, `max`, `avg` of a `property`. |
| `traces` | `filter` in TraceQL as `traces_search` takes it, and `measure`: `count` of spans, `error_rate` in percent, `p50`, `p95`, `p99`, `max`, `avg` of their durations in milliseconds; or `traces`, the number of traces a `trace_search` finds, as the Traces page lists them. |
| `metrics` | `metric`, `aggregation` (`last`, `avg`, `min`, `max`, `sum`, `rate`, `increase`, `quantile`) and `labels`. |

With `group_by`, an alert for each group, or with `per_group: false` one for the group furthest past the threshold;
`comparator`, `window` (5 minutes by default, at least one), `for`, `severity`. The rule goes through the checks the
page saves one by ([API](API.md#alerts)), and a refusal begins with the argument it is about: `filter: …`,
`group_by: …`. A character that does not show, such as one that turns the direction of the writing, is refused anywhere in it: the
admin has to read the rule that will work. So is `(hidden)`, which stands in `alerts_list` for a value the profile may
not read, in the place of a value: a draft written anew with it would watch for that word.

**It is judged as a search is, and then kept as a [saved query](#saved-queries) is.** The filter passes the guard in
the same words; a hidden field can be counted and grouped by, and not summed or put against a threshold of its own;
a token becomes its value where a search would compare it — in a filter, or as the value of a label whose
values are hidden from every service the profile reads — and nowhere else. The services of a limited profile are written into the rule,
since it goes on working where no profile is asked: into the filter, or as the label `service.name` of a metric — there as the metric's own
series spell them, since labels are compared letter for letter.
Such a profile may count the traces of one of its services, and by nothing but the service: the other fields of a
`trace_search` are asked of the whole trace, the spans of other services in it. A preview leaves out of a `sum`, a
`min`, a `max` and an `avg` the values an [aggregate](#aggregates) leaves out, and says how many; a rule in force
counts them in. One whose `range` takes longer to read than a call has answers with the value now and the most recent
part of the history, and says how much of it was read.

**What a profile is told of the rules**, whoever wrote them, is what it could have asked itself:

- A profile limited to services is told of the rules that are of its services by themselves — their filter says so — and
  of no others, nor how many there are: that a rule `count(*) where Amount > 1000000` fires is an answer about every
  service. A rule over a signal the profile has no tool for is not listed, and the answer says which signals those are.
- A value a person typed into a filter stands as `(hidden)` where a rule or a detector hides it, and is not turned into a
  token. A rule whose filter the guard would refuse — one that orders a hidden field — is listed by its name and its state, without its
  filter and its numbers. Names, reasons of silences and the keys of groups go past the rules and the detectors.
- The value of a rule that sums a hidden field is not shown, nor one that reads as an identifier, nor — of a rule in
  force, which adds up what an answer leaves out — a sum, a `min`, a `max` or an `avg` of a billion or more, unless a
  `keep` rule shows the field. The threshold, which somebody wrote, is.
- Groups of one value, and groups whose values are hidden, come in the order of their keys as the answer shows them:
  any other would say how the hidden ones compare. So do the values of a label in `metrics_catalog`. A rule keeps of a
  key longer than 256 characters its beginning alone, and such a key is shown as `(a text too long to show)`, but for a template
  and the like and a field a `keep` rule shows: of a card number cut in two no detector knows the half.
- Of a rule saved since its last check the state is not shown: it is that of the rule as it was. Nor is the time a rule
  that goes on firing was last sent, where that was before it was last changed.
- A limited profile gets no entry of a rule's history from before the rule was last changed: it may have been of other
  services then. Any other is told that there was one, without the numbers.
- What is wrong with a rule that cannot be checked or sent is on the Alerts page, and not in an answer: the words
  may quote a value or an address.
- A rule that watches the assistants' own calls is not listed, or the assistant would read how near it is to being
  noticed: one that names the service `ameto-mcp` — but to a profile given that service by name —, and one that names no service and has a field of [the record of calls](#the-record-of-calls)
  little else has — `RefusalKind`, `Refusal`, `Repeats`, `Masked`, `MaskedBy`, `Tool`, `ToolId`, `Profile`, `ProfileId` — or the words
  `AI call`. One on `Status` or `ElapsedMs` alone could be of anything and is listed: name the service in it.

A draft is read back by its profile alone, with the tokens it was written with. `draft` with its id writes a draft that
still waits anew. At most 20 wait at a time, and then the assistant is told to replace one or to ask for a decision.
Drafts outlive their profile.

### What an answer looks like

```
16 events · 3 templates · 2026-12-09 08:14:31 … 2026-12-09 09:14:31 UTC · newest first
date 2026-12-09 (UTC)

[1] Payment {PaymentId} for card {CardNumber} declined: {Reason}
×9 · Error · payments-api · Reason = insufficient_funds · Currency = KZT · MerchantId = h:221c49be40c9
ref           @t            PaymentId   CardNumber      Amount  Elapsed
2ye2ct5zmfpc  09:12:44.103  pay_8f31c8  h:8022f3a7a876  12580   836
2ye2cndw2yo0  09:12:41.103  pay_8f31c7  h:c4496e1be0e8  12570   829
2ye2chlsjhmo  09:12:38.103  pay_8f31c6  h:1500d0e1aa69  12560   822
2ye2cbtp00lc  09:12:35.103  pay_8f31c5  h:eb4cf0510aa0  12550   815
2ye2c61lgjk0  09:12:32.103  pay_8f31c4  h:f3200135b67a  12540   808
2ye2c09hx2io  09:12:29.103  pay_8f31c3  h:8de256dd5928  12530   801
2ye2buhedlhc  09:12:26.103  pay_8f31c2  h:a25d69f11749  12520   794
2ye2bopau4g0  09:12:23.103  pay_8f31c1  h:e1f6f613f2d0  12510   787
2ye2bix7aneo  09:12:20.103  pay_8f31c0  h:a591696520b0  12500   780

[2] Retrying payment {PaymentId} after {Elapsed} ms
×3 · Warning · payments-api
ref           @t            PaymentId   Elapsed
2ye2b3h5wcg0  09:12:12.087  pay_8f31b2  520
2ye2atubzw1s  09:12:07.087  pay_8f31b1  460
2ye2ak7i3fnk  09:12:02.087  pay_8f31b0  400

[3] Card {CardNumber} authorised for {Amount} {Currency}
×4 · Information · payments-api · Currency = KZT
ref           @t            CardNumber      Amount
2ye29gkalzb4  09:11:41.512  h:2e7f83190c3f  15360
2ye28rij9lhc  09:11:28.512  h:9aca690697f1  15240
2ye282grx7nk  09:11:15.512  h:cfd0aed21d30  15120
2ye27df0ktts  09:11:02.512  h:c2886f6f8ddc  15000

more: call again with the same arguments and cursor=4uv1gil5don4.2ye27df0ktts.4uv1gjjo4728.4uv1g30an9a8.4uv1gjjo4728.ec534399
```

- **The message is not rendered.** The server does not store rendered messages; the assistant gets
  the template and the properties, as the event was written.
- **A template is printed once**, with the rows under it. A value every row of a group shares
  (the level, the service, `Reason` above) moves into the group's header line.
- **`ref`** identifies an event for `logs_context`.
- **The answer is cut to a budget** (8 000 tokens by default, estimated at three characters a
  token). What is shown is a prefix of the result in the order asked for; the last line gives a
  `cursor` to continue, or says `end of results`.
- **The cursor holds the window and the search.** It is where the answer stopped; the window the
  search reads, with the instant its relative times were resolved against; and a print of what
  the search searches with: the filter as written, its ends trimmed; `service` as written, in its
  own case; `levels` as a set, all six as none; and `order`. A filter written with other spaces
  inside, or a service in another case, makes another print, and a call that goes on with it is
  refused though it would find the same events: a refusal costs a call, while another search
  taken for this one would lose events. A call that goes on from the cursor reads its window at
  an end it does not name — the default window is not taken — and resolves an end it names, a
  relative time too, against that instant. So the call the `more:` line asks for, with the cursor and the first call's other
  arguments — `from` and `to` may be left out —, reads the same window however long after the
  first it comes, and skips none of its events. A window resolved again at each call would move
  from under the cursor: newest first, the events near its start would fall below it before a
  call reached them; oldest first, a start that rose past the cursor would skip those between
  them. Either window is held to the widest the profile may ask for. A call that passes a cursor
  with a window of its own goes on from the cursor in that one and says so, with both windows to
  the millisecond, naming the part of it no call read when there is one: newest first, after the
  end of the cursor's window; oldest first, before its start. A call that passes a cursor with
  another filter, service, levels or order is refused: the events past the cursor would be another
  search's, none of them read, and the answers would end over them without a word. `fields` and
  `limit` change no event the search reads, and may differ. A cursor of two parts, as the
  releases before this one gave it, holds neither: the call resolves its own window, and searches
  with what it passes, as they did.
- **After a cursor, an answer with nothing left says `end of results`**, never that no events
  match: the answers before it sent events of the window.
- At most 14 property columns are printed for a group; the rest are named, and `fields` selects
  which ones to see.

`logs_overview` runs three aggregations (events by service and level, the 12 most frequent
templates, the 10 most frequent exception types). `logs_aggregate` returns at most 200 rows and
marks an answer `PARTIAL` when the scan stopped early, or when a pattern of the filter ran out of
time on some values — the numbers are then floors; `logs_search` and `logs_query` say the second
too. Its `sum`,
`min`, `max` and `avg` are made of measurements (see [Aggregates](#aggregates)).
`logs_context` looks one hour either side of the event for its neighbours and 30 minutes either
side for its trace, and keeps to the answer budget like every tool: of an event with more
properties than fit, it says how many were left out. `logs_fields` reads up to the 1 000 most
recent events of the window and lists the 60 most frequent properties.

### Trace tools

| Tool | What it answers |
|------|-----------------|
| `traces_overview` | Per service: spans, errors, the error rate and the p50, p95 and p99 of span durations; the calls between services, with their errors and p95. |
| `traces_search` | Traces with at least one span matching a TraceQL filter, newest first. |
| `traces_get` | One trace as a tree of spans, with their attributes; or one span with all of its attributes. |
| `traces_fields` | The attributes found in recent spans: how often, which type, sample values, whether hidden — marked as `logs_fields` marks a property. Says whether span names are hidden, and ends with a TraceQL reference. |

They read through the trace engine's own interfaces — the TraceQL executor of the Traces page, the
span search, the counts by service — and differ from the page in what they do with the result:
narrow it to the spans the profile sees, hide what the rules hide, and write it short. A log
event's `@tr` is a trace id `traces_get` takes, and a tree ends with the `logs_search` filter for
the trace's events when the profile is offered that tool.

**Filters** are TraceQL in braces, as on the Traces page, and one span must meet the whole filter:
`{ status = error }`, `{ .http.route = "/pay" && duration > 500ms }`,
`{ service = "checkout" && .http.response.status_code >= 500 }`, `{ kind = server && .db.system != nil }`,
`{ name =~ "GET /orders/.*" }`.
An attribute is written with a leading dot and without a `span.` or `resource.` prefix. Strings are
in double quotes, where a backslash begins an escape (`\"`, `\\`, `\n`), or in backticks, where it
stands for itself, as a pattern needs: `` name =~ `/orders/\d+` ``. They are compared without regard
to case. `=~` and `!~` take a regular expression on `name`, `service` or an attribute, anchored at
both ends and blind to case, as on the Traces page ([API](API.md#traces)); a string with none of
`\ . * + ? | ( ) [ ] { } ^ $` is compared as `=` and `!=` compare it, and there is no other
substring match. `nestedSetParent < 0` asks for root spans and `nestedSetParent >= 0` for the others,
to a profile that sees every service. A filter is at most 4 000 characters. A filter may compare
attributes, `name`, `service`, `kind`, `status` and `duration`; a kind of condition the guard does not
know is refused by name (see [What a filter may ask about a hidden field](#what-a-filter-may-ask-about-a-hidden-field)).
`event.exception.type`, `event:name` and `statusMessage`, which the Traces page takes, are refused as well:
no tool shows a span's events or the text of its status yet.

**A pattern that runs too long stops the call.** A regular expression that runs longer than
250 ms on one value, or a call's matches that run longer than 5 s all together — those of its
pages and of its reads of whole traces —, end a search as they end a query on the Traces page. A
call stopped so before it sent a row or read a page through is refused (`RefusalKind` `input`,
recorded as `Refused`, never as `Failed`, and not logged as a server error) in the engine's words,
which name the slowest pattern and say what to change. A call stopped after that answers what it
sent, with a cursor and a note in the same words, recorded as `Trimmed`. The call that goes on has
5 s of its own — the note says so — and is refused in those words when it cannot get past the
place its cursor names: a call that did not move hands back no cursor, so no place is handed out
twice. The patterns that run are the AI's own: the profile's services are joined to the filter as
equalities — should they ever hold a pattern, the refusal and the note would say so in general
words rather than name one the profile is not shown. A call whose time budget runs out while its
patterns match ends as any other out of time does (`Timed out`): a trace whose read the budget cut
is not sent.

**A profile limited to services is shown and counted by its own spans alone.** The scope is
part of the question, not a cut of the answer: a trace is found by a span of a service the profile
sees, its row in `traces_search` is made of the spans that matched there — the start, the service,
the name and the duration are the root's when the root is one of them, else the earliest one's — and
its tree in `traces_get` holds only those
services' spans, with the trace's start, duration, span count and errors counted from them. A trace
none of whose spans the profile sees does not exist for it. `traces_overview` shows a call between
two services only when the profile sees both, and the number of traces in the window only to a
profile that sees every service.

```
2 traces · 2026-12-07 09:00:00 … 2026-12-07 10:00:00 UTC · newest first

ref                               start (UTC)              duration  service   name       status  spans  services
4bf92f3577b34da6a3ce929d0e0e4736  2026-12-07 09:58:12.031  812 ms    checkout  POST /pay  ERROR   3      checkout, payments
7a9c31f0d2e84b6c9f15a0b3c4d5e6f7  2026-12-07 09:41:03.517  95 ms     checkout  POST /pay  ok      1      checkout
(ref is the trace id for traces_get. Each trace is one row, made of all its spans in the window that the filter matches: spans counts them, services names their services, and start, duration, service and name are the root span's, or the earliest one's when the root does not match. Rows go newest first by that earliest span.)

end of results
```

```
trace 4bf92f3577b34da6a3ce929d0e0e4736 · 2026-12-07 09:58:12.031 UTC · 812 ms · 3 spans (2 with an error) · services: checkout, payments

[a3ce929d0e0e4736] checkout server +0 ns 812 ms ERROR: POST /pay
    http.route = /pay
    user.id = h:91c0e2aa5d17
  [00f067aa0ba902b7] payments client +12 ms 790 ms ERROR: charge
      payment.card = h:f20d54d5fa6b
    [b7ad6b7169203331] payments internal +15 ms 2 ms ok: SELECT cards

logs of this trace: logs_search with filter @tr = '4bf92f3577b34da6a3ce929d0e0e4736'
```

- **`traces_search` pages backwards** from the newest trace, as the Traces page does, and sends
  each trace once, as one row. A page of the scan only says which traces have a matching span in
  the part of the window it read; each of them is then read whole, by id, and its row is made of
  all its spans in the window that the filter matches — the same row whichever page meets the
  trace, however far apart in time those spans lie. A trace stands in the window at its earliest
  matching span: rows go newest first by it, and a trace a page meets that stands lower than that
  page reached waits for the page that reaches it. The cursor is where the last answer stopped:
  the instant the search reached — where the last row it sent stands or, when a page was done,
  where that page stopped — and the last trace it sent at that instant: the traces of one instant
  go out by trace id. It also holds the window the search reads: a call that goes on from it reads
  that window at an end it does not name, and resolves an end it names — a relative time, and the
  default window too — against the instant the search's first call was made — so the call the
  `more:` line asks for, with the same arguments and the cursor, reads the same window, as does one
  that leaves `from` and `to` out, and a trace that falls off the bottom of the last hour between
  two calls still comes.
  Either window is held to the widest the profile may ask for. A call that passes a cursor with a
  window of its own goes on over that one and says so: one that only ends earlier — `to` alone, as
  the note of a stop advises — loses nothing and repeats nothing; any other may leave a trace out
  where the two windows differ, or send one again. And it holds a print of the filter and the
  service the search was made with, the service as written, in its own case: a call that passes
  the cursor with another filter or service is refused, since the traces above the cursor would be
  other ones, none of them read — the same filter spelled with other spaces, or the same service in
  another case, too, though it would find the same traces: a refusal costs a call, while another
  search taken for this one would lose traces. Within one window no trace is sent twice, and none is
  left out without a word, but for four cases: a read by id that leaves out spans of a trace in a
  way the search cannot see (see the next point); a span written while the search goes on that
  moves a trace already sent under the cursor — it comes again in a later call (below); retention
  that takes the lowest match of a trace waiting for the page that reaches it before that page
  comes — the trace then stands higher, where the search has passed, and no page meets it again —;
  and a profile whose services change between two calls — the print is of the filter and the
  service, not of the profile's services, so a call that goes on reads the traces of the services
  the profile sees then: a trace of a service added since may be left out above the cursor, and
  one sent before may come again; and a trace stands at its lowest match of the services the
  profile sees, so one whose lowest match was of a service taken away since stands higher, and may
  be left out above the cursor too — with a match of A at 09:00 and one of B at 01:00 it stands at
  01:00, under a cursor at 05:00, and with B taken away at 09:00, above it. A window, or a cursor,
  that reaches past 2262-04-11 or before 1677-09-21 is refused: a span's time is a count of
  nanoseconds since 1970, and no other instant can be told. A page is asked up to the millisecond
  above the cursor, over the window under it. The store's scan reads that window from its top
  down, newest first — the recent spans in memory and the stored files in one walk, a file opened
  when the walk reaches its newest span —, and hands over only the spans the filter selects: ten
  for each trace the page keeps (50 to 200 traces at first, by `limit`), and as many again of the
  instant it stops at. Its budget is some 100 000 spans the filter is asked about: the spans of
  the services the search can select — the profile's, or fewer when the call or the filter names a
  service —, whether they match or not, save those the filter turns away by status, HTTP status
  code or duration, or as a child where it asks for roots, which it steps over without asking. Once
  the budget is spent, the page reads the rest of the instant it was spent in, and stops at the top
  of the next part of the store it would read. Where a page stops is its floor, and the next page
  goes on from there.
  A page that cannot move past an instant is asked again by what held it: after its limit — more
  matching traces start there, with the rest of its millisecond, than the page keeps, or more
  matching spans than it hands over — four times larger, up to 1 000 traces and 10 000 spans, as
  many as the Traces page's own query reads; after a stored file the store could not read just
  then — one a merge was handing over, a mount that blinked — once more, as it was, since the next
  read usually opens it; after its budget, not at all: a larger page has the same budget. What
  still holds it stops the search there: more matching traces, or spans, within a millisecond than
  the largest page keeps; a budget spent before the page got under the instant; a stored file that
  still does not read. One instant is not a stop: at it start more matching spans than the largest
  page takes with its ties, about 20 000, so no page reads it whole. The search sends the traces of
  it that the largest page met, each read whole, says that traces with a matching span there may be
  missing, and goes on under it, the rest of its millisecond included: no later page of the search
  is asked above that instant — a call that goes on from a cursor at it sends the traces of it the
  largest page meets that an earlier answer did not —. An answer names every such instant its rows
  reach, and every later answer of the search says again that traces of such an instant may be
  missing. A narrower filter reads that instant whole: no window holds less than a millisecond. A
  stored file the store cannot read at all — gone from its disk, not loaded at start, or settled as
  damaged — holds no page: the pages read on under it, and say that a part of the window could not
  be read. A stop's answer says where and why, and what passes it. A window that ends at least a
  millisecond before that instant passes a crowd and a spent budget, since no page of it is asked
  above its end; a filter narrowed by service, status or duration may pass a spent budget too, and
  one that fewer traces match there a crowd. No window passes a stored file that did not read just
  then: a page meets it in every window that reaches into its time, and stops at the file's newest
  span or at its own top, the lower — the first page of a narrower window stops at that window's
  end —; a later call passes it once it reads. A stop's answer ends without `end of results`, and
  an answer without a row says that no trace matches in the part of the window that was read, not
  in the window. An answer that sent rows before the stop hands on its cursor, and the call after it
  says the stop again without sending them twice. What a stop costs: a call asks a page again as
  it was at most once after each page that moves, and grows its page at most three times — a stop
  at a crowded millisecond costs it up to four pages that settle nothing, the largest of them
  1 000 traces and 10 000 matching spans, and as many again of the instant —, and the call's time
  budget and its 5 s of matches bound them all. The page's size is not in the cursor: each call
  that goes on and meets the same crowd pays it again. A trace a page meets above where the call
  has reached, but under the cursor the call began from, arrived after the page that reached its
  place was read — a span written between two pages —: it is passed over, and said to be, by that
  answer and by every one after it, as a part of the window the store could not read is, each on
  its own line, so an answer never says `end of results` over a window it did not read without a
  word. One a page meets at or above the cursor the call began from is taken as sent by an earlier
  call. An answer cut by the size budget goes on after the last row it sent; one cut by the time
  budget sends no part of a trace whose read it cut, and the next call sends it whole. A span
  written while a search goes on that starts earlier than where its trace stood moves the trace
  down; moved below the cursor, the trace comes again in a later call, with that span in it.
- **A row costs a read of the whole trace.** Each trace a page meets is read by id, one after
  another — on each page of the call that meets it until it is sent, since a span written between
  two pages can move it: every span of it, of every service, however many. Not read: a trace a page
  met no higher than where it stopped, which the next page reads, and the traces the calls before
  sent, as far as the page tells without a read — those it gives first, at or above the cursor, up
  to the last one of a single span: a trace of more spans shows no more than that it starts no
  higher than its row. A call sends none of the traces that start at one instant before it has read
  each of them it has not sent, and its first page is asked from the top of the cursor's
  millisecond — once the search went on under a cut instant, from the cursor itself —: N traces
  of one span that start at one instant, read with `limit` L, cost about N²/2L
  reads by id over the N/L calls they take — 1 000 of them with the default 20, 25 500 reads: 1 000
  in the first call and 20 fewer in each after it. Traces of more spans than one within the cursor's
  millisecond are read again by every call that goes on from it: 900 of ten spans each, 40 600 reads
  over 45 calls: 1 000 in the first and 900 in each after it. On a developer machine 1 000 such
  reads from a stored file took 0.1–0.6 s for traces of one span and 0.7–1.7 s for ten — a small
  part of the default 60 s budget. `traces_get` reads at most 10 000 spans of one trace; this read
  has no such limit yet, and the store gathers the spans before it hands over the first. So a trace
  of very many spans can take much of a call's time budget: a call whose time ran out in such a read
  before it moved at all — no row sent, no page done — names the trace, and `traces_get` reads it
  alone, with a call's whole budget; a call that moved hands on its cursor. A stored file the read
  cannot open leaves its spans out without a word from the store, and so does a store that changed
  between the scan and the read — a merge, or retention. A read is held to what the page met of
  the trace: the span the page's row is of, as many matches where the page's lay — from that span's
  start to the page's top, or anywhere in the band the page read when the row is of the trace's
  root, for the scan also hands over spans from under where it stopped —, and none placing the
  trace above where the page met it. A read short of any of them is known to be short. Such a trace
  stands no higher than where the page met it — the lowest start of the page's rows up to its own.
  A trace a page met and did not send — read and placed under where the page stopped, read short,
  or met at or under where the page stopped and so not read — is read again by a later page of the
  call that meets it lower, and that read is held to what every earlier page whose rows the call
  went through met of the trace as well: a span such a page met may lie above what the later one
  reads, and the row is said to be short unless the read returns it. A page that could not move
  past the cursor is asked again (below) before its rows are gone through, and holds no read to
  what it met. What a page met of a trace it did not read counts the
  matches its scan gave, and the scan need not give every match under where it stopped: a read
  that is whole never falls short of it. Placed under the cursor, a trace read short is sent, and
  the answer names it as read short: its row may hold fewer spans and services than the trace has,
  stand out
  of order, and be one an earlier call sent higher, and once the file reads it may come again,
  lower. Placed at or above the cursor — the page of a call that goes on met it among other rows
  than the call before did — whether an earlier call sent it is not known, and it is not sent: at a
  cursor that does not move up it would come in every call. The answer names it instead, as one
  that may not be in the search's results. A trace whose read returned none of its matches in the
  window it names as not in them when the page met it under the cursor, and as one that may not be
  in them when at or above it — the first five trace ids of each, and how many more, each the
  profile's to read with `traces_get`, which may read it whole once the file reads. The trace
  the cursor itself names, the last row an earlier answer sent, is not named: it was sent. Every
  later answer of the search says that an earlier one named traces that may be missing from its
  results. Not known to be short: a read that leaves out only spans no page met — the row is made
  of the rest without a word, and the trace may stand higher than it should, at or above the
  cursor, taken as sent —; for a row of the trace's root, one that leaves out a span the page met
  other than the root while the trace holds as many matches in the band that the page did not
  meet; one that leaves out a span the page met, other than the one its row is of, while matches
  of the trace written since the scan, where the page's lay, make up for it, none placing the trace
  above where the page met it; and one whose loss only a page of an earlier call met. The store
  does not yet say whether a read was whole.
- **`traces_overview`** counts, by service, the spans that started in the window, as the Traces
  page's statistics do (`spanRead` of `GET /api/traces/stats`, see [API.md](API.md#traces)): each by
  its own start, wherever it is stored. The answer says what its counts by service vouch for: that
  they are exact — each span counted started in the window, and the whole window was read —, or
  that a part of the window could not be read (a stored file lost or unreadable, or the store not
  yet done loading its disk after a start), the spans there missing from the counts, not
  estimated. An overview whose time ran out before the store had read the window counts nothing,
  and says that the spans were not counted — not that there were none. The calls between services
  are the window's too — those whose called span started in it —, and the number of traces counts
  the traces that start in the window.
- **`traces_get`** writes every span on a line — its id, service, kind, offset from the trace's
  start, duration, status and name — indented by depth, and then attributes: with `auto` (the
  default) the root's and the failed spans' first, then the others' while the budget lasts; with
  `all` every span's in order; with `none` no span's. A tree cut by the budget says how many spans
  it left out and how many of those failed; `span` shows any one of them with all of its
  attributes. It reads up to 10 000 spans of one trace. A call whose time ran out before it read
  the trace, or the span asked for, says so (`Timed out`), and not that there is no such trace;
  so does one that found no span of it while the store was not whole — still reading its disk, or
  unable to read a part of it, as the read began or by its end (`tracesAvailability` `"loading"`
  or `"degraded"` in `GET /api/diagnostics`) —: it says the trace was not in what the store read
  (`unavailable`). So does a call for a span that is not among the spans it read, when the store
  was not whole (`unavailable`, though the trace has more than 10 000 too) or the trace has more
  than 10 000 (`limit`: no answer reads more). A store that has settled a stored file as one no
  retry reads — damaged, gone, or of a newer format — is `"available"` again, and the file's spans
  are not in what it reads: a trace, or a span, not found then is said to be not among those the
  profile sees in what the store can read — it may also have passed its retention, or lie in such
  a file, which the server's log names.
- **`traces_fields`** reads up to the 1 000 most recent spans of the window the profile sees and
  lists the 60 most frequent attributes. Out of time, it lists what the spans read until then hold,
  says so, and is recorded as `Timed out`.

**A trace call takes no search slot.** The Traces page takes none of the log store's slots, and
neither does a trace tool: it holds one of the AI places and runs under the search time budget, as
every AI call does. A trace store that has shut down is said to be shut down (`RefusalKind`
`unavailable`, the kind a `traces_get` call that did not find what it asked for while the store
was not whole is recorded as too — above), not answered as empty; one still reading its disk
after a start says that older spans may be missing, and one that could not read a part of what it
holds says that spans may be missing. A call reads the store's state as it begins and as it ends, and says it when either was
not whole: a search begun while the store was still reading says so though the reading ended
under it, and its answer without a row says that no trace matches in the part of the window that
was read.

**A search reads spans the profile does not see; its rows never show them.** The trace engine's
scan reads the services a search can select — of a profile of one service, or a call that names
one, that service; of a profile of several, those; of a profile of all, every service — and only
their spans count to a page's budget. But every trace a page meets is then read whole, by id — the
spans of all its services — to make its row of the spans the profile sees. So the time a search
takes depends on spans of services the profile does not see, for a profile of one service too, and
so may the instant a stop or a cursor names: a page whose budget runs out stops at the top of the
next part of the store it would read, and a stored file, or a block of recent spans in memory,
holds the spans of every service written with it, so that instant can be the start of a span of
any of them. A file that could not be read just then holds a page at its newest span, whatever its
service. Such an instant is never a value of the span, and the rows an answer shows never show
one. A filter that asks for a service the profile does not see (`{ service = "other" }`) selects
nothing, and is answered so at once, as for a service that does not exist.

With tracing switched off on the server (`Ameto:Tracing:Enabled: false`) no trace tool is offered
to any profile, whatever its list says; `GET /api/mcp` marks them `available: false`. Nor is an alert tool:
the alerts need the traces and the metrics, and are off where either is.

## Published tools

A published tool is a saved query the assistant calls by name. An admin writes the filter and
names its parameters; the assistant supplies values for them and nothing else. Define one under
**Settings → AI / MCP → Tools**, or with `POST /api/mcp/tools`.

Nothing is compiled or registered per tool. A definition is a row in the database, and a
profile's tool list is built from the rows it was granted each time a client asks for it — so a
tool exists from the moment it is saved.

```json
{
  "name": "payment_declines",
  "description": "Declined payments of one merchant in a time window. Use it when asked why payments of a merchant fail.",
  "parameters": [
    { "name": "merchantId", "type": "string", "required": true, "description": "Merchant id from the back office" },
    { "name": "reason", "type": "enum", "values": ["insufficient_funds", "do_not_honor", "expired_card"] }
  ],
  "filter": "@service = 'payments-api' and MerchantId = {merchantId} and Reason = {reason}",
  "fields": ["PaymentId", "CardNumber", "Reason", "Amount", "Elapsed"],
  "defaultWindowMinutes": 60,
  "maxEvents": 200,
  "order": "newest",
  "published": true,
  "profiles": ["<profile id>"]
}
```

| Field | |
|-------|---|
| `name` | 3–64 characters: lowercase letters, digits, underscores. Unique, and not a built-in tool's name — but for a tool saved before a built-in tool was given its name, which keeps it ([Upgrading](#upgrading-and-rolling-back)). |
| `description` | What the tool answers, written for the assistant: it chooses a tool by this text. |
| `parameters` | Up to 16. A type is `string`, `number`, `boolean` or `enum` (with `values`). An optional parameter may have a `default`. |
| `filter` | A [filter expression](FILTER_EXPRESSIONS.md) with `{name}` where a parameter's value goes. At most 2 000 characters. |
| `fields` | The properties an answer carries. Empty: all of them. |
| `defaultWindowMinutes`, `maxEvents`, `order` | The window a call gets when it names none; the most events of one answer (the profile's own limit still applies); `newest` or `oldest` first. |
| `published` | `false` keeps a draft: saved and editable, offered to nobody. |
| `profiles` | The ids of the profiles that may call it. The same grant can be set from the profile's side, as its `publishedTools`. |

Every published tool also takes `from`, `to` and `cursor`, as `logs_search` does — its cursor
holds the window and the search the same way, the filter with the call's values in it: a call that
goes on with other values is refused, and so is a cursor handed on before the tool was saved
with another filter or order — and answers in the same form.

**A parameter is a value, whatever it contains.** The server puts it into the filter as a literal
— quoted and escaped for a string, checked for a number, matched against the list for an enum —
so a value cannot add a condition, close a parenthesis or name another field.
`x' or @l = 'Error` is searched for as that text. This is checked on every call, not only relied
on: the filter with the arguments in it has to have the shape of the definition with plain values
in their place — the same conditions, on the same fields, joined the same way — or the call is
not run.

**Placeholders are read outside quotes only.** A message template is full of braces, and
`@mt = 'Payment {PaymentId} declined'` is an ordinary filter: a brace inside quotes is text. So a
parameter stands where a whole value stands — `MerchantId = {merchantId}`,
`startsWith(Path, {prefix})` — never inside one.

**An optional parameter that is not given takes its clause with it.** The filter above, called
without `reason`, runs as `@service = 'payments-api' and MerchantId = …`. That works per top-level
`and` clause, so a filter with an `or` at its top level cannot have an optional parameter without
a default: put the alternatives in parentheses. The clause goes whole — `(Owner = {owner} or
@l = 'Error')` without `owner` is no condition at all, not "errors only" — so a filter has to keep
one condition that is always there. A definition whose every clause is optional is refused, and a
call that would leave a tool with no condition is refused too.

**The rules for hidden values hold.** A tool's filter is checked like any filter the assistant
could write — it may not read a hidden field with anything but `=`, `!=`, `in` or `has()`, and a
definition that does is refused when it is saved. Answers are masked as every answer is, and a
token is a valid argument where the tool compares it with a field a token may meet (see
[Tokens](#tokens)): `payments_by_card(card: "h:92f7e6d86459")` finds that card's payments.

**When a client sees a new tool.** A client on protocol revision `2026-07-28` is told with every
list that the list is good for 60 seconds. A client that holds a session is sent
`notifications/tools/list_changed` as soon as a tool or a profile changes, or a built-in tool is
switched off or on for the server.

`POST /api/mcp/tools/test` runs a definition — saved or not — as a chosen profile would get it,
and returns the answer with the filter the arguments made of the template and the definition the
assistant would be shown. It is the admin's call: not counted against the profile and not written
to the record of calls.

## Hidden values

A value is hidden when the answer is written. Nothing is changed in the store, so a rule added
today applies to events stored last year, and removing a rule shows them again.

### Field rules

A rule names a property and what happens to its value.

| Action | Effect |
|--------|--------|
| `hash` | The value is replaced by its token. |
| `remove` | The property is left out of the answer. |
| `keepLast4` | `****` and the last four characters of the value as it is written, if it is eight characters or longer; a shorter one — a `true`, a `false`, a six-digit code — is `****` alone. Of a list: of each of its elements. |
| `keep` | The value at the rule's own path goes out as stored; the detectors leave it alone. What is spelled under that path is let through Strict mode and still goes past the detectors. The allow-list of Strict mode. |

- The field is a property path as a filter spells it — `Customer.Iin` — with `*` for any run of
  characters, compared without regard to case.
- A pattern without a dot is also tried against the last segment of a path: `CardNumber` hides
  `CardNumber` and `Payment.CardNumber`. A pattern with a dot matches whole paths only.
- A rule on a property that holds an object hides the whole value under one token, and
  everything under it: with a rule on `Buyer`, a filter or a `group by` on `Buyer.Name` is one on
  a hidden field. So does a `hash` on a list; what a `keepLast4` does to a list is said below.
- "Under it" is by the dots of the path as it is spelled, whether a dot stands between an object
  and its property or inside one name. An OTLP attribute is one property with dots in its name —
  `client.address`, `user.id` — and a filter spells it as it spells a property of an object, so a
  rule reads both the same way: a rule on `client` covers the object `client` and the attributes
  `client.address` and `client.id` alike. Every name keeps its place in a path, an empty one
  too: the property `Pin` of a property with no name is `.Pin`, to a rule and to a filter.
- `keepLast4` and `keep` are about the value at their own path. Under a `keepLast4` everything is
  hidden whole — there are no last four characters of an object, and an object at the path itself
  is one token for the same reason.
- The elements of a list are named by the list's path — `SavedCards[0]` is `SavedCards` to a rule
  — so a `keepLast4` on a list cuts each of its elements, and a list inside it likewise:
  `["****1111","****0004"]`. A search and a table of the elements (`group by SavedCards[0]`) show
  the same four characters of each. A `hash` on a list is still one token for the whole list.
- Under a `keep` everything is let through Strict mode, and nothing is vouched for: the detectors
  look through it as they do through a property no rule names. A `keep` on `card`, meant for the
  property that holds a card's brand, does not send `payment.card.number` as stored. A pattern
  without a dot is tried against the last segment at every level, so `card` is above that
  attribute as much as `payment` is — and in Strict mode it lets `payment.card.holder` through
  as well, a name no detector knows. To send what is under a path as stored, name it:
  `payment.card.number`, or `payment.*` for everything under `payment`. Of two `keep`s the one
  on the path itself decides.
- The elements of a list are named by the list's own path: `Items.Sku` is the `Sku` of every
  item, whichever way a filter spells the position — `Items[0].Sku`, `Items.0.Sku`,
  `Items[' 0'].Sku` — and `Items[%].Sku`, any item, is judged as a position is: a rule that hides
  `Items.Sku` judges all four alike, and refuses `Items[%].Sku` wherever it refuses `Items[0].Sku`.
  What counts as a position is asked of the query engine itself, so the rules and the engine
  cannot read one spelling two ways.
- A rule may be limited to some services. An event of another service is then answered as if the
  rule were not there, and so is a value of it in a table, or a table's key. What is *asked* — a
  filter, an order, a sum — is not about one service but about every service its profile reads, so
  there a field counts as hidden when a rule hides it in *any* of them — and a `keep` counts only
  when it holds for all of them. A rule for a service the profile does not read is nothing to that
  profile: not in what it is shown, and not in what it may ask. A `keep`
  on a place *inside* a document shows what a query takes out of there (`fromJson(Body).order`) only
  when it holds for all of those services too: the text of the document, which is what a search
  shows, goes past the detectors all the same. And what a query takes out of a document that is hidden
  whole is judged by the rules for all of those services together.
- When several rules match, the most protective wins: remove, then hash, then keepLast4, then keep.

**A document inside a value is looked into.** A property that holds JSON or XML as text — a request's
body, a reply — goes out with what the rules hide in it hidden in its place, in every answer:
`{"order":{"id":5,"Pin":"h:91c0e2aa5d17"}}`. A place in a document has a path as a property of an
object has: the property, then the names down to the value, an attribute of an XML element by its own
name and a prefix left out — `Body.order.Pin`, `Body.Reply.Holder.Pin`. So a rule on `Pin` hides it at
any depth of any document, a rule on `Body.order` hides all under it, and a rule on `Body` hides the
document whole, as it did. White space between names and tags is not kept in such a document, nor are its
comments. `keepLast4` and `keep` do in a document what they do elsewhere: a text a
`keep` names goes out as stored, a document in it too, while in an object or an element it names the
rules still hide what they are about. A document inside a document is looked into as well, and Strict
mode hides every value that no rule keeps.

A text that begins as a document — with `{`, `[`, `<` or a quote — and does not read as one is sent up to the
first name in it, with a value after it, that a rule hides, and ends there with `…(cut)`: one cut short by
the service that logged it, one written with a mistake, an object as a program prints it
(`{ Id = 5, Pin = 1234 }`), a line that starts with `[Auth]`. A text that begins otherwise is a text, which
the detectors look through and the rules do not: a body with a word in front of it, or one in another
format (a form's `a=1&b=2`, YAML). Hide the property that holds such bodies.

What is nested more than 24 objects or lists deep in a JSON document is shown as `(hidden)` when there are
rules that hide, and so is the rest of a document with so many names, or such long ones, that comparing
them with the rules would keep the answer busy; both are counted as `tooDeep`.

**A span attribute is a property to a rule.** Its key is its path, dots and all, as for an OTLP
attribute of a log event: `http.request.header.authorization`, `user.id`. A key that begins with
`@` is judged as `@@…`, so that no attribute is ever taken for the span's name.

**The span's name** is no attribute. A rule whose field is exactly `@name` — no pattern — hides it:
`hash` shows its token, `remove` shows `(hidden)`, `keepLast4` its last four characters, `keep`
the name as stored past the detectors. Without such a rule a name is shown as stored, but for what
the detectors find in it; Strict mode does not hide it. A rule on `@name` may be limited to
services like any other. In logs `@name` is what it always was there: the path of the property
stored under that name, which CLEF takes as a property like any other. So a rule on `@name` judges
the span's name in the traces it applies to, and that property in the logs ([Signals](#signals)).

#### Signals

A rule applies to the signals it names — `logs`, `traces`, `metrics` — and only there. A rule that
names none gets those of its kind:

| Rule | Signals when it names none |
|------|----------------------------|
| `hash`, `remove`, `keepLast4` | all three: the more a rule hides, the safer — on `@name` too, where it hides the span's name and the log property of that name |
| `keep` | `logs` alone: a `keep` written for a log property must not send a span attribute of the same name as stored, in Strict mode least of all |
| `keep` on `@name` | `traces` alone: a `keep` written for the span's name must not send the log property of that name as stored in Strict mode either |

A rule on `@name` given signals applies to those, as any rule does: for `traces` it judges the
span's name, for `logs` the property of that name — a `hash` for `logs` alone hides the property
and leaves the span's name to the detectors.

So it is with every rule made before rules had signals, by its action alone: on an upgrade a
hiding rule starts to hide in spans too, and a `keep` stays a `keep` for logs. A rule on `@name`
among them was a rule for logs as well — for the property stored under that name — and goes on
doing what it did there: a hiding one hides that property, and in spans the span's name; a `keep`
keeps that property, and is no `keep` for the span's name. A `PUT` that leaves `signals` out keeps
the rule's own while its action stays, so a `keep` for traces saved again stays one and never
becomes a `keep` for logs, and an earlier `keep` on `@name` stays one for the property; with a new
action it is given those of its new kind — all three for one that hides, so a save that leaves a
rule hiding never shows what it hid. A `keep` moved onto `@name` or off it without `signals` is
given those of a `keep` on its new field — `traces` on `@name`, `logs` anywhere else: what it
showed where it was says nothing of what it should show there, and a `keep` for logs moved onto
`@name` would show the log property whole in Strict mode, which nothing says it was written for.
In metrics a rule is about the labels: in `metrics_catalog`, and in the rules and the groups
of the [alert tools](#alert-tools).

A new installation starts with three `remove` rules — `*Password*`, `*Secret*`, `Authorization` —
for every signal, and with the personal-data pack below.

#### Rule packs

Two sets of rules for the attributes OpenTelemetry instrumentation writes, each added with one
button (Settings → AI / MCP → Masking, or `POST /api/mcp/rules/packs/{id}`). Once added they are
ordinary rules, each changed or deleted on its own. A pack adds only the rules that are not there
yet — the same field, the same action, every service and at least the pack's signals — so a
second press adds nothing, and an admin's own rule on a field is kept beside the pack's.

| Pack | Action and signals | Fields |
|------|--------------------|--------|
| `otel-personal-data` — personal data and secrets | `hash`, all signals | query text and its parameters (`db.statement`, `db.query.text`, `db.query.parameter.*`), full URLs and query strings (`url.full`, `http.url`, `url.query`, `http.target`), headers and RPC metadata (`http.request.header.*`, `http.response.header.*`, `rpc.request.metadata.*`), the end user (`enduser.*`, `user.*`, `session.id`), client addresses (`client.address`, `network.peer.address`, `net.peer.ip`, `http.client_ip`), the user agent, a process's command line and owner, `graphql.document`, `geo.*` |
| `otel-shown-in-strict` — shown in Strict mode | `keep`, traces and metrics | what says what a call is: the HTTP method, route, status and URL scheme; the server's address and port and the network protocol; the RPC system, service, method and status; the database system, namespace, name, operation and collection; the messaging system, operation and destination; `error.type`, `peer.service`; the service version and the deployment environment; the host, Kubernetes and cloud names; `code.function`, `code.namespace`, `thread.name` |

A new installation starts with the first; an upgrade adds neither — a server that already has its
rules is not given new ones by an update. `GET /api/mcp/rules/packs` lists each pack with the
fields it would still add.

### Detectors

Detectors find values by their shape in every string no rule has claimed: property values, the
message template (a template built by string interpolation carries its values in its text), and an
exception's message and stack trace.

| Detector | Finds | On by default |
|----------|-------|---------------|
| Card number | 13–19 digits, spaces or dashes allowed, that pass the Luhn check | yes |
| Email address | | yes |
| Phone number | `+` and 10–15 digits with common separators; the national spelling of `+7 7xx` numbers | yes |
| IIN / BIN | 12 digits with the check digit | yes |
| Bearer and JWT tokens | a JWT, or the credential after `Bearer` | yes |
| IBAN | passes the modulo-97 check | no |

A number that is a card number or an IIN is hidden as well, whether it is stored as an integer or
as a floating-point number. So is a property's *name* when it holds a value — a map keyed by email
address or by card number. A detector does not know what a name, an address or an internal
identifier looks like: name those fields in a rule, or use Strict mode.

**Detectors work on answers, not on questions.** They do not make a field a hidden one. A filter
may still order, pattern-match and aggregate a field no rule names, and so learn about a value a
detector would have hidden in the answer. What must not be asked about needs a rule — or Strict
mode, where every field is hidden unless a `keep` names it or a path above it.

### Modes

- **Standard** — hide what the rules name and what the detectors find.
- **Strict** — hide every string and number, except the properties a `keep` rule names, which go
  out as stored, and what is spelled under them, which goes past the detectors. Booleans and
  nulls pass. The message template, exception texts and property names still go through the
  detectors.

A profile has one mode, for every signal. In a span Strict mode hides every attribute value but
those a `keep` for traces names — a `keep` for logs alone opens nothing there, which is why a
`keep` on an attribute that names no signals is one for logs (see [Signals](#signals)); the
`otel-shown-in-strict` pack is what makes Strict mode readable for traces. The span's name, its
service, kind, status and times are not attribute values: Strict mode leaves them as they are,
and only a rule on `@name` for traces hides the name.

### Tokens

A token is `h:` and twelve hex digits: the first six bytes of HMAC-SHA256 over the value, with a
secret the server generates on first start and keeps encrypted in its database. Where so many
of the digits are decimal that they could read as a phone number or an IIN, one is a letter instead.

- **A value hidden the same way has the same token**, in every answer and for every profile. The
  assistant can tell that two events concern the same customer, and can count and group by the
  token.
- **A number and its text are one token.** A value a *detector* found is hashed in a normal form
  — a card number without its spaces, an email address in lower case — so two spellings of it are
  one token. A value a *rule* hides is hashed as it is stored: `4111 1111 1111 1111` under a
  `hash` rule and the same card found by the detector in another property's text are two tokens.
  Where tokens have to match across fields, store the value in one spelling.
- **A token cannot be turned back into its value** without the secret. Rotating the secret
  (Settings → Masking, or `POST /api/mcp/secret/rotate`) changes every token.
- **Without the secret there are no answers.** The secret is encrypted with the server's master key.
  While the server cannot read it — it was started with another master key, or the value is
  damaged — the endpoint answers `503`, switched on or not, and so do the preview and a tool's test
  run in Settings. The old master key brings the same tokens back; rotating the secret opens the
  endpoint with new ones ([CONFIGURATION.md](CONFIGURATION.md#ai-endpoint-ametomcp)).

**Searching by a token.** In `CardNumber = 'h:92f7e6d86459'` the server puts the value in the
token's place, so the search uses the index as any other. It does that in the parsed filter, where
the token is the value of `=`, `!=` or `in`, and nowhere else: a token in a column heading, in a
property name or inside a longer string stays the text it is, and a token under anything but
equality — `Elapsed > 'h:…'`, `startsWith(Path, 'h:…')`, a plain word — is refused, because it
would order or match a visible value against the hidden one. The filter that runs is written out
from the checked tree and read back before it is run; it is never the caller's text with pieces
replaced.

**A token is compared only where its value is hidden wherever it is read.** A token finds the
events that hold its value, and every call after it reads those events again. Compared with a
field that shows its values as stored — `Attempt = 'h:…'` — it would find the value lying in the
open there, and the next `logs_context`, a `sum` with a `count` beside it, or a run of
`Attempt > n` would read it. So a token may stand only against:

- a property hidden whole in every service the profile reads: in each of them a `hash` or a
  `remove` decides it (on the property or on a path above it), or the profile is in Strict mode
  and no rule shows it. A profile of one service is judged by that service's rules; a profile
  that reads every service needs a rule that holds for every service. `logs_fields` marks such a
  property `= only`;
- for a value a detector hides whole wherever an equality can find it — a card number, an IIN,
  an email address — any property no `keep` or `keepLast4` rule names in a service the profile
  reads: the detector hides it there as well, under a `keep` on a path above it too. An
  equality compares texts without regard to case, and a text
  that reads as a number with that number in a numeric field; so not an IBAN or a JWT, which the
  detectors know by the case of their letters, not a phone number (`'+77015550123'` equals
  `77015550123`, and no detector knows a phone number stored as a number), and not an IIN with a
  leading zero (it equals an eleven-digit number). Nor a text a detector hides only a part of:
  under a `hash` rule, `card 4111… failed` found in an open field would be shown with only the
  number gone.

Anything else is refused with a sentence that says so, before anything is read: a property no rule
hides, one a rule hides in only some of the services the profile reads (`= only, no token` in
`logs_fields`), one a `keep` or a `keepLast4` shows in any of them — four characters are half of
a value of eight — and a built-in field (`@service = 'h:…'`, `@x.type = 'h:…'`), which no
hidden value is kept in and every answer shows as it is.

So is the token of a `true` or a `false`, against any property. Strict mode lets booleans pass, so
a property it alone hides shows them as they are, and an equality with the text of one finds them:
the token would be read off the first event it found.

A path is judged in every way the engine can read it. `Items.0.Sku` is the first element of a
list (which the rules name `Items.Sku`) or the property `Sku` of a property named `0`, and
`client.id` an object's property or one name: a token is compared only if the value is hidden in
all of them, and a filter is held to "equality only" if it is hidden in any. (A path with more
than six segments that read as positions is not read out every way: it counts as hidden, and
takes no token.)

The events a token finds are shown as any answer shows them. An open field that happens to hold
the same value is shown as stored, not as the token: shown as the token, it would say which open
value the hidden one is, and the next answer — which shows that field as stored — would say what
it is.

For this the server remembers, in memory only, the values of the tokens it handed out recently —
up to 40 000 of them, none longer than 256 characters. A token it no longer remembers (an old one,
or any after a restart) is refused with a sentence telling the assistant to run the search again.

**In a span** a token stands, in quotes, as the value of `=` or `!=` —
`{ .user.id = "h:91c0e2aa5d17" }` — by the same rule: with an attribute `traces_fields` marks
`= only`, or with the unmarked attribute a detector found a card number, an IIN or an email
address in; `name` is judged as an attribute is, by the rules on `@name` for traces. Never with
`service`, which every answer shows as it is. The server puts the value in the token's
place in the parsed filter, and the trace engine compares a stored number with a text by the
number's own text — so a number in a span is hashed in that text: a whole number by its digits,
a fraction in its shortest exact form (`2.5`; a single-precision `0.1` is `0.10000000149011612`),
a large or a signed zero as the engine writes it (`1E+20`, `-0`). Its token then finds it in the
hot tier and on disk alike, and finds no neighbour — `4111111111111112` is not found by the token
of `4111111111111111`. The same number stored as a whole `double` in a span and as an integer in
a log event is one token below 2^53; a `1E+15` or a `-0` in a span is not the token of
`1000000000000000` or `0` in a log event. An unsigned integer above 2^63 is a value the engine
reads no number from: its token finds nothing.

### What a filter may ask about a hidden field

A filter is a question, and `CardNumber like '4400%'` tells, by whether anything comes back, that
a card number starts with 4400. So a hidden field may be tested with `=`, `!=`, `in` and `has()`
only — against a token, or against a value the person already has. Anything else (`like`,
`contains`, `startsWith`, `<`, `length()`, `regexMatch()`, a comparison with another field) is
refused, and so is an aggregate other than a count: `min(CardNumber)` is a card number. So is an
`order by` on it in a query, and a subquery that compares it with a field hidden in another way: which
rows come back would say what the hidden value is. The rows of a table grouped by it that are equal in
what the table is ordered by come with the newest event first, not in the order of the values. So do the
rows of a table grouped by the message template or by an exception's texts.

A field is hidden by every road to it: under a rule on its parent or on the first part of its
name, under a name that is empty, in any service the profile reads, through a list position
however it is spelled. And nothing
reads a hidden value through its parent — the functions that could (`toJson()`, `elementAt()`,
`keys()`, `values()`) are not among those a filter here is built from.

**A place inside a document** is a field like any other, by its path: with a rule on `Pin`,
`fromJson(Body).order.Pin` and `fromXml(Body, '//Pin')` take `=`, `!=`, `in` and `has()`, and a value
the person already has. A token does not stand there: the document is a text, and a search for the
value would find it in the open wherever the rules do not reach.

**A TraceQL filter** is held to the same: a hidden attribute takes `=` and `!=` — and `= nil` /
`!= nil`, which ask only whether it is there — and so does `name` when a rule on `@name` for
traces hides it. `.http.status_code` and `.http.response.status_code` are read by the engine from
one column
the span's status code was copied to from whichever of the two the span carried, so a comparison
of order with either is refused when a rule hides either. `duration`, `status`, `kind` and
`service` are built-in parts of a span that no rule hides. A regular expression (`=~`, `!~`) is
judged as a comparison of order is — over a hidden value it would find it a few questions at a
time —: refused on an attribute a rule hides in a service the profile reads, and on `name` under
a rule on `@name`; on a value no rule hides it is allowed, as an order is, and as `like` is in a
log filter. A token never stands in a pattern: the engine would match the token's own text, never
the value it stands for. `.http.status_code =~ …` reads the attribute of that name as it was sent,
not the column, and is judged as that attribute. `nestedSetParent` is refused to a profile limited
to services: a span whose parent is of a service the profile does not see is no root, and the test
would tell of that caller, which `traces_get` and `traces_overview` keep from it. The filter is
judged as a tree, after it is parsed; a kind of condition the guard has not been taught is refused,
not passed through. The profile's services are then joined to the tree with `&&`, so the engine is
asked only about the spans the profile sees.

### Aggregates

- **A hidden field can be counted and grouped by, nothing else.** `count(CardNumber)` and
  `group by CardNumber` work; the group keys come back as tokens.
- **`sum`, `min`, `max` and `avg` are made of measurements.** Two kinds of stored value take
  no part in them, in a field no rule names:
  - *a text that reads as a number* — more often than not an identifier: a phone number, an IIN
    with its leading zeros. It would come back as a measurement, its spelling gone and with it
    everything a detector knows it by;
  - *a number a search would hide* — a card number or an IIN by its digits. Hiding the result is
    not enough for these: the sum of two IINs is no IIN, and three sums of pairs are three
    equations in three unknowns.

  The answer says how many values were left out, so a sum that lacks some of its values does not
  pass for a whole one. `count` counts every value, whatever it is. A field a `keep` rule names
  for every service the profile reads is taken whole, as it is shown whole; one that is only
  under a `keep` is not.
- **A table's key shows what a search shows of the value, and no more**: by the rules for the
  service of its events. Under `keepLast4` it is the last four characters. A group is of events that
  show the key alike, so under a rule for some of the services one value may be two rows: that of the
  services the rule is about, and that of the others. Two rows may have keys that look the same: a
  hidden key is a row for each set of services with the same rules about it.
- **The number an aggregate comes to goes past the detectors** as well, as a number does in a
  search, and a whole number too long for the arithmetic to hold exactly is not shown at all: its
  leading digits would be right, and most of an identifier.

### What this does not do

- **Detectors do not restrict questions**, only answers — see [Detectors](#detectors). In
  Standard mode a field no rule names can be ordered and pattern-matched, and a value a detector
  hides in the answer can be learnt that way, a comparison at a time.
- **A property that holds a document is searched and put in order as the text it is.** With a rule on
  `Pin` alone, `Body like '%"Pin":"4%'` is a question about `Body`, which no rule hides, and tells of
  the value in it; so do `order by Body` and `min(Body)`, and an object read whole
  (`fromJson(Body).order`). The attribute of a span that holds a document is no different, in a query
  `from spans`. A rule on `Body` closes this road, and hides the bodies whole; Strict mode closes it too.
- **Equality can be guessed at.** `CardNumber = '4111…'` with a guessed value answers yes or no,
  and `in` asks about several values at once. A field with few possible values — a status, a
  small number, a yes or no — is found out this way whatever hides it. The calls-per-minute limit
  and the record of every call are what stand against it.
- **A query stopped by its memory limit tells of sizes.** How many events it read before that depends on
  the length of the values it gathered, hidden ones too.
- **The text of events is searched as it is — in Strict mode too.** Plain words, `like`,
  `contains`, `regexMatch` and an `order by` work on the message template and on an exception's message and
  stack trace: they are what an investigation reads, and no rule and no mode hides them. A value
  that is *in* such a text — a card number a driver put into its error message, an address a
  service interpolated into its template — is replaced by a token in the answer, and can still be
  searched for piece by piece: `@x.message like '%Card 4%'`, then `'%Card 41%'`. For a template
  the cure is to log values as properties. For an exception's text there is none here; a profile
  that must not have this gets free-form filters switched off and published tools instead.
- **A rule hides a field, not a value.** A value hidden in one field and logged in the open in
  another is in the open there, to any search that reads that field. A token is not compared with
  such a field (see [Tokens](#tokens)), but nothing stops a search that does not go by the token.
  Hide every field the value is logged in: a pattern without a dot covers a name at any depth.
- **The shape of a hidden value can be asked about.** `has(Recipients[2])` says whether a hidden
  list has a third element, `has(Limits['a@example.com'])` whether a hidden map has that key, and
  `Customer = Payer` whether two objects are equal, hidden fields and all. Each is one yes or no,
  of the same kind as a guessed equality. So is what a refusal tells: a token compared with a
  field no rule hides is let through only when its value is a card number, an IIN or an email
  address, so whether a value hidden by a rule has one of those shapes can be told.
- **A saved query shows people the value a token stood for.** That is what it is for: whoever opens it may
  read the field on the Logs page too. It is not shown to an assistant again, but by the rules above. A
  token taken from a span may be saved in a query over events, where a rule hides the field in both: then
  somebody with the Logs scope and without Traces reads a value that came of a span.
- **An alert rule goes on comparing what it was approved with.** A token in it is the value from the moment it
  is saved, on the Alerts page too, and its notifications name the values of its groups as they are stored: they
  go to people. Of a rule an assistant is told only what [Alert tools](#alert-tools) says.
- **Which groups a rule in force tracks can be learnt.** Of more groups with one value than it may track, it takes up those
  first whose keys come first as they are stored, and the assistant sees the tokens of the ones it tracks: one yes or no
  about their order for each rule an admin approves.
- **A rule that names no service counts the assistants' calls with the other events**, as it does for people, and its value
  is shown to a profile of every service. A rule an assistant proposes leaves them out.
- **Built-in fields are never hidden**: the timestamp, level, service, trace and span ids, event
  references. Of a span: its ids, service, kind, status, start and duration — and its name, but
  for a rule on `@name` for traces.
- **A span's duration and status can be asked about freely**, and so can an attribute no rule
  names: in Standard mode `{ .note > "4" }` orders a value the detectors would hide in the answer,
  and `{ .note =~ "4.*" }` matches it, as a filter of logs can.
- **A hidden HTTP status can be guessed at**, as any hidden value can: `= 500`, `= 502` — an
  equality is one yes or no.

## Limits

| Limit | Default | |
|-------|---------|---|
| Response budget | 8 000 tokens | Per answer. |
| Widest time window | 7 days | |
| Events per call | 500 | |
| Calls per key | 60 / min | Every call counts, one that is refused included. |
| AI searches at once | 2 | A third call waits up to 10 s for a place, then is refused. |
| Filter or query | 4 000 characters | Fixed. Parentheses nest at most 32 deep. |
| Arguments of one call | 6 000 characters of JSON | Fixed. |
| Saved queries of a profile | 50 | Fixed. A query has at most 8 000 characters as it stands in an address, where the page sends it and the server takes a line of 8 KB: a space, a quote or a bracket is three there, a Cyrillic letter six. The services of the profile count, and each token as 256. |
| Drafts of a profile that wait for an admin | 20 | Fixed. One approved or rejected makes room. A name has at most 120 characters, the reason 500. |

The filter and the arguments are what the record of calls keeps of a call, whole. A call is refused rather than
run with more than its record holds, so there is no part of a filter past the record's reach.

An AI call that reads logs also takes one of the server's search slots and runs under the search
time budget (`Ameto:Query`), like a search from the Logs page. A trace call takes no slot, as the
Traces page takes none, and runs under the same budget. A call that runs out of time returns what
it found and says it is a part.

A trace search scans the spans of the services the profile and its filter can select, and only
those count to a page's budget of some 100 000 spans asked about. Each trace it meets is then read
whole, every service's spans of it. So the time it takes depends on spans the profile does not
see, whatever its services, and so may the instant a stop or a cursor names: the top of a part of
the store is its newest span, of whatever service. Such an instant is never a value, and never a
row it shows ([Trace tools](#trace-tools)).

A stored trace file that cannot be read at all — lost, not loaded at start, or settled as damaged —
holds no page of a trace search: the pages read on under it and say that a part of the window could
not be read. One the store could not read just then holds a page at its newest span; the page is
asked again once, and while the fault lasts the search stops there and says so, with a later call
to pass it. A search also stops at a millisecond that holds more matching traces or spans than its
largest page keeps (1 000 traces, 10 000 spans), and where a page spends its budget before it gets
under the instant it went on from. An instant at which more matching spans start than the largest
page takes with its ties, about 20 000, is shown as far as that page holds it, and the search goes
on under it, saying that traces with a matching span there may be missing. A stop at a crowded
millisecond costs a call up to four pages that settle nothing, the largest of them 10 000 matching
spans and as many again of its instant, and each call that goes on and meets it pays that again.

A trace search reads each trace it meets by id. A read that leaves out a span the scan met — a
stored file it could not open, or a store that changed between the scan and the read — is said,
but for the few cases [Trace tools](#trace-tools) names: the row is named as read short, or, when
it cannot be sent, the trace is named by id. One that leaves out only spans the scan did not meet
is not, until the store says whether a read was whole.

## The record of calls

Every call is written to the log store as an event of the service `ameto-mcp`, with the template
`AI call {Tool} by {Profile}: {Status}`:

| Property | |
|----------|---|
| `Tool`, `Profile`, `ProfileId` | |
| `ToolId` | Which tool of that name the call was to: `built-in`, a published tool's id — the one the profile was granted under that name, else one it was not, whose call is refused; so that the calls of a published tool saved under a name a later build gave a built-in tool are told apart from the built-in one's —, or `none` for a name no tool had: such a call is not counted for a tool published under that name later. Absent only on a record an earlier build wrote, which is read by its name. |
| `Signal` | `logs`, `traces` or `metrics`: what the tool reads. `alerts` for `alerts_list` and `alerts_history`, which read the rules; `alerts_preview` and `alerts_create` have what their rule is over. A published tool reads logs. A call of `logs_query` is one of `logs`, whatever its query reads: that is in `Filter`. A record written before there were other signals has none, and was a log call. |
| `Status` | `OK`, `Trimmed` (cut to the budget, a table whose scan stopped early, or a trace search its filter's patterns stopped after it had moved), `Refused`, `Timed out`, `Failed` |
| `Events`, `Masked`, `Tokens`, `ElapsedMs` | Events returned — or queries saved or listed, rules listed or saved, entries of a history, values of a preview —, values hidden, estimated size, time taken. |
| `MaskedBy` | Values hidden, by what hid them: `rules` (a field rule) and `strict` (Strict mode) count by field path, `detectors` by detector id — `cardNumber`, `email`, `phone`, `iin`, `secret`, `iban`, plus `unscannable` and `tooDeep` for a text or a value hidden whole because it could not be looked through. `ruleIds` counts the same values as `rules`, by the id of the rule that decided. |
| `Arguments` | As the assistant sent them, whole: a token stays a token. |
| `Filter` | The filter a search asked with. For a published tool, its template with the call's arguments in place — what the arguments alone do not show. As written and whole: a token in it is still a token, and the filter with the value in the token's place is not kept anywhere. Absent when the call had no filter. |
| `Saved` | What the call saved for people: `query “Slow payments”`, `draft “Payments fail”`. Absent on a call that saved nothing. |
| `Refusal` | Why a refused call was refused. |
| `RefusalKind` | The same in one word: `input` (the arguments: a filter that does not parse, an unknown parameter, a bad cursor or time, a cursor handed on by another search), `limit` (calls per minute, AI searches at once, the server's search slots, the 10 000 spans one answer reads of a trace), `masking` (a hidden field asked about in a way that would spell it out, or a token nobody was given), `scope` (a tool, a service, an event, a trace or a span the profile does not reach), `unavailable` (the log store, or for a trace tool the trace store, has shut down — or, for `traces_get`, the trace store was not whole while the call read it, and what it asked for was not in what it read). An alert rule on `@service = 'ameto-mcp' and RefusalKind = 'masking'` watches for an assistant probing hidden values, and `alerts_list` does not show it ([Alert tools](#alert-tools)). |
| `Repeats` | On a call refused because the profile's minute was spent: which such refusal of that minute it is, from `1`. Only the 1st, 2nd, 4th, 8th… are written down, so a client that keeps asking fills no store, and the last record of a minute says about how many calls there were. Absent on every other call. |
| `Client` | The client's name and version, when it gives them, and the protocol revision it spoke: `my-agent 1.4 · MCP 2026-07-28`. |

They are ordinary events: `@service = 'ameto-mcp'` finds them on the Logs page, retention applies,
and an alert rule can watch them. The arguments and the filter are what the person or the
assistant typed, and may contain a value typed in full.

**The name `ameto-mcp` is the server's own.** An event that arrives over ingestion — CLEF or OTLP
— claiming that service is filed under `ingested:ameto-mcp` instead, so an ingest key cannot
write the record of a call that was never made. Nothing is dropped; the name says how it came.

## Upgrading and rolling back

**Upgrading to the build with the alert tools** shows no profile a rule and lets none propose one: the four tools
and `metrics_catalog` are off in the profiles there are and in a new one, until an admin switches them on. A
published tool saved under one of these names keeps it, as below. A build before this one reads no drafts; they
stay in the database, and are on the Alerts page again when this build is back. A rule that was approved is a rule
like any other, for that build too.

**Upgrading to the build where the assistant saves queries** lets no profile save anything: `queries_save` and
`queries_list` are off in the profiles there are and in a new one, until an admin switches them on. A
published tool saved under one of these names keeps it, as below. A build before this one does not know the two
tools, and a profile that has them is saved in its Settings only without them; the queries stay in the
database, and are in the list again when this build is back.

**Upgrading to the build where `logs_query` reads spans** changes something for the profiles that have both
`logs_query` and `traces_search`, and for no other: they may ask `from spans`. Such a query shows spans of the
same services and hides them by the same rules as the trace tools do, but it can show more of a span than
`traces_search` lists: any attribute by its name, and the ids of single spans. That is what `traces_get` and
`traces_fields` show, so it is new to a profile that has neither. To keep a profile from it, switch
`logs_query` or `traces_search` off in it.

**Upgrading to the build with `logs_query`** offers it to no profile there is: a profile keeps its list
of tools, and an admin switches the tool on in it. A new profile starts with it, unless its free-form
filters are off. A published tool saved under that name keeps it, as below. Two things change for the
profiles there are, both towards hiding more: the rules look into JSON and XML a property holds as text
([Field rules](#field-rules)), so a body goes out with tokens where it went out as stored — a `keep` on
the property that holds the bodies, `Body`, sends them whole —; and the rows of `logs_aggregate` grouped by a
property no longer come in the order of its values where their counts are equal: the order of two tokens
told the order of the values behind them.

**Upgrading to the build where a table goes by the service of its events** changes the tables of
profiles that read several services and have a rule limited to some of them. A value such a rule is
about was hidden there in the rows of every service; it is now hidden in those of the services the
rule names and shown in the others', as a search shows it. For a value that is to be hidden
everywhere, leave the rule's services empty.

**Upgrading to the build with trace tools** changes nothing a profile can do by itself. A profile
keeps its list of tools — the log tools — and is offered a trace tool only when an admin switches
it on. The rules keep their fields, services and actions, and are read with the signals of their
action ([Signals](#signals)): a `hash`, `remove` or `keepLast4` hides in spans as well; a `keep`
stays a `keep` for logs, so a profile in Strict mode is not shown a span attribute by a rule written
for a log property. A rule on `@name` goes on doing what it did to the log property of that name —
a hiding one hides it, and now the span's name too; a `keep` keeps it — and still does once saved
here without `signals` while it hides or stays a `keep`, or with the ones `GET` gave it. No rule is
added: the personal-data pack is a new installation's. The server's name for clients is `Ameto`
(it was `Ameto logs`).

A published tool saved under a name the trace tools now have (`traces_overview`, `traces_search`,
`traces_get`, `traces_fields`) keeps it. A profile granted that tool is offered it and not the
built-in tool of the name, so its list holds the name once and a call runs the tool the list
showed; every other profile may be offered the built-in one. `GET /api/mcp/tools` marks such a tool
`sharesBuiltInName`; it is saved again under its name, and no other tool may take a built-in tool's
name. Rename it to let the profiles granted it have the built-in tool as well.

**Rolling back to the build before** keeps every log rule as it was. The rules that apply to logs
— alone or with other signals — are kept where that build reads them, and it reads them as rules
for logs; the rules that do not apply to logs are kept in a table of their own, which it does not
read, so a `keep` written for traces alone never starts to apply to logs. The record of calls is
ordinary events, and trace calls stay in it. Three things to know:

- That build offers a profile only the tools it knows, so a trace tool in a profile's list is
  simply not offered. Saving such a profile in that build's Settings, though, is refused with
  `400 'traces_search' is not a tool.` Give the profile a list without the trace tools —
  `PUT /api/mcp/profiles/{id}` with `tools` — before rolling back, or with that build's API after.
- A rule that build edits — its field, its services or its action — loses the signals it was
  given: when this build is back, it reads the rule as one that names none, with the signals of
  its action. A `keep` edited there is a `keep` for logs alone. A rule that build adds names none
  either.
- The personal-data pack of a new installation is rules like any other: that build reads them as
  rules for logs, where they hide `user.*`, `url.full` and the rest in log events as well.

## Settings API

Under `/api/mcp`, for the `admin` role: reading as well as every change ([ROLES.md](ROLES.md)).

| Endpoint | |
|----------|---|
| `GET /api/mcp` | The section: `path`, `enabled`, `signals` (what this server keeps: `logs`, `traces` unless tracing is switched off, and `metrics`), `limits`, `detectors`, `tools` (the built-in ones, each with its `signal`, the `group` it is listed under — its signal, `queries` or `alerts` —, `writes` — it leaves something behind for people —, `defaultOn` — given to a new profile: the log tools —, `available` — false when the server keeps nothing of the tool's signal, so no profile is offered it — and `enabled`), `secretCreatedAt`, `secretReadable` (false while the server cannot read [the secret of the tokens](#tokens): the endpoint is then closed, whatever `enabled` says). |
| `PUT /api/mcp/settings` | `enabled`, `detectors` (ids), `disabledTools` (names of built-in tools), `responseBudgetTokens`, `maxWindowMinutes`, `maxEvents`, `callsPerMinute`, `maxConcurrent`. A field left out keeps its value. |
| `GET /api/mcp/summary` | The calls of the last `hours` (24 by default) added up: `calls`, `profiles`, `events`, `medianEvents` (of the calls that returned any), `masked` and `maskedBy` (`rules`, `strict`, `detectors`), `statuses`, `signals` (the calls by the signal they read), `refusals` by kind, `unrecorded`, and the hidden values by rule id (`rules`) and by detector id (`detectors`). `calls` and `statuses` count the calls that were written down. Refusals past a profile's minute are counted by what their records say (`Repeats`), not by how many records there are: `refusals.limit` is at least that many, `unrecorded` is how many of them left no record of their own, and `thinned` is true whenever there are any — then every figure they are part of is a floor, `unrecorded` 0 included: a minute whose last record is its 2nd refusal may have had a 3rd. `partial` is true when the window holds more than 50 000 calls or the read ran out of time: the figures are then of the newest calls only. |
| `POST /api/mcp/secret/rotate` | A new token secret → `{ secretCreatedAt }`. It also opens an endpoint that was closed because the secret before it could not be read. |
| `GET /api/mcp/profiles` | Profiles, each with an 8-character preview of its key's hash and the ids of the published tools it is granted (`publishedTools`). |
| `POST /api/mcp/profiles` | Create: `name`, `description`, `toolsMode`, `tools`, `services`, `maskingMode`, `freeFilters`, `maxEvents`, `maxWindowMinutes`, `callsPerMinute`, `publishedTools`. Answers `{ profile, key }` — the only time the key is returned. |
| `PUT /api/mcp/profiles/{id}` | Change the profile's settings. A field left out keeps its value, as for `PUT /api/mcp/settings`: `{ "name": "…" }` renames the profile and changes nothing else. A list that is given is the whole list — `services: []` is every service, and a tool left out of `publishedTools` is withdrawn. `maskingMode` and `toolsMode` are names; a number is refused. |
| `GET /api/mcp/profiles/{id}/tools` | The tools the profile's key is offered, as `tools/list` answers it: `name`, `description`, `builtIn`, `inputSchema`. |
| `POST /api/mcp/profiles/{id}/rotate-key` | A new key; the old one stops working. |
| `DELETE /api/mcp/profiles/{id}` | |
| `GET /api/mcp/rules`, `POST /api/mcp/rules`, `PUT /api/mcp/rules/{id}`, `DELETE /api/mcp/rules/{id}` | Field rules: `field`, `services`, `action` (`hash`, `remove`, `keepLast4` or `keep`, by name), `signals` (`logs`, `traces`, `metrics`), taken as given — on `@name` as on any field. A new rule given without `signals` gets those of its kind ([Signals](#signals)); a `PUT` without them keeps the rule's own while its action stays — but for a `keep` moved onto `@name` or off it, which gets those of a `keep` on its new field — and gives those of the new kind when the action changes. A `400` for a name that is not a signal and for an empty list. |
| `GET /api/mcp/rules/packs` | The [rule packs](#rule-packs): `id`, `name`, `description`, `action`, `signals`, `fields`, and `missing` — the fields whose rule is not there yet, which adding the pack would add. |
| `POST /api/mcp/rules/packs/{id}` | Adds the pack's missing rules as ordinary rules → `{ added }`, the rules it added; none when it is all there. `404` for a pack that does not exist. |
| `GET /api/mcp/tools` | `{ builtIn, published }`: the built-in tools, and the published ones with their definitions and input schemas. A published tool saved under a name a built-in tool has had since is marked `sharesBuiltInName`: the profiles granted it are offered it in place of the built-in one. |
| `POST /api/mcp/tools`, `PUT /api/mcp/tools/{id}`, `DELETE /api/mcp/tools/{id}` | A [published tool](#published-tools). A definition that cannot work is a `400` with `error` and the `field` it is about. |
| `POST /api/mcp/tools/test` | `{ tool, profileId, arguments, id? }` → `{ text, isError, status, filter, events, masked, maskedBy, tokens, elapsedMs, definition }`, `maskedBy` in the three groups of the record of calls. Saves nothing. |
| `GET /api/mcp/tools/usage` | Calls over the last `days` (7 by default), from the record of calls: `builtIn` by the built-in tool's name, `published` by the published tool's id, and `calls` by name alone, as an earlier build counted them — for a name a published tool and a built-in one share, both together. A call to a name no tool had (`ToolId` `none`) is counted in `calls` alone, whatever tool has the name since. A record an earlier build wrote, which has no `ToolId`, counts for the built-in tool of its name if that build had one — a log tool — and else for the published tool that has its name now, one saved under a name a built-in tool took later included, while it keeps that name; when no published tool has the name now — renamed or deleted since —, the record is counted in `calls` alone. `partial` when the read stopped early. |
| `POST /api/mcp/preview` | The most recent event matching `filter` in the last 24 hours that is not a record of the AI's own calls (service `ameto-mcp`) — read page by page down the day until one is found, however many such records are newer — as stored (`stored`) and as an answer would carry it (`sent`) under `mode` (or a profile's), with what was hidden (`masked`: `total`, `rules`, `strict`, `detectors`). `found` says whether there was one, and `partial` — for an event as for a span — is true when the time budget (for a span, also a millisecond that holds more matching spans or traces than the largest page keeps, a page's budget of some 100 000 spans asked about spent before the page got under the instant it went on from, or a stored file that would not read just then) stopped the search or the read before its end, or the filter's pattern ran out of time on an event, so that `found: false` is then no answer that there is no such event or span. Each of `sent.properties` is `{ name, value, stored }`: `stored` is the name the property is stored under, which differs from `name` when the name itself held a value and went out as a token. With a `profileId`, only an event of a service the profile reads, as for a span. Admin only: it returns the stored event. With `signal: "traces"`, a span instead: of `trace` (32 hex digits), the span `span` (16) or else the trace's root; without `trace`, the span `query` (TraceQL) matched in the newest trace it finds in the last 24 hours, read page by page down the day until one is found. With a `profileId`, only a span of a service the profile reads. Answers `{ signal, found, partial, traceId, spanId, service, startTimeUnixNano, durationNanos, kind, status, name, attributes, masked }`: the four after `service` as the traces API gives them, which no rule changes; `name` and each of `attributes` are `{ stored, sent, by }` — an attribute also with its `key` and the `name` it is sent under — `sent` and `name` are null for an attribute an answer leaves out, and `by` says what hid the value: `rule:<id>`, `strict`, `detector:<id>`. `attributesUnreadable` is true when the stored attributes could not be read. A `400` when tracing is switched off, and one with `field` `query` when the query does not parse (`Invalid TraceQL: …`) or could not be run to its end — a regular expression in it ran longer than 250 ms on one value, or the matches of all the pages it read longer than 5 s together (`TraceQL error: …`, in the engine's words, which name the pattern); a `503` when the trace store has shut down. |
| `GET /api/mcp/activity` | The record of calls, newest first: `profile`, `tool`, `status`, `signal` (`logs`, `traces`, `metrics`, or `alerts` for the calls of the [alert tools](#alert-tools), whatever their rule is over), `from`, `to`, `count`, and `afterTs` / `afterId` to continue. Each call carries the properties of [the record](#the-record-of-calls), `repeats`, `signal` and `saved` among them, and which tool of its name it was to: `toolId`, a published tool's id, and `builtIn`, true for a built-in tool — `toolId` null and `builtIn` false on a call to a name no tool had, both null on a record an earlier build wrote. |
