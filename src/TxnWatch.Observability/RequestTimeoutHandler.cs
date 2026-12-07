namespace TxnWatch.Observability;

/// <summary>
/// Bounds one HTTP request, response body included, independently of HttpClient's own timeout (100 s by default,
/// and owned by the Splunk sink's HttpClient, which TxnWatch doesn't configure). A request that runs out of time
/// fails with a <see cref="TimeoutException"/>; a cancellation the caller asked for stays a cancellation.
/// </summary>
internal sealed class RequestTimeoutHandler : DelegatingHandler
{
    private readonly TimeSpan timeout;

    public RequestTimeoutHandler(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, SplunkOptions.MaxRequestTimeout);
        this.timeout = timeout;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, deadline.Token);

            // HttpClient reads the body after this handler returns, under its own (100 s) timeout. HEC's answers are a
            // few bytes of JSON: read them here, inside the deadline.
            await response.Content.LoadIntoBufferAsync(deadline.Token);
            return response;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            response?.Dispose();
            var target = request.RequestUri is { IsAbsoluteUri: true } uri ? SplunkLogging.WithoutCredentials(uri, includePath: false) : "the HEC endpoint";
            throw new TimeoutException($"No answer from {target} within {timeout.TotalSeconds:0.#} s.", ex);
        }
        catch
        {
            // Any other failure (the caller's cancellation, a broken connection while reading the body): the response
            // is the caller's only if this method returns it.
            response?.Dispose();
            throw;
        }
    }
}
