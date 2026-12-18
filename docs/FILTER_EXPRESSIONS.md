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

## Aggregation

A query that starts with `select` answers with a **table** instead of a list of events,
and is asked of `GET /api/events/aggregate` rather than the search endpoint.

```
select count(*)
select count(*) where @l = 'Error' group by @service
select count(*) as events, avg(Elapsed), max(Elapsed) group by @l limit 20
select count(*) group by @service as service, @l as level
```

Aggregates: `count(*)`, `count(P)` (events that carry `P`), `sum(P)`, `min(P)`, `max(P)`,
`avg(P)`. Clauses: `where <filter>`, `group by <property>[, …]`, `limit <n>`, and `as <name>`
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

`count`, `min`, `max`, `sum`, `avg`, `select`, `where`, `group`, `by`, `as` and `limit` are
recognised by position, not reserved — a property may still be called `Count` or `Limit`.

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
```
