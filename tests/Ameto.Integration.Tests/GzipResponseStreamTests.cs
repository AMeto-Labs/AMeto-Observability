using System.IO.Compression;
using System.IO.Pipelines;
using System.Text;
using Ameto.Core;
using Ameto.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Ameto.Integration.Tests;

/// <summary>The compressed body of an event stream: who gets one, and what is left of it when a send fails.</summary>
public sealed class GzipResponseStreamTests
{
    [Theory]
    [InlineData("gzip", true)]
    [InlineData("gzip, deflate, br, zstd", true)]
    [InlineData("br;q=1.0, GZIP;q=0.5", true)]
    [InlineData("gzip;q=0", false)]
    [InlineData("gzip;q=0.0, br", false)]
    [InlineData("br, deflate", false)]
    [InlineData("identity", false)]
    [InlineData("not a, , header;;", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Gzip_is_for_a_client_that_names_it(string? header, bool accepted) =>
        Assert.Equal(accepted, GzipResponseStream.Accepts(header is null ? StringValues.Empty : new StringValues(header)));

    /// <summary>
    /// A send that is cancelled while the client does not read loses nothing: the frames before it,
    /// its own and the terminal one after it are all read, once each and in order.
    /// </summary>
    [Fact]
    public async Task A_cancelled_send_leaves_a_stream_that_is_read_to_its_end()
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var ctx  = new DefaultHttpContext();
        ctx.Request.Headers.AcceptEncoding = "gzip";
        ctx.Features.Set<IHttpResponseBodyFeature>(new Body(pipe.Writer));

        using (var packed = GzipResponseStream.For(ctx)!)
        using (var sse = new SseJsonWriter(packed))
        {
            using var spent = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            // Nobody reads yet, so the first flush waits, and is cancelled waiting.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sse.WriteKeepaliveAsync(spent.Token));
            Task ending = sse.WriteErrorAsync("the budget is spent", CancellationToken.None);

            var read = Task.Run(async () =>
            {
                var bytes = new MemoryStream();
                await pipe.Reader.AsStream().CopyToAsync(bytes);
                return bytes.ToArray();
            });
            await ending;
            packed.Dispose();
            await pipe.Writer.CompleteAsync();
            byte[] sent = await read.WaitAsync(TimeSpan.FromSeconds(30));
            using var text = new StreamReader(new GZipStream(new MemoryStream(sent), CompressionMode.Decompress), Encoding.UTF8);
            string frames = await text.ReadToEndAsync();
            Assert.Equal(": keepalive\n\nevent: query-error\ndata: {\"error\":\"the budget is spent\"}\n\n", frames);
            // The stream is ended, not cut: it closes with the length of what was packed. The reader above does not mind.
            Assert.Equal(frames.Length, BitConverter.ToInt32(sent, sent.Length - 4));
        }
        Assert.Equal("gzip", ctx.Response.Headers.ContentEncoding.ToString());
    }

    private sealed class Body(PipeWriter writer) : IHttpResponseBodyFeature
    {
        public Stream     Stream => writer.AsStream();
        public PipeWriter Writer => writer;
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteAsync() => Task.CompletedTask;
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
