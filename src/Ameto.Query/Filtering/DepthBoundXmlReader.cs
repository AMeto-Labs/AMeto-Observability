using System.Xml;

namespace Ameto.Query.Filtering;

/// <summary>
/// The XML of a property, its elements at most <see cref="MaxDepth"/> inside one another: a document nested further is
/// refused as one that is not well formed is, with an <see cref="XmlException"/>. The bound is the one a property's own
/// maps and arrays have. Passes everything else on to the reader it wraps.
///
/// <para>A wrapper, as <see cref="XmlReaderSettings"/> has no such setting and the tree is built by a library that reads
/// to the end. What the settings do have: white space between elements is left out, as <c>XDocument.Parse</c> leaves it,
/// and a DTD is passed over, so a document with a DOCTYPE is read and no entity of its own is expanded. A line break or a
/// byte order mark before the document is left out too: a declaration after either would otherwise be a mistake in it.</para>
/// </summary>
internal sealed class DepthBoundXmlReader(string xml) : XmlReader
{
    /// <summary>The most elements a document may have inside one another, the root included.</summary>
    internal const int MaxDepth = Ameto.Core.Serialization.LogEventSerializer.MaxValueNesting;

    private static readonly XmlReaderSettings _settings = new() { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Ignore };

    private readonly XmlReader _reader = Create(new StringReader(xml[Start(xml)..]), _settings);

    private static int Start(string xml) => Math.Max(xml.AsSpan().IndexOfAnyExcept(" \t\r\n\uFEFF"), 0);

    /// <summary>Whether a text may be a document: finding out by exception that it is none costs more than reading one.</summary>
    internal static bool MayBeXml(string text) => text.Length > 0 && text[Start(text)] == '<';

    public override bool Read()
    {
        if (!_reader.Read()) return false;
        if (_reader.NodeType == XmlNodeType.Element && _reader.Depth >= MaxDepth)
            throw new XmlException($"The elements are nested more than {MaxDepth} deep.");
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _reader.Dispose();
        base.Dispose(disposing);
    }

    public override XmlNodeType  NodeType       => _reader.NodeType;
    public override string       LocalName      => _reader.LocalName;
    public override string       NamespaceURI   => _reader.NamespaceURI;
    public override string       Prefix         => _reader.Prefix;
    public override string       Value          => _reader.Value;
    public override int          Depth          => _reader.Depth;
    public override string       BaseURI        => _reader.BaseURI;
    public override bool         IsEmptyElement => _reader.IsEmptyElement;
    public override int          AttributeCount => _reader.AttributeCount;
    public override bool         EOF            => _reader.EOF;
    public override ReadState    ReadState      => _reader.ReadState;
    public override XmlNameTable NameTable      => _reader.NameTable;

    public override string? GetAttribute(string name)                       => _reader.GetAttribute(name);
    public override string? GetAttribute(string name, string? namespaceURI) => _reader.GetAttribute(name, namespaceURI);
    public override string  GetAttribute(int i)                             => _reader.GetAttribute(i);
    public override bool    MoveToAttribute(string name)                    => _reader.MoveToAttribute(name);
    public override bool    MoveToAttribute(string name, string? ns)        => _reader.MoveToAttribute(name, ns);
    public override bool    MoveToElement()                                 => _reader.MoveToElement();
    public override bool    MoveToFirstAttribute()                          => _reader.MoveToFirstAttribute();
    public override bool    MoveToNextAttribute()                           => _reader.MoveToNextAttribute();
    public override bool    ReadAttributeValue()                            => _reader.ReadAttributeValue();
    public override string? LookupNamespace(string prefix)                  => _reader.LookupNamespace(prefix);
    public override void    ResolveEntity()                                 => _reader.ResolveEntity();
}
