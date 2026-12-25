namespace Ameto.Columnar;

/// <summary>What a row of a page holds under a property's name, as the page's columns show it.</summary>
public enum PageValueKind : byte
{
    /// <summary>The row's properties do not have the name at the top level of their map.</summary>
    Absent = 0,

    /// <summary>
    /// The name is there, or may be, with something the columns do not hand out as one value: a
    /// list, a nested map, a number spelled in more bytes than it needs, a float of four bytes, the
    /// name twice, or a row whose properties the page keeps whole. Whoever needs to know builds
    /// the row.
    /// </summary>
    Other = 1,

    /// <summary>An integer that fits a <see cref="long"/>.</summary>
    Integer = 2,

    /// <summary>A 64-bit float; the value handed out is its bits.</summary>
    Double = 3,

    /// <summary>The name is there and its value is nil.</summary>
    Nil = 4,

    /// <summary>The bool false.</summary>
    False = 5,

    /// <summary>The bool true.</summary>
    True = 6,

    /// <summary>Text; the value handed out is the slot of the <c>PageText</c> it is kept at.</summary>
    Text = 7,
}
