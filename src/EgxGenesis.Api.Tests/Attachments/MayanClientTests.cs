using System.Net;
using System.Net.Http.Headers;
using System.Text;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api.Tests.Attachments;

/// <summary>MayanClient's own retry/error normalization (T13 findings 3 and 6).</summary>
public sealed class MayanClientTests
{
    private sealed class FreshUploadHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<byte[]> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            if (request.RequestUri!.AbsolutePath.Contains("document_upload", StringComparison.Ordinal))
                Bodies.Add(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            if (Calls == 1) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (Calls == 2)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return throttled;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":77}", Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task Upload_retries_with_fresh_multipart_content_after_401_and_429()
    {
        var handler = new FreshUploadHandler();
        using var http = new HttpClient(handler);
        var client = new MayanClient(http, new MayanOptions("http://mayan.test", "u", "p", 1, "ara+eng",
            Token: "t"));
        var bytes = Encoding.UTF8.GetBytes("%PDF-1.7\nbody");
        var id = await client.UploadAsync(1, "genesis-x", "ara+eng", "a.pdf", "application/pdf", bytes);
        Assert.Equal(77, id);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(3, handler.Bodies.Count);
        foreach (var body in handler.Bodies)
        {
            var text = Encoding.UTF8.GetString(body);
            Assert.Contains("arguments", text, StringComparison.Ordinal);
            Assert.Contains("genesis-x", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Missing_token_file_is_an_unavailable_not_a_raw_io_failure()
    {
        using var http = new HttpClient(new FreshUploadHandler());
        var client = new MayanClient(http, new MayanOptions("http://mayan.test", "u", "p", 1, "ara+eng",
            TokenFile: Path.Combine(Path.GetTempPath(), "egx-no-such-token-" + Guid.NewGuid().ToString("N"))));
        await Assert.ThrowsAnyAsync<DocumentStoreUnavailableException>(() => client.GetDocumentAsync(1));
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("reset");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("reset"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BodyFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FailingStream()) });
    }

    [Fact]
    public async Task Body_read_failure_is_normalized_to_unavailable()
    {
        using var http = new HttpClient(new BodyFailureHandler());
        var client = new MayanClient(http, new MayanOptions("http://mayan.test", "u", "p", 1, "ara+eng",
            Token: "t"));
        await Assert.ThrowsAnyAsync<DocumentStoreUnavailableException>(() => client.DownloadFileAsync(1, 2, 1024));
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StallingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) });
    }

    [Fact]
    public async Task Body_stall_after_headers_is_bounded_by_body_timeout()
    {
        using var http = new HttpClient(new StallingHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MayanClient(http, new MayanOptions("http://mayan.test", "u", "p", 1, "ara+eng",
            Token: "t", BodyTimeoutSeconds: 1));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<DocumentStoreUnavailableException>(() => client.DownloadFileAsync(1, 2, 1024));
        await Assert.ThrowsAsync<DocumentStoreUnavailableException>(() => client.GetDocumentAsync(1));
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Body timeout took {watch.Elapsed}.");
    }

    [Fact]
    public async Task Caller_cancellation_during_body_read_stays_operation_canceled()
    {
        using var http = new HttpClient(new StallingHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MayanClient(http, new MayanOptions("http://mayan.test", "u", "p", 1, "ara+eng",
            Token: "t", BodyTimeoutSeconds: 30));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.DownloadFileAsync(1, 2, 1024, cancellation.Token));
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task Download_404_is_reported_as_a_missing_file_not_a_generic_outage()
    {
        using var http = new HttpClient(new NotFoundHandler());
        var client = new MayanClient(http, new MayanOptions("http://mayan.test", "u", "p", 1, "ara+eng",
            Token: "t"));
        await Assert.ThrowsAsync<DocumentFileMissingException>(() => client.DownloadFileAsync(1, 2, 1024));
    }

    private sealed class PagedSearchHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var body = Requests.Count switch
            {
                1 => """
                     {"next":"http://mayan.test/api/v4/search/documents.DocumentSearchResult/?q=compass&page=2",
                      "results":[{"id":1,"label":"a"},{"id":2,"label":"b"}]}
                     """,
                2 => """
                     {"next":"http://mayan.test/api/v4/search/documents.DocumentSearchResult/?q=compass&page=3",
                      "results":[{"id":3,"label":"c"},{"id":4,"label":"d"}]}
                     """,
                _ => """{"next":null,"results":[{"id":5,"label":"e"}]}""",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task Search_pages_through_all_results_with_document_type_scope()
    {
        var handler = new PagedSearchHandler();
        using var http = new HttpClient(handler);
        var client = new MayanClient(http, new MayanOptions("http://mayan.test", "u", "p", 1, "ara+eng",
            Token: "t"));
        var hits = await client.SearchAsync("compass", 10, 42);
        Assert.Equal([1L, 2L, 3L, 4L, 5L], hits.Select(hit => hit.DocumentId).ToArray());
        Assert.Equal(3, handler.Requests.Count);
        var first = handler.Requests[0].Query;
        Assert.Contains("q=compass", first, StringComparison.Ordinal);
        Assert.Contains("document_type__id=42", first, StringComparison.Ordinal);
        Assert.Contains("_match_all=yes", first, StringComparison.Ordinal);
        Assert.Contains("page_size=10", first, StringComparison.Ordinal);
        Assert.Contains("page=2", handler.Requests[1].Query, StringComparison.Ordinal);
        Assert.Contains("page=3", handler.Requests[2].Query, StringComparison.Ordinal);
    }
}
