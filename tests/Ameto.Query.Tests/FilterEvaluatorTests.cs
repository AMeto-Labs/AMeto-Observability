using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Testing;

namespace Ameto.Query.Tests;

/// <summary>
/// Tests for FilterEvaluator and CompiledFilter against real LogEvent instances.
/// </summary>
public sealed class FilterEvaluatorTests
{
    // ── Helpers ───────────────────────────────────────────────────────────────

    private static LogEvent MakeEvent(
        LogLevel level              = LogLevel.Information,
        string template             = "Hello {Name}",
        ExceptionInfo? exception    = null,
        Dictionary<string, object?>? props = null) => new()
    {
        Id              = new EventId(0u, 1u),
        Timestamp       = DateTimeOffset.UtcNow,
        Level           = level,
        MessageTemplate = template,
        Exception       = exception,
        Properties      = props,
    };

    private static bool Eval(string? filter, LogEvent ev) =>
        CompiledFilter.Compile(filter).Matches(ev);

    // ── Match-all ─────────────────────────────────────────────────────────────

    [Fact]
    public void Empty_Filter_MatchesEverything()
    {
        Assert.True(Eval(null,  MakeEvent()));
        Assert.True(Eval("",   MakeEvent(LogLevel.Fatal)));
        Assert.True(Eval("  ", MakeEvent(LogLevel.Debug)));
    }

    // ── Level comparisons ─────────────────────────────────────────────────────

    [Fact]
    public void LevelEquals_Error_MatchesErrorOnly()
    {
        var ev = MakeEvent(LogLevel.Error);
        Assert.True(Eval("@l = 'Error'", ev));
        Assert.False(Eval("@l = 'Error'", MakeEvent(LogLevel.Warning)));
    }

    [Fact]
    public void LevelNotEqual_FiltersCorrectly()
    {
        Assert.False(Eval("@l != 'Error'", MakeEvent(LogLevel.Error)));
        Assert.True(Eval("@l != 'Error'",  MakeEvent(LogLevel.Warning)));
    }

    // ── Property comparisons ──────────────────────────────────────────────────

    [Fact]
    public void PropertyEquals_StringValue_Matches()
    {
        var ev = MakeEvent(props: new() { ["UserId"] = "alice" });
        Assert.True(Eval("UserId = 'alice'", ev));
        Assert.False(Eval("UserId = 'bob'", ev));
    }

    [Fact]
    public void PropertyEquals_NumericValue_Matches()
    {
        var ev = MakeEvent(props: new() { ["StatusCode"] = (long)200 });
        Assert.True(Eval("StatusCode = 200", ev));
        Assert.False(Eval("StatusCode = 404", ev));
    }

    [Fact]
    public void PropertyGreaterThan_Matches()
    {
        var ev = MakeEvent(props: new() { ["Elapsed"] = 1000.0 });
        Assert.True(Eval("Elapsed > 500",  ev));
        Assert.False(Eval("Elapsed > 2000", ev));
    }

    [Fact]
    public void PropertyLessThan_Matches()
    {
        var ev = MakeEvent(props: new() { ["Elapsed"] = 100.0 });
        Assert.True(Eval("Elapsed < 500", ev));
        Assert.False(Eval("Elapsed < 50", ev));
    }

    // ── Built-in CLEF fields ──────────────────────────────────────────────────

    [Fact]
    public void MessageTemplate_Comparison_Matches()
    {
        var ev = MakeEvent(template: "User {Name} logged in");
        Assert.True(Eval("@mt = 'User {Name} logged in'", ev));
        Assert.False(Eval("@mt = 'other'", ev));
    }

    [Fact]
    public void Exception_Field_Matches()
    {
        var ev = MakeEvent(exception: new ExceptionInfo { Type = "System.NullReferenceException" });
        Assert.True(Eval("@x = 'System.NullReferenceException'", ev));
        Assert.False(Eval("@x = 'other'", ev));
    }

    // ── Logical connectives ───────────────────────────────────────────────────

    [Fact]
    public void AndFilter_BothMustMatch()
    {
        var ev = MakeEvent(LogLevel.Error, props: new() { ["UserId"] = "alice" });
        Assert.True(Eval("@l = 'Error' and UserId = 'alice'", ev));
        Assert.False(Eval("@l = 'Error' and UserId = 'bob'", ev));
    }

    [Fact]
    public void OrFilter_EitherCanMatch()
    {
        var error = MakeEvent(LogLevel.Error);
        var fatal = MakeEvent(LogLevel.Fatal);
        var info  = MakeEvent(LogLevel.Information);
        Assert.True(Eval("@l = 'Error' or @l = 'Fatal'", error));
        Assert.True(Eval("@l = 'Error' or @l = 'Fatal'", fatal));
        Assert.False(Eval("@l = 'Error' or @l = 'Fatal'", info));
    }

    [Fact]
    public void NotFilter_Inverts()
    {
        var info = MakeEvent(LogLevel.Information);
        Assert.True(Eval("not @l = 'Error'", info));
        Assert.False(Eval("not @l = 'Information'", info));
    }

    // ── has / isDefined ───────────────────────────────────────────────────────

    [Fact]
    public void Has_PropertyPresent_ReturnsTrue()
    {
        var ev = MakeEvent(props: new() { ["UserId"] = "x" });
        Assert.True(Eval("has(UserId)", ev));
        Assert.False(Eval("has(RequestId)", ev));
    }

    [Fact]
    public void IsDefined_PropertyPresent_ReturnsTrue()
    {
        var ev = MakeEvent(props: new() { ["Trace"] = "abc" });
        Assert.True(Eval("isDefined(Trace)", ev));
        Assert.False(Eval("isDefined(Missing)", ev));
    }

    // ── startsWith / contains ────────────────────────────────────────────────

    [Fact]
    public void StartsWith_MatchesPrefix()
    {
        var ev = MakeEvent(template: "User logged in");
        Assert.True(Eval("startsWith(@mt, 'User')", ev));
        Assert.False(Eval("startsWith(@mt, 'Admin')", ev));
    }

    [Fact]
    public void CiStartsWith_CaseInsensitive()
    {
        var ev = MakeEvent(template: "USER logged in");
        Assert.True(Eval("ci_startsWith(@mt, 'user')", ev));
    }

    [Fact]
    public void Contains_MatchesSubstring()
    {
        var ev = MakeEvent(template: "Request failed with error");
        Assert.True(Eval("contains(@mt, 'failed')", ev));
        Assert.False(Eval("contains(@mt, 'succeeded')", ev));
    }

    [Fact]
    public void CiContains_CaseInsensitive()
    {
        var ev = MakeEvent(template: "Request FAILED with error");
        Assert.True(Eval("ci_contains(@mt, 'failed')", ev));
    }

    [Fact]
    public void EndsWith_MatchesSuffix()
    {
        var ev = MakeEvent(template: "Job completed");
        Assert.True(Eval("endsWith(@mt, 'pleted')", ev));
        Assert.False(Eval("endsWith(@mt, 'failed')", ev));
    }

    [Fact]
    public void Length_Compare_WorksForString()
    {
        var ev = MakeEvent(props: new() { ["UserId"] = "alice" });
        Assert.True(Eval("length(UserId) = 5", ev));
        Assert.True(Eval("length(UserId) > 3", ev));
        Assert.False(Eval("length(UserId) < 3", ev));
    }

    [Fact]
    public void ToJson_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["StatusCode"] = 200L });
        Assert.True(Eval("toJson(StatusCode) = '200'", ev));
    }

    [Fact]
    public void FromJson_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["JsonValue"] = "42" });
        Assert.True(Eval("fromJson(JsonValue) = 42", ev));
        Assert.False(Eval("fromJson(JsonValue) = 43", ev));
    }

    [Fact]
    public void FromJsonPath_TopLevel_Field_Works()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"merchBal":155,"currency":"USD"}""" });
        Assert.True(Eval("fromJson(Body).merchBal = 155", ev));
        Assert.False(Eval("fromJson(Body).merchBal = 999", ev));
    }

    [Fact]
    public void FromJsonPath_Nested_Works()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"user":{"balance":{"amount":42}}}""" });
        Assert.True(Eval("fromJson(Body).user.balance.amount = 42", ev));
    }

    [Fact]
    public void FromJsonPath_ArrayIndex_Works()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"items":["first","second"]}""" });
        Assert.True(Eval("fromJson(Body).items[0] = 'first'", ev));
        Assert.True(Eval("fromJson(Body).items[1] = 'second'", ev));
    }

    [Fact]
    public void FromJsonPath_BracketNotation_Works()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"user":{"name":"alice"}}""" });
        Assert.True(Eval("fromJson(Body)['user']['name'] = 'alice'", ev));
    }

    [Fact]
    public void FromJsonPath_MissingField_ReturnsFalse()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"amount":100}""" });
        Assert.False(Eval("fromJson(Body).missing = 100", ev));
    }

    [Fact]
    public void FromJsonPath_InvalidJson_ReturnsFalse()
    {
        var ev = MakeEvent(props: new() { ["Body"] = "not-json" });
        Assert.False(Eval("fromJson(Body).field = 1", ev));
    }

    // ── fromJson path: like, in, has, string predicates ───────────────────────

    [Fact]
    public void FromJsonPath_Like_MatchesPattern()
    {
        // {"formattedBalance":"154.45AED","currency":"AED"}
        var ev = MakeEvent(props: new() { ["Body"] = """{"formattedBalance":"154.45AED","currency":"AED"}""" });
        Assert.True(Eval("fromJson(Body).formattedBalance like '%AED'", ev));
        Assert.True(Eval("fromJson(Body).formattedBalance like '154%'", ev));
        Assert.False(Eval("fromJson(Body).formattedBalance like '%USD'", ev));
    }

    [Fact]
    public void FromJsonPath_In_MatchesList()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"currency":"AED"}""" });
        Assert.True(Eval("fromJson(Body).currency in ['AED','USD','EUR']", ev));
        Assert.False(Eval("fromJson(Body).currency in ['USD','EUR']", ev));
    }

    [Fact]
    public void FromJsonPath_In_NumericValues()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"ResponseCode":0}""" });
        Assert.True(Eval("fromJson(Body).ResponseCode in [0, 1, 2]", ev));
        Assert.False(Eval("fromJson(Body).ResponseCode in [1, 2, 3]", ev));
    }

    [Fact]
    public void FromJsonPath_Has_FieldExists()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"merchBal":155,"currency":"AED"}""" });
        Assert.True(Eval("has(fromJson(Body).merchBal)", ev));
        Assert.False(Eval("has(fromJson(Body).missingField)", ev));
    }

    [Fact]
    public void FromJsonPath_Contains_MatchesSubstring()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"ResponseDescription":"Request Processed Successfully"}""" });
        Assert.True(Eval("contains(fromJson(Body).ResponseDescription, 'Processed')", ev));
        Assert.False(Eval("contains(fromJson(Body).ResponseDescription, 'Failed')", ev));
    }

    [Fact]
    public void FromJsonPath_CiContains_CaseInsensitive()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"ResponseDescription":"Request Processed Successfully"}""" });
        Assert.True(Eval("ci_contains(fromJson(Body).ResponseDescription, 'successfully')", ev));
    }

    [Fact]
    public void FromJsonPath_StartsWith_MatchesPrefix()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"formattedBalance":"154.45AED"}""" });
        Assert.True(Eval("startsWith(fromJson(Body).formattedBalance, '154')", ev));
        Assert.False(Eval("startsWith(fromJson(Body).formattedBalance, '999')", ev));
    }

    [Fact]
    public void FromJsonPath_EndsWith_MatchesSuffix()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"formattedBalance":"154.45AED"}""" });
        Assert.True(Eval("endsWith(fromJson(Body).formattedBalance, 'AED')", ev));
        Assert.False(Eval("endsWith(fromJson(Body).formattedBalance, 'USD')", ev));
    }

    [Fact]
    public void FromJsonPath_AllNumericOps_Work()
    {
        // {"merchBal":155,"ResponseCode":0}
        var ev = MakeEvent(props: new() { ["Body"] = """{"merchBal":155,"ResponseCode":0}""" });
        Assert.True(Eval("fromJson(Body).merchBal = 155",  ev));
        Assert.True(Eval("fromJson(Body).merchBal != 100", ev));
        Assert.True(Eval("fromJson(Body).merchBal > 100",  ev));
        Assert.True(Eval("fromJson(Body).merchBal >= 155", ev));
        Assert.True(Eval("fromJson(Body).merchBal < 200",  ev));
        Assert.True(Eval("fromJson(Body).merchBal <= 155", ev));
        Assert.True(Eval("fromJson(Body).ResponseCode = 0", ev));
    }

    [Fact]
    public void FromJsonPath_CombinedAndExpression_Works()
    {
        var ev = MakeEvent(props: new() { ["Body"] = """{"merchBal":155,"currency":"AED","ResponseCode":0}""" });
        Assert.True(Eval("fromJson(Body).ResponseCode = 0 and fromJson(Body).currency = 'AED'", ev));
        Assert.False(Eval("fromJson(Body).ResponseCode = 0 and fromJson(Body).currency = 'USD'", ev));
    }

    [Fact]
    public void Coalesce_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["RequestId"] = "abc" });
        Assert.True(Eval("coalesce(UserId, RequestId, 'none') = 'abc'", ev));
        Assert.False(Eval("coalesce(UserId, RequestId, 'none') = 'none'", ev));
    }

    [Fact]
    public void ToLower_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["UserName"] = "ALIce" });
        Assert.True(Eval("toLower(UserName) = 'alice'", ev));
    }

    [Fact]
    public void ToUpper_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["UserName"] = "alice" });
        Assert.True(Eval("toUpper(UserName) = 'ALICE'", ev));
    }

    [Fact]
    public void ToNumber_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["StatusCode"] = "404" });
        Assert.True(Eval("toNumber(StatusCode) >= 400", ev));
    }

    [Fact]
    public void Substring_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Path"] = "/api/users" });
        Assert.True(Eval("substring(Path, 1, 3) = 'api'", ev));
    }

    [Fact]
    public void IndexOf_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Path"] = "/api/users" });
        Assert.True(Eval("indexOf(Path, '/api') = 0", ev));
        Assert.True(Eval("lastIndexOf(Path, '/') = 4", ev));
    }

    [Fact]
    public void Replace_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Path"] = "/api/users" });
        Assert.True(Eval("replace(Path, '/api', '/v1') = '/v1/users'", ev));
    }

    [Fact]
    public void Concat_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["FirstName"] = "John", ["LastName"] = "Smith" });
        Assert.True(Eval("concat(FirstName, ' ', LastName) = 'John Smith'", ev));
    }

    [Fact]
    public void CiEndsWith_CaseInsensitive()
    {
        var ev = MakeEvent(template: "JOB COMPLETED");
        Assert.True(Eval("ci_endsWith(@mt, 'completed')", ev));
    }

    [Fact]
    public void TypeOf_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["UserId"] = "alice", ["Count"] = 3L });
        Assert.True(Eval("typeOf(UserId) = 'string'", ev));
        Assert.True(Eval("typeOf(Count) = 'number'", ev));
    }

    [Fact]
    public void ElementAt_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Tags"] = new List<object?> { "first", "second" } });
        Assert.True(Eval("elementAt(Tags, 0) = 'first'", ev));
    }

    [Fact]
    public void KeysAndValues_Compare_Work()
    {
        var ev = MakeEvent(props: new() { ["Context"] = new Dictionary<string, object?> { ["A"] = 1L, ["B"] = "x" } });
        Assert.True(Eval("keys(Context) != null", ev));
        Assert.True(Eval("values(Context) != null", ev));
    }

    [Fact]
    public void Round_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Duration"] = 3.14159 });
        Assert.True(Eval("round(Duration, 2) = 3.14", ev));
    }

    [Fact]
    public void Now_Compare_Works()
    {
        var ev = MakeEvent();
        Assert.True(Eval("now() > 0", ev));
    }

    [Fact]
    public void DateTime_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["StartAt"] = "2026-06-05T10:00:00Z" });
        Assert.True(Eval("dateTime(StartAt) > 0", ev));
    }

    [Fact]
    public void ToIsoString_Compare_Works()
    {
        var ticks = new DateTimeOffset(2026, 6, 5, 10, 0, 0, TimeSpan.Zero).UtcTicks;
        var ev = MakeEvent(props: new() { ["StartedTicks"] = ticks });
        Assert.True(Eval("toIsoString(StartedTicks, 0) != null", ev));
    }

    [Fact]
    public void DatePart_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["StartedAt"] = "2026-06-05T10:30:00Z" });
        Assert.True(Eval("datePart(StartedAt, 'hour', 0) = 10", ev));
    }

    [Fact]
    public void TimeOfDay_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["StartedAt"] = "2026-06-05T10:30:00Z" });
        Assert.True(Eval("timeOfDay(StartedAt, 0) > 0", ev));
    }

    [Fact]
    public void TimeSpan_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["DurationText"] = "00:00:05" });
        Assert.True(Eval("timeSpan(DurationText) = 50000000", ev));
    }

    [Fact]
    public void TotalMilliseconds_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["DurationTicks"] = 10_000_000L });
        Assert.True(Eval("totalMilliseconds(DurationTicks) = 1000", ev));
    }

    [Fact]
    public void ToTimeString_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["DurationTicks"] = 10_000_000L });
        Assert.True(Eval("toTimeString(DurationTicks) = '00:00:01'", ev));
    }

    [Fact]
    public void ToHexString_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["StatusCode"] = 200L });
        Assert.True(Eval("toHexString(StatusCode) = '0xc8'", ev));
    }

    [Fact]
    public void Bucket_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Duration"] = 123.4 });
        Assert.True(Eval("bucket(Duration, 0.1) > 0", ev));
    }

    /// <summary>
    /// A computed value keeps the 1e-15 tolerance a property comparison no longer has: bucket()'s
    /// arithmetic lands 0.31 on 0.31000000000000005, and no index is asked about a function's result.
    /// </summary>
    [Fact]
    public void Bucket_Compare_KeepsTheToleranceForItsOwnArithmetic()
    {
        var ev = MakeEvent(props: new() { ["Ratio"] = 0.31 });
        Assert.True(Eval("bucket(Ratio, 0.1) = 0.31", ev));
        Assert.False(Eval("bucket(Ratio, 0.1) <> 0.31", ev));
    }

    // ── Numbers: a property in its own terms ─────────────────────────────────

    /// <summary>
    /// The same event both ways the evaluator reads a property: off its msgpack bytes (the unboxed
    /// numeric road, and the general road it falls back to past 2^53) and out of the decoded
    /// dictionary. The two have to agree.
    /// </summary>
    private static IEnumerable<LogEvent> BothRoads(string name, object value)
    {
        var buf = new System.Buffers.ArrayBufferWriter<byte>(64);
        var w   = new MessagePack.MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write(name);
        switch (value)
        {
            case long l:   w.Write(l); break;
            case ulong u:  w.Write(u); break;
            case double d: w.Write(d); break;
            default: throw new ArgumentException(value.GetType().Name);
        }
        w.Flush();

        yield return new LogEvent
        {
            Id = new EventId(0u, 1u), Timestamp = DateTimeOffset.UtcNow, Level = LogLevel.Information,
            MessageTemplate = "evt", RawProperties = buf.WrittenMemory.ToArray(),
        };
        yield return MakeEvent(props: new() { [name] = value });
    }

    [Theory]
    [InlineData(9007199254740993L,   "X = 9007199254740993",          true)]
    [InlineData(9007199254740993L,   "X = 9007199254740992",          false)]   // its double, not it
    [InlineData(9007199254740993L,   "X > 9007199254740992",          true)]
    [InlineData(9007199254740993L,   "X = '9007199254740993'",        true)]
    [InlineData(9007199254740993L,   "X = 9007199254740992.0",        false)]
    [InlineData(1234567890123456789L, "X = 1234567890123456800",      false)]   // a browser's digits for it
    [InlineData(1234567890123456789L, "X <> 1234567890123456790",     true)]
    [InlineData(1234567890123456789L, "X < 1234567890123456790",      true)]
    [InlineData(1234567890123456789L, "X = '1234567890123456789.5'",  false)]   // not an integer, and its double
    [InlineData(1234567890123456789L, "X <> '1234567890123456789.5'", true)]    // meets this one's: the decimal
    [InlineData(1234567890123456789L, "X < '1234567890123456789.5'",  true)]    // it reads as orders them
    [InlineData(1234567890123456789L, "X > '1234567890123456788.5'",  true)]
    [InlineData(1234567890123456789L, "X >= '1234567890123456789.5'", false)]
    [InlineData(1234567890123456789L, "X <> '1234567890123456789.00000000000000000000001'", true)]   // past 28 digits: differs, unordered
    [InlineData(1234567890123456789L, "X < '1234567890123456789.00000000000000000000001'",  false)]
    [InlineData(9007199254740991L,   "X = 9007199254740991",          true)]    // the last integer a double holds…
    [InlineData(9007199254740992L,   "X = 9007199254740992",          true)]    // …the first it holds and its neighbour does not…
    [InlineData(9007199254740992L,   "X = 9007199254740993",          false)]
    [InlineData(9007199254740992L,   "X < 9007199254740993",          true)]    // …and past it, on both roads
    [InlineData(-9007199254740993L,  "X = -9007199254740992",         false)]
    [InlineData(-9007199254740993L,  "X < -9007199254740992",         true)]
    [InlineData(5L,                  "X = 5.0",                       true)]
    [InlineData(5L,                  "X = '5.0'",                     true)]
    [InlineData(5L,                  "X = 4.5",                       false)]
    [InlineData(5L,                  "X > 4.5",                       true)]
    [InlineData(0L,                  "X = -0.0",                      true)]
    [InlineData(long.MinValue,       "X = -9223372036854775808",      true)]
    [InlineData(long.MinValue,       "X < -9223372036854775807",      true)]
    public void An_integer_property_compares_exactly(long stored, string filter, bool expected)
    {
        foreach (var ev in BothRoads("X", stored))
            Assert.Equal(expected, Eval(filter, ev));
    }

    [Theory]
    [InlineData(18446744073709551615UL, "X = 18446744073709551615", true)]
    [InlineData(18446744073709551615UL, "X = 18446744073709551614", false)]
    [InlineData(18446744073709551615UL, "X > 9223372036854775807",  true)]
    public void An_unsigned_integer_property_compares_exactly(ulong stored, string filter, bool expected)
    {
        foreach (var ev in BothRoads("X", stored))
            Assert.Equal(expected, Eval(filter, ev));
    }

    /// <summary>
    /// A double property compares as a double: the literal reads as the double nearest it, so the
    /// digits a browser shows for a stored double — 1234567890123456800 for 1234567890123456768 —
    /// find it, and -0.0 equals 0, but nothing is equal within a tolerance.
    /// </summary>
    [Theory]
    [InlineData(1234567890123456768d, "X = 1234567890123456800",      true)]
    [InlineData(1234567890123456768d, "X = '1.2345678901234568E+18'", true)]
    [InlineData(1234567890123456768d, "X = 1234567890123456789",      true)]   // the same double
    [InlineData(0.30000000000000004,  "X = 0.3",                      false)]
    [InlineData(0.30000000000000004,  "X <> 0.3",                     true)]
    [InlineData(0.30000000000000004,  "X = 0.30000000000000004",      true)]
    [InlineData(0.30000000000000004,  "X > 0.3",                      true)]
    [InlineData(-0.0,                 "X = 0",                        true)]
    [InlineData(-0.0,                 "X <> 0",                       false)]
    [InlineData(-0.0,                 "X >= 0",                       true)]
    [InlineData(4.9406564584124654E-324, "X = 0",                     false)]  // the smallest double is not 0
    [InlineData(4.9406564584124654E-324, "X > 0",                     true)]
    [InlineData(2.5,                  "X = '2.5'",                    true)]
    [InlineData(2.5,                  "X = 'abc'",                    false)]
    [InlineData(2.5,                  "X <> 'abc'",                   false)]  // no number: unordered, as before
    public void A_double_property_compares_as_a_double(double stored, string filter, bool expected)
    {
        foreach (var ev in BothRoads("X", stored))
            Assert.Equal(expected, Eval(filter, ev));
    }

    /// <summary>
    /// Two properties compare by the exact numbers they hold, so the order of the operands does not
    /// matter: an integer and a double meet only where the double is that very integer.
    /// </summary>
    [Theory]
    [InlineData(9007199254740993L, 9007199254740992.0, "A = B",  false)]
    [InlineData(9007199254740993L, 9007199254740992.0, "B = A",  false)]
    [InlineData(9007199254740993L, 9007199254740992.0, "A <> B", true)]
    [InlineData(9007199254740993L, 9007199254740992.0, "B <> A", true)]
    [InlineData(9007199254740993L, 9007199254740992.0, "A > B",  true)]
    [InlineData(9007199254740993L, 9007199254740992.0, "B < A",  true)]
    [InlineData(1234567890123456789L, 1234567890123456768.0, "A > B", true)]
    [InlineData(1234567890123456789L, 1234567890123456768.0, "B < A", true)]
    [InlineData(5L, 5.0,  "A = B", true)]
    [InlineData(5L, 5.0,  "B = A", true)]
    [InlineData(5L, 5.5,  "A < B", true)]
    [InlineData(5L, 5.5,  "B > A", true)]
    [InlineData(0L, -0.0, "A = B", true)]
    [InlineData(0L, -0.0, "B = A", true)]
    public void Two_properties_compare_the_same_either_way_round(long a, double b, string filter, bool expected)
    {
        var ev = MakeEvent(props: new() { ["A"] = a, ["B"] = b });
        Assert.Equal(expected, Eval(filter, ev));
    }

    /// <summary>
    /// The ids and nanosecond timestamps past 2^53 that the exact comparison is for stay on the
    /// unboxed road: the probe reads the integer as it was written, so nothing is boxed and the
    /// map is walked once.
    /// </summary>
    [Theory]
    [InlineData("X = 1234567890123456789")]
    [InlineData("X > 1700000000000000000")]
    [InlineData("X = 42")]
    [InlineData("X = 1234567890123456768.0")]
    [InlineData("X <> 2.5")]
    public void An_integer_past_2_to_the_53_is_compared_without_a_box(string filter)
    {
        var ev       = BothRoads("X", 1234567890123456789L).First();   // the raw msgpack one
        var compiled = CompiledFilter.Compile(filter);
        for (int i = 0; i < 100; i++) compiled.Matches(ev);

        // Read in up to five windows, the fewest held to nothing (AllocationWindows).
        var evaluating = AllocationWindows.Measure(below: 1, _ => { for (int i = 0; i < 1_000; i++) compiled.Matches(ev); });

        Assert.False(ev.PropertiesMaterialised);
        Assert.True(evaluating.Fewest == 0, $"expected zero allocation over 1000 evaluations of `{filter}`, saw {evaluating}");
    }

    [Fact]
    public void NaN_equals_the_text_that_names_it_and_compares_with_no_number()
    {
        foreach (var ev in BothRoads("X", double.NaN))
        {
            Assert.True(Eval("X = 'NaN'", ev));      // what the event's JSON shows, and "filter by this value" asks for
            Assert.False(Eval("X <> 'NaN'", ev));
            Assert.True(Eval("X in ['NaN']", ev));
            Assert.False(Eval("X = 0", ev));
            Assert.False(Eval("X <> 0", ev));
            Assert.False(Eval("X <> '5'", ev));
            Assert.False(Eval("X = X", ev));         // two properties compare by their numbers
            Assert.False(Eval("X >= 'NaN' and X <= 'NaN' and X <> 'NaN'", ev));
        }
        foreach (object number in new object[] { 5L, 5.5, double.PositiveInfinity })
            foreach (var ev in BothRoads("X", number))
            {
                Assert.False(Eval("X = 'NaN'", ev));
                Assert.True(Eval("X <> 'NaN'", ev)); // "exclude this value" leaves every other event
                Assert.False(Eval("X < 'NaN' or X > 'NaN'", ev));
            }
    }

    /// <summary>A function that gives the event's own value gives its NaN and its infinities too, and their names find them there.</summary>
    [Fact]
    public void A_value_a_function_gives_is_found_by_its_name_as_the_stored_one_is()
    {
        foreach (string value in new[] { "coalesce(X, 0)", "elementAt(L, 0)", "elementAt(M, 'k')", "coalesce(Absent, X)" })
        {
            static void Is(bool want, string filter, object number)
            {
                var ev = MakeEvent(props: new()
                {
                    ["X"] = number, ["L"] = new List<object?> { number }, ["M"] = new Dictionary<string, object?> { ["k"] = number },
                });
                Assert.True(Eval(filter, ev) == want, $"{filter} of {number}");
            }

            Is(true,  $"{value} = 'NaN'", double.NaN);
            Is(false, $"{value} <> 'NaN'", double.NaN);
            Is(false, $"{value} = 0", double.NaN);
            Is(false, $"{value} <> 0", double.NaN);
            Is(false, $"{value} = 'Infinity'", double.NaN);
            Is(false, $"{value} <> 'Infinity'", double.NaN);
            Is(false, $"{value} < 'NaN' or {value} > 'NaN'", double.NaN);
            foreach (object number in new object[] { 5L, 5.5, double.PositiveInfinity, double.NegativeInfinity })
            {
                Is(false, $"{value} = 'NaN'", number);
                Is(true,  $"{value} <> 'NaN'", number);
                Is(false, $"{value} < 'NaN' or {value} > 'NaN'", number);
                Is(false, $"{value} <> 'many'", number);        // text that reads as no number compares with none, as before
            }
            Is(true,  $"{value} = 'Infinity'", double.PositiveInfinity);
            Is(false, $"{value} <> 'Infinity'", double.PositiveInfinity);
            Is(false, $"{value} = 'Infinity'", double.NegativeInfinity);
            Is(true,  $"{value} <> 'Infinity'", double.NegativeInfinity);
            Is(true,  $"{value} = '-Infinity'", double.NegativeInfinity);
            Is(true,  $"{value} <> 'Infinity'", 5L);
            Is(false, $"{value} = 'Infinity'", 5L);
            Is(true,  $"{value} = 0.3", 0.1 + 0.2);             // and the tolerance is a computed value's still
            Is(false, $"{value} <> 0.3", 0.1 + 0.2);
        }
    }

    /// <summary>
    /// A function that computes from a number has nothing to give for a NaN, so no comparison of it holds — the reference
    /// says so, and this holds the reference to it. An infinity it keeps is found by its name; one bucket() cannot place
    /// matches nothing.
    /// </summary>
    [Fact]
    public void A_function_that_computes_from_a_number_matches_nothing_for_a_NaN()
    {
        static void Is(bool want, string filter, double number)
        {
            var ev = MakeEvent(props: new() { ["X"] = number });
            Assert.True(Eval(filter, ev) == want, $"{filter} of {number}");
        }

        foreach (string value in new[] { "round(X, 2)", "bucket(X, 0.1)", "toNumber(X)", "totalMilliseconds(X)", "toTimeString(X)", "toHexString(X)" })
            foreach (string comparison in new[] { "= 'NaN'", "<> 'NaN'", "= 0", "<> 0", "= 'Infinity'", "<> 'Infinity'", ">= 'NaN'", "<= 'NaN'" })
                Is(false, $"{value} {comparison}", double.NaN);

        foreach (string value in new[] { "round(X, 2)", "toNumber(X)", "totalMilliseconds(X)" })
        {
            Is(true,  $"{value} = 'Infinity'", double.PositiveInfinity);
            Is(false, $"{value} <> 'Infinity'", double.PositiveInfinity);
            Is(true,  $"{value} = '-Infinity'", double.NegativeInfinity);
            Is(true,  $"{value} <> 'Infinity'", double.NegativeInfinity);
            Is(true,  $"{value} <> 'NaN'", double.PositiveInfinity);
        }

        foreach (double infinity in new[] { double.PositiveInfinity, double.NegativeInfinity })
            foreach (string comparison in new[] { "= 'Infinity'", "= '-Infinity'", "<> 'Infinity'", "<> '-Infinity'", "<> 'NaN'", "> 0", "< 0" })
                Is(false, $"bucket(X, 0.1) {comparison}", infinity);
        Is(true, "bucket(X, 0.1) = 1200", 1234);                 // and a number it can place still compares
    }

    /// <summary>An infinity is a number, and the text an event's JSON has for it reads as that number.</summary>
    [Fact]
    public void An_infinity_equals_the_text_that_names_it()
    {
        foreach (var ev in BothRoads("X", double.NegativeInfinity))
        {
            Assert.True(Eval("X = '-Infinity'", ev));
            Assert.False(Eval("X <> '-Infinity'", ev));
            Assert.False(Eval("X = 'Infinity'", ev));
        }
        foreach (var ev in BothRoads("X", 5L)) Assert.True(Eval("X <> '-Infinity'", ev));
    }

    [Fact]
    public void OffsetIn_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["StartedAt"] = "2026-06-05T10:00:00Z" });
        Assert.True(Eval("offsetIn('UTC', StartedAt) = 0", ev));
    }

    [Fact]
    public void FromXml_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Body"] = "<root><amount>155</amount></root>" });
        Assert.True(Eval("fromXml(Body, 'root/amount') = '155'", ev));
        Assert.False(Eval("fromXml(Body, 'root/amount') = '999'", ev));
    }

    [Fact]
    public void FromBase64_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Encoded"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("hello")) });
        Assert.True(Eval("fromBase64(Encoded) = 'hello'", ev));
    }

    [Fact]
    public void ToBase64_Compare_Works()
    {
        var ev = MakeEvent(props: new() { ["Text"] = "hello" });
        var expected = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("hello"));
        Assert.True(Eval($"toBase64(Text) = '{expected}'", ev));
    }

    [Fact]
    public void RegexMatch_Works()
    {
        var ev = MakeEvent(props: new() { ["Path"] = "/api/users/123" });
        Assert.True(Eval("regexMatch(Path, '/api/users/[0-9]+')", ev));
        Assert.False(Eval("regexMatch(Path, '/api/admin')", ev));
    }

    [Fact]
    public void RegexExtract_Works()
    {
        var ev = MakeEvent(props: new() { ["Path"] = "/api/users/123" });
        Assert.True(Eval("regexExtract(Path, '([0-9]+)') = '123'", ev));
    }

    // ── in operator ───────────────────────────────────────────────────────────

    [Fact]
    public void In_MatchesOneOfValues()
    {
        var error = MakeEvent(LogLevel.Error);
        var debug = MakeEvent(LogLevel.Debug);
        Assert.True(Eval("@l in ['Error', 'Fatal']", error));
        Assert.False(Eval("@l in ['Error', 'Fatal']", debug));
    }

    // ── null / missing properties ─────────────────────────────────────────────

    [Fact]
    public void MissingProperty_Equals_Null_IsFalse()
    {
        var ev = MakeEvent(props: null);
        // No properties at all — comparing missing prop to value should be false
        Assert.False(Eval("StatusCode = 200", ev));
    }

    [Fact]
    public void Has_NullProperties_ReturnsFalse()
    {
        Assert.False(Eval("has(UserId)", MakeEvent(props: null)));
    }
}

public sealed class CompiledFilterTests
{
    // ── IsMatchAll ────────────────────────────────────────────────────────────

    [Fact]
    public void IsMatchAll_EmptyExpression_IsTrue()
    {
        Assert.True(CompiledFilter.Compile(null).IsMatchAll);
        Assert.True(CompiledFilter.Compile("").IsMatchAll);
    }

    [Fact]
    public void IsMatchAll_NonEmptyExpression_IsFalse()
    {
        Assert.False(CompiledFilter.Compile("@l = 'Error'").IsMatchAll);
    }

    // ── TryGetIndexHint ───────────────────────────────────────────────────────

    [Fact]
    public void TryGetIndexHint_EqualityCompare_ReturnsHint()
    {
        var f = CompiledFilter.Compile("UserId = 'alice'");
        bool found = f.TryGetIndexHint(out string prop, out object? val);
        Assert.True(found);
        Assert.Equal("UserId", prop);
        Assert.Equal("alice",  val);
    }

    [Fact]
    public void TryGetIndexHint_MatchAll_ReturnsFalse()
    {
        var f = CompiledFilter.Compile(null);
        Assert.False(f.TryGetIndexHint(out _, out _));
    }
}
