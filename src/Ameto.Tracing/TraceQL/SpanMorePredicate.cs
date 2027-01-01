namespace Ameto.Tracing.TraceQL;

/// <summary>What a <see cref="SpanMorePredicate"/> looks at, of what a span has besides its attributes.</summary>
public enum SpanMoreField
{
    /// <summary><c>statusMessage</c>: the text of the span's status.</summary>
    StatusText,

    /// <summary><c>event:name</c>: the names of its events.</summary>
    EventName,

    /// <summary><c>event.exception.type</c>: an attribute of its events.</summary>
    EventAttribute,
}

/// <summary>
/// A CONDITION ON A SPAN'S EVENTS, OR ON THE TEXT OF ITS STATUS: <c>{ event.exception.type = "System.TimeoutException" }</c>.
///
/// <para>A value is asked what an attribute of the span would be asked (<see cref="Asked"/>): the same comparison, pattern or test for
/// nil, with the same answers to a text where a number is meant.</para>
///
/// <para>ONE EVENT IS ENOUGH. A comparison is true of a span when it is true of one of its events; <c>!=</c> and <c>!~</c> when NO event has
/// that value. So <c>event.x != 1</c> and <c>!(event.x = 1)</c> are one question, as they are of an attribute (#74). Two conditions joined by
/// <c>&amp;&amp;</c> are each asked by themselves, and two events may meet them.</para>
///
/// <para>UNKNOWN for a span none of whose events has a value that compares, as it is for one without the attribute. A test for nil always
/// has an answer: <c>event:name = nil</c> is a span with no events.</para>
/// </summary>
public sealed class SpanMorePredicate : SpanPredicate
{
    public readonly SpanMoreField Field;

    /// <summary>
    /// What is asked of each value, as it is asked of an attribute's: an <see cref="AttributePredicate"/>, an
    /// <see cref="AttributePresencePredicate"/>, or a <see cref="RegexPredicate"/> of an attribute. Its key is the key of the events'
    /// attribute for <see cref="SpanMoreField.EventAttribute"/>, and for the others what the filter calls them.
    /// </summary>
    public readonly SpanPredicate Asked;

    private readonly string _key;
    private readonly byte[] _keyUtf8;
    private readonly bool   _decides;       // the answer to one value that is the answer for the span
    private readonly bool?  _ofNone;        // and the one for a span with no value that has an answer

    public SpanMorePredicate(SpanMoreField field, SpanPredicate asked)
    {
        Field = field;
        Asked = asked;
        switch (asked)
        {
            case AttributePredicate compared:
                (_key, _keyUtf8, _decides) = (compared.Key, compared.KeyUtf8, compared.Op != TraceQLOp.Neq);
                break;
            case RegexPredicate { Target: RegexTarget.Attribute } pattern:
                (_key, _keyUtf8, _decides) = (pattern.Key!, pattern.KeyUtf8!, !pattern.Negated);
                break;
            case AttributePresencePredicate presence:
                (_key, _keyUtf8, _decides) = (presence.Key, presence.KeyUtf8, presence.Present);
                _ofNone = !presence.Present;
                break;
            default:
                throw new ArgumentException($"A {asked.GetType().Name} is not asked of one value.", nameof(asked));
        }
    }

    /// <summary>The key of the events' attribute for <see cref="SpanMoreField.EventAttribute"/>, as UTF-8.</summary>
    internal byte[] KeyUtf8 => _keyUtf8;

    /// <summary>What it asks about, as a filter writes it.</summary>
    public string Name => Field == SpanMoreField.EventAttribute ? "event." + _key : _key;

    /// <summary>None: the attributes of an event are the event's.</summary>
    public override SpanAttributeKeys? AttributesRead => SpanAttributeKeys.None;

    internal override bool ReadsMore => true;

    public override bool? Evaluate(SpanRecord span) => Ask(span.MoreBytes);

    /// <summary>
    /// The answer of a span that has <paramref name="more"/> besides its attributes (<see cref="SpanMore"/>). One whose bytes do not read has
    /// nothing, here as on the screen.
    /// </summary>
    internal bool? Ask(ReadOnlyMemory<byte> more)
    {
        var reader = SpanMoreReader.OfThisThread;
        if (!reader.TryRead(more.Span)) return _ofNone;
        if (Field == SpanMoreField.StatusText) return reader.StatusText.IsEmpty ? _ofNone : AskText(reader.StatusText.In(more));

        bool? answer = _ofNone;
        foreach (ref readonly var e in reader.Events)
        {
            bool? one = Field == SpanMoreField.EventName ? AskText(e.Name.In(more))
                      : SpanAttributeBlob.TryFind(e.Attributes.In(more), _keyUtf8, out var value) ? AskOne(in value) : null;
            if (one == _decides) return one;
            answer ??= one;
        }
        return answer;
    }

    private bool? AskText(ReadOnlyMemory<byte> utf8)
    {
        var value = new SpanAttrValue { Kind = SpanAttrKind.Utf8String, Utf8 = utf8 };
        return AskOne(in value);
    }

    /// <summary>The answer of one value; null when it has none, as a list has none to a test for nil.</summary>
    private bool? AskOne(in SpanAttrValue value) => Asked switch
    {
        AttributePredicate compared => AttributePredicate.CompareAttr(in value, compared.Op, in compared.Value),
        RegexPredicate pattern      => pattern.Match(in value),
        _                           => value.Kind is SpanAttrKind.Null or SpanAttrKind.Other ? null : _decides,
    };
}
