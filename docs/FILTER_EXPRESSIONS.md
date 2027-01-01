# Seq Filter Expression Reference

Ameto implements the [Seq Filter Expression](https://docs.datalust.co/docs/filter-expressions) syntax.

## Free-text search

Anything that isn't a valid expression is treated as **free text**: every
whitespace-separated term must appear (case-insensitive substring) in the rendered
message or a property value.

```
timeout                 # events whose text contains "timeout"
payment failed          # contains BOTH "payment" AND "failed"
```

Free text can't be mixed into an expression, but the expression language covers the
same intent (`ci_contains(@mt, 'timeout')`).

Punctuation is not a term: `GET /api/orders/123`, a pasted stack frame or a Windows
path search for the words in them. Keywords are terms too when nothing around them is
an expression — `could not connect` searches for all three words.

## When a filter is refused

An input that contains no comparison and no `[ … ]` list is free text, whatever else is
in it, so a search can't fail (but for the nesting limit below). Once one of those appears,
the expression must be readable **in full** — the parser used to stop at the first token it
couldn't use and silently run the part before it, so a typo after a valid prefix widened the
results and a half-typed comparison narrowed them to nothing. These are now 400s naming the
position:

```
@l = 'Error' Region = 'eu'   # two clauses with no 'and'
Level =                      # nothing to compare against
@l in [Error, Fatal]         # unquoted items are property names, not values
sum(Elapsed) > 5             # no such function
'a' != 'b'                   # no property to test — this used to match everything
```

Nesting is limited too: groups in parentheses and `not` may be nested 100 levels deep, and a
filter nested deeper is a 400 — words inside 101 parentheses are refused, not searched for. A
long `a and b and c …` is not nesting and does not count (groups that each hold such chains
do add up: the whole may be 256 levels deep once compiled).

## Queries

A query names what to show, and answers with a **table**. It is asked of `GET /api/query`.

```
select @t, @service, Elapsed from events where @l = 'Error' order by Elapsed desc limit 20
select * from events where has(UserId)
from events where has(UserId)                      # the same: 'select *' can be left out
select @l, count(*) from events group by @l        # an aggregation, see below
from spans where @duration > 500                   # the spans of the traces, see below
```

The clauses, in this order: `select <columns>`, `from <source>`, `where <filter>`,
`group by <keys>`, `order by <columns>`, `limit <n>`. Only the first is required, and
`from` alone will do for it.

**`where`.** A filter, as everywhere in Ameto. SQL's `is null` and `is not null` may be written for
`= null` and `!= null`: `where UserId is not null`. In the search box, in an alert rule and in
`GET /api/events/aggregate` they need a sign that an expression is meant — another comparison, or
`from events where` in front: `value is null` alone is three words to search for there, as it was
before a query had this test.

**`from`.** The source is `events`, or `stream`, which is the same; `spans`, the spans of the traces;
or both, `from events, spans`. Without `from` a query reads the events. `metrics` is a known name that
cannot be queried yet, and is refused as such. A filter may start with `from events where …` too, wherever a filter goes; it is the
same filter.

**`select`.** Up to 32 columns: a property (`Elapsed`, `Order.Amount`, `@Properties['1'].ServiceId`), a
built-in field (`@t`, `@l`, `@mt`, `@tr`, `@id`, …), or a value out of a document a property
holds as text:

```
select fromJson(Payload).order.amount as amount,
       fromXml(Body, '/Reply/ErrorCode') as code
from events
where fromXml(Body, '/Reply/ErrorCode') != '00'
```

`as <name>` names a column. An event without the field has `null` there, and so has one whose
document cannot be read. `select *` has `@t`, `@l`, `@service` and `@mt`, then `@x`, `@tr` and `@sp`
where a row has them, and a column for each of the rows' properties, up to 100; `omittedColumns`
counts the rest. There is no arithmetic.

**`order by`.** Up to 4 columns, each with `asc` (the default) or `desc`. Without it the newest event
is first. A number logged as text is ordered as the number it is, so `"9.50"` comes before
`"10.000000"`; numbers come before texts, `@l` is ordered by severity, and rows without a value are
last in either direction.

**`limit`.** 100 rows without one, 10 000 at most. `more` in the answer is true when there were more.

A question that needs more than it may take is answered in part and says so, in `partial` and
`partialReason`: rows of more than 8 MB, more than 2,000,000 events to put in order, or a search
that ran out of time.

### Every event of a trace: `in (select …)`

What one asks for is often on one event and what one wants to see on another: the command has the
`ServiceId`, the request has the `Body`, the reply has the code. A subquery finds the traces:

```
@tr in (select @tr where @Properties['1'].ServiceId = 9)
```

It is a filter, so the Logs page takes it as well, and shows **every** event of those traces. Any
property will do in place of `@tr`, and the two need not be the same:
`RequestId in (select CorrelationId where @l = 'Error')`.

- The subquery is `select <one property> [from events | from spans] where <filter>`, with `not in` as well;
  `from events, spans` reads both. Without `from` it reads what the query around it does, and needs its
  `where`; with one the `where` may be left out: `@tr in (select @tr from spans)`. It reads the same time
  window, so a trace is found when the event it is found by is inside the window. (Text in that very form,
  `x in (select y from events)` with no `where`, was a search for its words before, and in the `where` of a
  query of `GET /api/query` or `logs_query` so was any `x in (select y)`, which is refused there now. To
  search for the words still, put them in quotes.)
- It may hold a subquery of its own. One filter has 8 at most.
- It uses at most 10,000 values, the newest, and the values of all the subqueries of a filter may take
  8 MB. The answer says so when there were more. A `not in` that does not have all of them shows
  nothing, rather than events it should have left out.
- `GET /api/events`, `GET /api/query` and the MCP tool `logs_query` take one. A live tail, an alert rule,
  `GET /api/events/aggregate` and the other MCP tools judge a filter by one event at a time, or run it as it
  is, and refuse it.

### One row for a trace: `first`, `last`, `list`

Grouped by the trace, each column takes its value from whichever event has it:

```
select @tr,
       first(@Properties['1'].Order.Amount)     as amount,
       first(Body where has(Url))               as request,
       first(fromXml(Body, '/Reply/ErrorCode')) as code,
       max(duration)                            as ms
from events
where @tr in (select @tr where @Properties['1'].ServiceId = 9)
group by @tr
limit 100
```

| @tr | amount | request | code | ms |
|-----|--------|---------|------|----|
| `4bf92f35…` | 25.000000 | `<Inquiry Version="2.0">…</Inquiry>` | 00 | 176 |

- `first(P)` and `last(P)` are the earliest and the latest value in the group, by the time of the
  event. An event without `P` is passed over. `list(P)` is all of them, earliest first, up to 100.
- `where` inside an aggregate says which events of the group it looks at. Every aggregate takes one:
  `count(where @l = 'Error')`, `max(Elapsed where Path = '/pay')`.
- An aggregate reads out of a document as a column does: `sum(fromJson(Payload).amount)`. So does a
  key: `group by fromJson(Payload).kind`.
- Rows come newest group first when a `first`, `last` or `list` is among the columns, otherwise
  largest first by the first value column. `order by` takes any column of the table, by its name or
  as it was written: `order by ms desc`, `order by max(duration) desc`.
- `min` and `max` take a text, or a time, where a group has no number, and a number wins over a text.
  (`GET /api/events/aggregate` has numbers only, and `null` there.)
- The groups may take 16 MB in all while they are put together. Beyond that the answer is partial.
- `p50(P)`, `p90(P)`, `p95(P)` and `p99(P)` are percentiles: `p95(Elapsed)` is the number that 95 % of the
  group's numbers do not exceed. Of up to 64 numbers it is exact, and of more it is within 1 % of the exact
  one. It is always one of the numbers that are there.

### Spans: `from spans`

A span of a trace is a row as an event is, and everything above holds for it.

```
select @service, @name, @duration, http.route
from spans
where @status = 'Error' and @duration > 500
order by @duration desc
limit 20

select @service, @name, count(*) as calls, p95(@duration) as p95, count(where @status = 'Error') as errors
from spans
group by @service, @name
order by p95 desc
```

| Field | Description |
|-------|-------------|
| `@name` | What the span did: `GET /orders/{id}`. |
| `@duration` | How long it took, a number of milliseconds with their fraction: `1200.5`. |
| `@status` | `Unset`, `Ok` or `Error`. |
| `@kind` | `Server`, `Client`, `Internal`, `Producer`, `Consumer` or `Unspecified`. |
| `@parent` | The `@sp` of the span it was called from; `null` for the first span of a trace. |
| `@t`, `@tr`, `@sp`, `@service` | As an event has them. `@t` is when the span started. |

- An attribute goes by its own name, as a property does: `http.route`, `db.system`,
  `['messaging.system']`. `Name` and `Duration` without the `@` are attributes too. The words that mean a
  field of an event — `Timestamp`, `TraceId`, `SpanId`, `ServiceName`, `Level`, `Message`, `Id` and the like —
  mean it here as well, so there is no way to an attribute that is called just that.
- A field only the events have (`@l`, `@mt`, `@x`, `@id`) is refused, with the field of a span that says it.
- `select *` has `@t`, `@service`, `@name`, `@duration` and `@status`, then `@kind`, `@tr`, `@sp` and
  `@parent` where a row has them, and the attributes.
- Plain words are looked for in the span's name and in its attributes: `from spans where checkout`.
- The time window is that of the spans' start.
- `@tr = '…'` reads that trace alone. What a span must have to match lets the store pass over those that lack it,
  unread: a value of `@service`, `@name`, `@status` or `@kind`, a range of `@duration`, `@parent = null`, and of an
  attribute its value, a range of numbers, or that there is one (`http.route = '/orders'`, `size > 500`,
  `has(order.id)`). Of conditions joined by `and` one such is enough, joined by `or` each has to be one, and under
  `not` none is.
- A file of the traces that cannot be read is said in `partialReason`, for `@tr = '…'` too: a trace read by its id
  may then have more spans than are shown, or have some where none is.
- The Query page, `GET /api/query` and the MCP tool `logs_query` answer a query of the spans. A live tail, an
  alert rule, `GET /api/events/aggregate` and the other MCP tools do not.

### The events and the spans together: `from events, spans`

Both are rows of one table, one after another by time; it is not a join. A field that a row does not have is
`null` there. So a trace is one row, with what the log says of it and how long it took:

```
select @tr,
       max(@duration)               as ms,
       first(Body where has(Url))   as request,
       count(where @l = 'Error')    as errors
from events, spans
where @tr in (select @tr from spans where @duration > 1000)
group by @tr
```

`count(*)` counts both, `count(@mt)` the events and `count(@name)` the spans. `select *` has `@t` and
`@service`, and of the other fields those that one of the rows has.

A subquery may read the other source, either way, and the Logs page takes such a filter too: the events of
the traces that were slow, or the spans of those that logged an error.

```
@tr in (select @tr from spans where @duration > 1000)
from spans where @tr in (select @tr from events where @l = 'Error')
```

Whoever reads a source needs the right to it, the logs or the traces, in a subquery as well.

## Aggregation

An aggregation of plain properties with plain aggregates is also answered by
`GET /api/events/aggregate`. The search endpoint answers with events and refuses one.

```
select count(*)
select count(*) where @l = 'Error' group by @service
select count(*) as events, avg(Elapsed), max(Elapsed) group by @l limit 20
select count(*) group by @service as service, @l as level
```

Aggregates: `count(*)`, `count(P)` (events that carry `P`), `sum(P)`, `min(P)`, `max(P)`,
`avg(P)`. (The percentiles are a query's, and `GET /api/query` answers them.) Clauses: `where <filter>`, `group by <property>[, …]`, `limit <n>`, and `as <name>`
after any column. Rows come back largest-first by the first value column.

A few things it says out loud rather than guessing:

- A group with no numbers to work on reports **null**, not `0` — an average over nothing is
  not zero.
- An event that does not carry the group key forms its own group with a **null** key; it is
  not dropped and not merged with the empty string.
- If the scan runs out of time, reads more than 2,000,000 events, or finds more than 10,000
  distinct groups, `partial` is true and `partialReason` says which. The numbers are then
  floors, not totals.
- `groupsFound` counts the groups that existed, which can exceed the rows a `limit` returned.

`count`, `min`, `max`, `sum`, `avg`, `p50`, `p90`, `p95`, `p99`, `first`, `last`, `list`, `select`, `from`, `where`, `group`,
`order`, `by`, `asc`, `desc`, `as` and `limit` are recognised by position, not reserved — a property may
still be called `Count` or `Limit`.

## Comparison operators

```
@l = 'Error'
StatusCode != 200
@l <> 'Debug'           # <> is the same operator as !=
Elapsed > 500
Elapsed <= 100
UserId >= 'alice'
```

Properties are compared case-insensitively when both sides are strings.

A single quote inside a value is written either doubled or backslash-escaped:
`Detail = 'can''t connect'` and `Detail = 'can\'t connect'` mean the same thing.

### How a property's value is compared

A property is compared in the terms of the value it holds, whatever the literal looks like:

| The property holds | `=`, `!=`, `<`, … compare it | So |
|--------------------|------------------------------|----|
| an integer | exactly, as an integer — with a number literal, or text that denotes an integer (`'42'`, `'1e3'`, `'42.0'`) | `OrderNo = 1234567890123456789` matches that order and no neighbour; `OrderNo = 1234567890123456800` is another number |
| a floating-point number | as a double: the literal is read as the double nearest it, and equality is exact | `Ratio = 0.3` does not match a stored `0.1 + 0.2` (0.30000000000000004); `Delta = 0` matches `-0.0` |
| text | as text, case-insensitively; a number literal is read as its digits | `Code = 2.5` matches `'2.5'` |
| `true` / `false` | with `true` / `false`, or the text `'true'` / `'false'` in any case | `Enabled = 'TRUE'` matches; `Enabled = 0`, `= 1` or `= 'no'` match no bool, so `!=` holds |

A number that does not compare — text that is not numeric, `NaN` — satisfies neither `=` nor `!=`. A stored NaN is
found by the text that names it, `Ratio = 'NaN'`, and `Ratio != 'NaN'` leaves every other number. `Ratio >= 'NaN'` and
`Ratio <= 'NaN'` are true of a NaN too, and of nothing else.
Two properties compared with each other (`A = B`) compare by the numbers they hold, so `A = B` and
`B = A` agree whatever their types: an integer equals a floating-point value only where that value
is exactly the integer.
The results of functions (`round`, `bucket`, `toNumber`, …) are compared as doubles that are equal
within 1e-15, since their own arithmetic can land a hair off the value meant. `coalesce` and `elementAt` give the event's
own value, and a NaN or an infinity they give is found by its name, as a stored one is: `coalesce(Ratio, 0) = 'NaN'`.
A function that computes from a number — `round`, `bucket`, `toNumber`, `totalMilliseconds`, `toTimeString`,
`toHexString` — matches nothing for a NaN, so neither `= 'NaN'` nor `<> 'NaN'` holds there. `round`, `toNumber` and
`totalMilliseconds` keep an infinity, found by its name; `bucket` matches nothing for one either.

`contains`, `startsWith`, `endsWith`, `like`, `in`, the regex functions and the text functions
read a number as its invariant digits — `12.5`, never `12,5`, and `-` as the minus sign —
whatever the server's locale. `in` compares that text: `Delta in ['-0']` matches a stored `-0.0`
and `Delta in [0]` does not.

The event view shows numbers as a browser reads them, which rounds integers past 2^53:
"filter by this value" on such an integer writes a different number, which matches nothing.

## Logical connectives

```
@l = 'Error' and has(UserId)
@l = 'Error' or @l = 'Fatal'
not has(UserId)
(@l = 'Error' or @l = 'Fatal') and Elapsed > 1000
```

Operator precedence: `not` > `and` > `or`.

## Property paths

Nested properties are addressed with dot notation:

```
Headers.Foo = 'bar'
Request.User.Id = 42
```

When a segment contains characters that are **not** valid in an identifier
(hyphens, dots, spaces, slashes, …) use single-quoted bracket notation:

```
Headers['Api-Request-MerchantId'] = '6456116363'
Headers['X-Forwarded-For'] startsWith '10.'
Request.Cookies['session.id'] != null
```

Bracket and dot segments may be freely mixed:
`Outer['weird-key'].Inner['another-weird'].Value`.

Inside the brackets, escape a literal single quote with `\'`.

### `@Properties`: a property by its name

`@Properties` stands for the event's properties, so a name that cannot stand bare at the start of a
path can still be read as one. A message template with numbered holes, `Order {0} for {1}`, logs
properties called `0` and `1`:

```
@Properties['1'].ServiceId = 9
@Properties[1].ServiceId = 9
@Properties.1.ServiceId = 9
```

The three are one path, and so is the shorter `['1'].ServiceId = 9`. It may stand wherever a property
may: in a filter, in `select`, `group by` and `order by`, in a function and in an alert rule.

- A name that is a letter or `_` and then letters, digits and `_` needs no quotes in these brackets:
  `@Properties[Elapsed]` is `Elapsed`. Nor does a word of the language, which on its own is no
  property: `@Properties[Values] = 5`. Any other goes in quotes, `@Properties['user-id']`,
  `@Properties['2fa']`; without them it is refused.
- A number right after `@Properties` is a name. Further on it is a position in a list, as in any
  path: `@Properties['1'].Items[0]`.
- The event's own fields have plain names as well (`Level`, `Message`, `Id` and the others under
  [Built-in CLEF fields](#built-in-clef-fields)), and a property of such a name cannot be told from the field.
  `@Properties['Message']` is refused for that reason: answered with the field it would be wrong.
- With no name after it `@Properties` is refused as a property; `select *` shows every one. In the
  search box a name with no condition after it is a word to search for, `@Properties.Error` too.
- A version before it finds nothing for such a filter, without an error. To go back to one, write
  the names in the alert rules without `@Properties` first: `['1'].ServiceId`.

### Lists: `[0]` and `[%]`

A position in brackets reads one element of a list: `Items[0].Sku = 'A-1'` tests the first
item. `[%]` stands for any element: `Items[%].Sku = 'A-1'` holds when `Items[N].Sku = 'A-1'`
holds for some position N the list has.

```
Items[%].Sku = 'A-1'
Orders[%].Lines[%].Qty > 10
Items[%].Sku in ['A-1', 'B-2']
startsWith(Items[%].Sku, 'A-')
has(Items[%].Discount)
```

- An element is read as its position reads it. `Items[%].Sku <> 'A-1'` holds when some item has
  another `Sku` or none, as `Items[1].Sku <> 'A-1'` holds for an item without one.
- A negation is about every element. `not (Items[%].Sku = 'A-1')` is "no item has the `Sku`
  `'A-1'`", and so are `Items[%].Sku not in ['A-1']` and `not like`, as `Tags not in ['A-1']` is
  about every tag of a list. They hold where there are no `Items` at all.
- With no element — the list empty, no list there, or no property — nothing holds, `<>` neither.
- Each condition finds its own element: `Items[%].Sku = 'A-1' and Items[%].Qty > 1` holds when one
  item has the `Sku` and another the `Qty`.
- `[%]` is accepted in the property a condition tests: in a comparison with a value, either side
  (`'A-1' = Items[%].Sku`), or with another property on the right (`Items[%].Sku = PrimarySku`), in
  `in` and `not in`, `like` and `not like`, `contains`, `startsWith`, `endsWith` and their `ci_`
  forms, `regexMatch`, `has` and `isDefined`. It is refused where the filter is read, with its
  position: before the first name (`[%].Sku`), in the right-hand property of a comparison of two,
  in the argument of a function that reads the whole value (`length`, `elementAt`, `keys`,
  `toJson`, `coalesce`, `round` and the others) and in the value a function is compared with, in
  a `fromJson()` path, in what a query counts or groups by, and with no condition after it where
  the input is plainly an expression: a comparison with spaces around its sign
  (`Items[%].Sku and A = 1`), an `in [` or a call of a filter function. Anywhere else such input
  is a search for its words, as `Items[%].Sku` and `Items[%].Sku timeout` are, and `Items[0].Sku`
  alone is.
- It is answered from the index as `Items[0].Sku` is: the index files every element under
  `Items.Sku`.
- A name with dots in it, as an OTLP attribute has (`http.request.header.accept`), is found by
  its dotted spelling only without a position. With `[%]` or `[0]`, write the name in brackets:
  `['http.request.header.accept'][%] = 'json'`. Spelled with dots,
  `http.request.header.accept[%]` is read as four names, one inside the other, and finds nothing.
- A filter or an alert rule with `[%]` does not read on a version before it; to go back, take
  the `[%]` out first.

> The segment index files nested properties down to five levels below the first
> segment (`Indexing.MaxPropertyFlattenDepth` in
> [CONFIGURATION.md](CONFIGURATION.md#indexing-options-ametoindexing)), so
> `Request.User.Id = 42` and `contains(Request.Path, '/orders')` are answered from
> it like a top-level property. A deeper path — or, with that option set lower,
> any path deeper than it — is answered by reading the rows instead: the same
> result, more slowly. A `[0]` subscript is not a level. A name with dots in it,
> such as the OTLP attribute `http.request.method`, counts a level per dot when
> written bare (it may also name a nested map of that shape) and is one level in
> brackets: `['http.request.method']`.
> A key that reads as a whole number, as in `Items.0` or `Items['0']` (and `' 0'`, `'+1'` or `'-1'`), reads a
> list as `Items[0]` does, by position, and a map by its key. On such a path `=` and `in` are answered by
> reading the rows rather than from the index, list or map: the same result, more slowly. `contains`,
> `startsWith` and `like` still use the index. For a list, write `Items[0]`.

### Values that do not read as themselves

Some stored values read as something other than themselves:

- A **nil or msgpack-extension element of an array** (a msgpack timestamp, say)
  reads as the string `'<null>'` — which is also how the event view shows it — so
  `Tags[1] = '<null>'` and `contains(Tags, 'null')` find it. A nil or extension
  property that is not in an array reads as `null`.
- A **binary value** reads as the text `'System.Byte[]'` (also how the event view
  shows it) wherever a filter reads a value as text: `contains`, `startsWith`,
  `endsWith`, `like`, `in` and the text functions. `=` does not read it as text:
  `Bin = 'System.Byte[]'` matches nothing.
- A **map key that is not a string** (msgpack allows any; a .NET
  `Dictionary<int, …>` logged through Serilog has integer keys) cannot be named by
  a filter. Its pair is skipped, by free text too, and the rest of the event reads
  as usual.

## Built-in CLEF fields

| Field | Alias | Description |
|-------|-------|-------------|
| `@l` | `Level` | Log level string: `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`. |
| `@mt` | `MessageTemplate` | The raw message template. |
| `@m` | `Message` | Alias of `@mt` (server-side rendered messages are not stored — rendered on the client). |
| `@x` | `Exception` | Top-level exception type name (`null` when no exception). |
| `@x.type` | | Exception type (string). |
| `@x.message` | | Exception message (string). |
| `@x.stack` | | Exception stack trace (string). |
| `@x.inner.type` | | Inner exception type. |
| `@x.inner.message` | | Inner exception message. |
| `@x.exists` | | `true` when the event has an exception, `false` when it has none — `@x.exists = true` selects what `has(@x)` does, `@x.exists = false` what `not has(@x)` does. `@x.exists = true` and `has(@x)` use the index: a segment that holds no exception is skipped unread. `@x.exists = false` and `not has(@x)` scan. |
| `@t` | `Timestamp` | ISO-8601 timestamp string. |
| `@service` | `ServiceName`, `service.name` | The service the event came from (OTLP resource attribute `service.name`, or CLEF `@service` / `service.name`). `=` and `in` use the index; `contains` / `like` on it scan. |

`service.name` and `ServiceName` remain accepted aliases of `@service` — bare (`service.name = 'api'`) or bracketed (`['service.name'] = 'api'`) — and all of them mean the header field, not a property of that name.

## Functions

### `has(Property)` / `isDefined(Property)`

Returns `true` if the property is present and non-null.

```
has(UserId)
isDefined(RequestId)
not has(Exception)
```

### `startsWith(Property, 'prefix')`

Case-sensitive prefix match.

```
startsWith(@mt, 'User')
```

### `ci_startsWith(Property, 'prefix')`

Case-insensitive prefix match.

```
ci_startsWith(Path, '/api/admin')
```

### `contains(Property, 'substring')`

Case-sensitive substring search.

```
contains(@x, 'NullReferenceException')
contains(@x.message, 'timeout')
@x.type = 'System.InvalidOperationException'
@x.exists = true and @x.inner.type = 'System.IO.IOException'
```

### `ci_contains(Property, 'substring')`

Case-insensitive substring search.

```
ci_contains(@mt, 'failed')
```

### `endsWith(Property, 'suffix')`

Case-sensitive suffix match.

```
endsWith(@mt, 'completed')
```

### `regexMatch(Property, 'pattern')` / `regexExtract(Property, 'pattern', group?)` (in comparisons)

`regexMatch` holds when the pattern is found in the value, or in any value of a list; `regexExtract` compares what
a group of the pattern caught.

```
regexMatch(@mt, 'time(out|d out)')
regexExtract(RequestPath, '/users/([0-9]+)', 1) = '42'
```

A pattern takes time in proportion to the value, whatever the pattern — except one with a **lookaround**
(`(?=…)`, `(?!…)`, `(?<=…)`, `(?<!…)`), a **backreference** (`\1`), an atomic group or a condition, which can take
any time. Such a pattern has 100 ms for a value. A value of up to 65 536 characters it runs out of time on is read
up to three times, with no more than sixteen repeats in one query, its subqueries and column conditions included. Where it runs out all the same:

- the event is not shown, by `regexMatch(…)` or by `not regexMatch(…)`, unless the rest of the filter decides
  without it: `… and @l = 'Error'` is false for an event of another level, `… or @l = 'Error'` is true for an error;
- the query goes on, and its answer says that it is a part: *a pattern ran out of time on some values* — also when the
  event it ran out on would have come after the last one shown;
- a live tail goes on without the event and says so in the server's log, once for a connection; the sixteen
  repeats last it until it shows another event, or for one look where the filter compares `@t` to a time written out;
- an alert rule's check counts as read in part.

A filter with such a pattern cannot be used to delete events.

### `length(Property)` (in comparisons)

Returns string/array length and is used with comparison operators.

```
length(UserId) > 3
length(Tags) >= 2
```

### `toJson(Property)` (in comparisons)

Serializes the property value to JSON string. A NaN or an infinity, which JSON has no number for, is the string `"NaN"`, `"Infinity"` or `"-Infinity"`.

```
toJson(StatusCode) = '200'
toJson(Payload) like '%"id":42%'
```

### `fromJson(Property)` (in comparisons)

Parses JSON from string property and compares parsed value.

```
fromJson(JsonValue) = 42
fromJson(JsonFlag) = true
```

### `coalesce(arg0, arg1, ..., fallback)` (in comparisons)

Returns the first non-null argument.

```
coalesce(UserId, RequestId, 'anonymous') = 'anonymous'
```

### `toLower(Property)` / `toUpper(Property)` (in comparisons)

String case conversion.

```
toLower(UserName) = 'alice'
toUpper(UserName) = 'ALICE'
```

### `toNumber(Property)` (in comparisons)

Parses string/number property into numeric value.

```
toNumber(StatusCode) >= 400
```

### `substring(Property, start, length?)` (in comparisons)

Extracts substring from string property.

```
substring(Path, 1, 3) = 'api'
substring(Path, 1) like 'api%'
```

### `indexOf(Property, 'text')` / `lastIndexOf(Property, 'text')` (in comparisons)

Returns zero-based index or -1 when not found.

```
indexOf(Path, '/api') = 0
lastIndexOf(Path, '/') >= 0
```

### `replace(Property, 'from', 'to')` (in comparisons)

Replaces all literal occurrences. The text to replace cannot be empty.

```
replace(Path, '/api', '/v1') = '/v1/users'
```

### `concat(arg0, arg1, ...)` (in comparisons)

Concatenates string arguments.

```
concat(FirstName, ' ', LastName) = 'John Smith'
```

### `datePart(Property, 'part', offsetHours?)` (in comparisons)

Supported parts: `year`, `month`, `day`, `hour`, `minute`, `second`, `weekday`, in any case; another part is refused where
the filter is read. `weekday` is 1 for Monday to 7 for Sunday. A value that is no instant, or one whose
clock at that offset is before year 1 or after 9999, matches nothing; so in `timeOfDay()` and `toIsoString()`. The offset
is in whole hours, -14 to 14, in all three.

```
datePart(StartedAt, 'hour', 0) = 10
```

### `timeOfDay(Property, offsetHours)` (in comparisons)

Returns time-of-day as ticks.

```
timeOfDay(StartedAt, 0) > 0
```

### `toIsoString(Property, offsetHours?)` (in comparisons)

An instant (text, or ticks) as ISO 8601, in UTC or at the offset.

```
toIsoString(StartedAt, 5) = '2026-06-05T15:00:00.0000000+05:00'
```

### `fromXml(Property, 'xpath')` (in comparisons)

The first node the XPath finds in a property that holds an XML document, or the value the XPath computes. Elements may be
nested 64 deep. A document nested further matches nothing, as one that is not well formed does. A DOCTYPE is passed over,
so a document that uses an entity declared there matches nothing either. The XPath is XPath 1.0, and one that does not
read as that is refused where the filter is read, as is one with a prefix, a variable or a function XPath 1.0 does not
have: a name in a namespace is matched as `//*[local-name()='a']`. `id()` is refused too, wherever it stands in the
XPath: a document read here has no IDs, and an element is found by its attribute, as `//*[@id='x']`.

```
fromXml(Soap, '//code') = '200'
```

### `timeSpan(Property)` / `totalMilliseconds(Property)` (in comparisons)

`timeSpan()` parses a timespan string into ticks. `totalMilliseconds()` converts ticks/time-span text to milliseconds.

```
timeSpan(DurationText) > 0
totalMilliseconds(DurationTicks) >= 1000
```

### `toTimeString(Property)` / `toHexString(Property)` (in comparisons)

```
toTimeString(DurationTicks) = '00:00:01'
toHexString(StatusCode) = '0xc8'
```

### `bucket(Property, error)` (in comparisons)

```
bucket(Duration, 0.1) > 0
```

### `offsetIn('TimeZoneId', InstantProperty)` (in comparisons)

Returns offset ticks for timezone at instant.

```
offsetIn('UTC', StartedAt) = 0
```

### `arrived(Property)` (in comparisons)

Can be used with `@id`.

```
arrived(@id) > 0
```

## `in` operator

```
@l in ['Error', 'Fatal']
StatusCode in [400, 401, 403, 404]
@l not in ['Debug', 'Verbose']
```

List items are values, so text has to be quoted — `@l in [Error, Fatal]` names two
properties and is refused.

The values can also be found by a query: `@tr in (select @tr where …)`, see
[Every event of a trace](#every-event-of-a-trace-in-select-).

## `like` operator

SQL-style wildcard match. `%` matches any sequence of characters.

```
@mt like '%timed out%'
Path like '/api/users/%'
Region not like 'eu-%'
```

## Examples

```
# All errors in the last hour with a UserId property
@l = 'Error' and has(UserId)

# Slow requests
Elapsed > 2000 and @l != 'Verbose'

# 4xx or 5xx responses
StatusCode >= 400

# Exceptions containing a specific type
contains(@x, 'SqlException')
@x.type = 'System.Data.SqlClient.SqlException'

# High-severity events from a specific service
@service = 'payments' and @l in ['Error', 'Fatal']

# Everything that happened in the traces that had an error
@tr in (select @tr where @l = 'Error')

# Everything that was logged in the traces that took more than a second
@tr in (select @tr from spans where @parent = null and @duration > 1000)
```
