using System.Net;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>The bound on one HEC request: what keeps a hung Splunk from holding the sink's loop and the shutdown flush.</summary>
public sealed class RequestTimeoutHandlerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task ARequestWithNoAnswer_FailsWithATimeout_AfterTheTimeout()
    {
        using var invoker = Invoker(new Responder((_, ct) => Hang<HttpResponseMessage>(ct)));
        using var request = Request();

        var started = DateTime.UtcNow;
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => invoker.SendAsync(request, TestContext.Current.CancellationToken));

        Assert.InRange(DateTime.UtcNow - started, Timeout - TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(10));
        Assert.Contains("https://127.0.0.1:8088", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("services/collector", ex.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task TheTimeoutMessage_NeverShowsCredentialsInTheUrl()
    {
        using var invoker = Invoker(new Responder((_, ct) => Hang<HttpResponseMessage>(ct)));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://someone:secret@127.0.0.1:8088/services/collector/event");

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => invoker.SendAsync(request, TestContext.Current.CancellationToken));

        Assert.Contains("https://127.0.0.1:8088", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("someone", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AResponseThatFailsWhileItsBodyIsRead_IsDisposed_AndTheFailureKept()
    {
        var response = new TrackedResponse { Content = new BrokenContent() };
        using var invoker = Invoker(new Responder((_, _) => Task.FromResult<HttpResponseMessage>(response)));
        using var request = Request();

        // HttpContent wraps the broken read in an HttpRequestException: an ordinary failed batch for the sink.
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => invoker.SendAsync(request, TestContext.Current.CancellationToken));

        Assert.IsType<IOException>(ex.InnerException);
        Assert.True(response.IsDisposed);
    }

    [Fact]
    public async Task AResponseBodyThatNeverEnds_IsInsideTheTimeoutToo()
    {
        using var invoker = Invoker(new Responder((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new HangingContent() })));
        using var request = Request();

        await Assert.ThrowsAsync<TimeoutException>(() => invoker.SendAsync(request, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ACancellationTheCallerAskedFor_StaysACancellation()
    {
        using var invoker = Invoker(new Responder((_, ct) => Hang<HttpResponseMessage>(ct)), TimeSpan.FromMinutes(1));
        using var request = Request();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        caller.CancelAfter(TimeSpan.FromMilliseconds(100));

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoker.SendAsync(request, caller.Token));

        Assert.IsNotType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task AnAnswerInTime_IsReturned_WithItsBodyAlreadyRead()
    {
        using var invoker = Invoker(new Responder((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"text":"Success","code":0}""") })));
        using var request = Request();

        using var response = await invoker.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Success", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public void ATimeoutThatIsNotPositive_OrAbove100Seconds_IsRefused(int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new RequestTimeoutHandler(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void TheSinkHandler_WrapsTheTlsHandler_AndCapsItsConnectTimeout()
    {
        using var shortOne = SplunkLogging.CreateSinkHandler(null, TimeSpan.FromSeconds(2));
        using var longOne = SplunkLogging.CreateSinkHandler(null, TimeSpan.FromSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(2), InnerOf(shortOne).ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), InnerOf(longOne).ConnectTimeout);
    }

    private static SocketsHttpHandler InnerOf(HttpMessageHandler handler) =>
        Assert.IsType<SocketsHttpHandler>(Assert.IsType<RequestTimeoutHandler>(handler).InnerHandler);

    private static HttpMessageInvoker Invoker(HttpMessageHandler inner, TimeSpan? timeout = null) =>
        new(new RequestTimeoutHandler(timeout ?? Timeout) { InnerHandler = inner });

    private static HttpRequestMessage Request() => new(HttpMethod.Post, "https://127.0.0.1:8088/services/collector/event");

    private static async Task<T> Hang<T>(CancellationToken cancellationToken)
    {
        await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    private sealed class Responder(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class TrackedResponse() : HttpResponseMessage(HttpStatusCode.OK)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Headers arrive, then the connection breaks inside the body.</summary>
    private sealed class BrokenContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new IOException("The connection was reset"));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Headers arrive, the body never does: what a half-dead proxy can look like.</summary>
    private sealed class HangingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            Hang<bool>(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
