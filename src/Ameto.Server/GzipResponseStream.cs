using System.IO.Compression;
using System.IO.Pipelines;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Ameto.Server;

/// <summary>
/// The body of an event stream, compressed for a client that takes gzip. Each flush puts what was
/// written so far on the wire as a whole the client can read, so rows arrive when they are sent and
/// not when the response ends. Rows repeat their names and templates: a page of them is about a
/// tenth of its size, which is what a client far from the server waits for.
///
/// <para>Packed bytes go into the response's own buffer at once, and only the flush after them can
/// be cancelled or can wait. A gzip stream with a piece missing cannot be read past it, so a send
/// that fails half-way must not lose one: if the connection survived it, the terminal frame still
/// has to be read after it.</para>
/// </summary>
internal sealed class GzipResponseStream : Stream
{
    private readonly PipeWriter _response;
    private readonly GZipStream _gzip;

    private GzipResponseStream(PipeWriter response)
    {
        _response = response;
        _gzip     = new GZipStream(new Sink(response), CompressionLevel.Fastest);
    }

    /// <summary>
    /// The compressed body for this request, its headers set, or null for a client that did not ask
    /// for gzip. Called before the response starts; disposed after its last frame.
    /// </summary>
    public static GzipResponseStream? For(HttpContext ctx)
    {
        ctx.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
        if (!Accepts(ctx.Request.Headers.AcceptEncoding)) return null;
        ctx.Response.Headers.ContentEncoding = "gzip";
        return new GzipResponseStream(ctx.Response.BodyWriter);
    }

    /// <summary>Whether gzip is named and not refused (<c>gzip;q=0</c>).</summary>
    internal static bool Accepts(StringValues acceptEncoding)
    {
        if (!StringWithQualityHeaderValue.TryParseList(acceptEncoding, out var codings)) return false;
        foreach (var coding in codings)
            if (coding.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase)) return coding.Quality is not 0;
        return false;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _gzip.Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        _gzip.Flush();
        await _response.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Write(ReadOnlySpan<byte> buffer)              => _gzip.Write(buffer);
    public override void Write(byte[] buffer, int offset, int count)   => _gzip.Write(buffer, offset, count);

    /// <summary>Ends the gzip stream in the response's buffer; the server sends it as it completes the response.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _gzip.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead  => false;
    public override bool CanSeek  => false;
    public override bool CanWrite => true;
    public override long Length   => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush()                                       => throw new NotSupportedException("The response is flushed asynchronously.");
    public override int  Read(byte[] buffer, int offset, int count)    => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin)          => throw new NotSupportedException();
    public override void SetLength(long value)                         => throw new NotSupportedException();

    /// <summary>Takes the packed bytes into the response's buffer. Never waits; its flush is the owner's to do.</summary>
    private sealed class Sink(PipeWriter response) : Stream
    {
        public override void Write(ReadOnlySpan<byte> buffer)            => System.Buffers.BuffersExtensions.Write(response, buffer);
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Flush() { }

        public override bool CanRead  => false;
        public override bool CanSeek  => false;
        public override bool CanWrite => true;
        public override long Length   => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int  Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin)       => throw new NotSupportedException();
        public override void SetLength(long value)                      => throw new NotSupportedException();
    }
}
