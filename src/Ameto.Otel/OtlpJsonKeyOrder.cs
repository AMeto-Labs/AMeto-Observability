using System.Text.Json;

namespace Ameto.Otel;

/// <summary>
/// A KeyValue whose <c>value</c> is written before its <c>key</c> (#138): legal JSON, where the order of an object's
/// members means nothing, though no encoder by the specification writes it. Both streaming parsers read a pair in one
/// pass and write its key first — it decides what the value is: a service name, a promoted span attribute — so a value
/// that came first was skipped and the pair stored with nil; the resource's <c>service.name</c> among them.
///
/// <para>The key is looked for ahead, on a COPY of the reader — a struct over the whole body, so a checkpoint, as the
/// parsers take one for a <c>resource</c> after its scopes — and the value is then read from where it stands. The caller
/// asks ONCE PER PAIR: a pair of many values and no key, asked at each of them, would be walked to its end each time.</para>
///
/// <para>The look-ahead skips the value, and the value's own pairs may be written the same way, so a body is walked once
/// more for each level its pairs nest. A pair inside a pair is four levels of JSON and the reader takes 64
/// (<see cref="JsonReaderOptions.MaxDepth"/>): some fifteen more walks at the very worst, and none for a body in order.</para>
/// </summary>
internal static class OtlpJsonKeyOrder
{
    /// <summary>Test hook: look-aheads run on this thread — one per pair at most, and none for a pair whose key comes first.</summary>
    [ThreadStatic] internal static int LookAheadsForTest;

    /// <summary>
    /// With <paramref name="peek"/> — the caller's COPY of its reader — on a pair's <c>value</c> property: moves it to the
    /// first <c>key</c> after that value which is a string, and returns true; false, the copy spent, when there is none.
    /// </summary>
    internal static bool ToKeyPastValue(ref Utf8JsonReader peek)
    {
        LookAheadsForTest++;
        peek.Skip();
        while (peek.Read() && peek.TokenType != JsonTokenType.EndObject)
        {
            if (peek.TokenType != JsonTokenType.PropertyName) { peek.Skip(); continue; }
            if (!JsonStringText.NameIs(ref peek, "key"u8)) { peek.Skip(); continue; }
            peek.Read();
            if (peek.TokenType == JsonTokenType.String) return true;
            peek.Skip();
        }
        return false;
    }
}
