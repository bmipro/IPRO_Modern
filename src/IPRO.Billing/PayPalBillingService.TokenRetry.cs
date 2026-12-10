using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;

namespace IPRO.Billing;

// 683 (audit 2026-11-26, B01-28): a PayPal token that PayPal refuses (401) is dropped and asked for again, once.
// The shared token (PayPalAccessTokens) was kept until shortly before the expiry PayPal gave when it was issued,
// whatever PayPal later said of it, so a token PayPal revoked failed every checkout, cancel and notice check for
// hours, until it ran out or the app restarted. Every call that sends the token uses CreatePayPalClient: on a 401
// the token it sent is dropped (only if it is still the cached one), a new one is fetched, and the same request is
// sent again, once. A 401 means PayPal did not act on the request, so sending it again cannot do anything twice.
public partial class PayPalBillingService
{
    // The cache key: the PayPal address and client id, so a sandbox token is never sent to live PayPal or the reverse.
    private string PayPalTokenKey => $"{_settings.BaseUrl}|{_settings.ClientId?.Trim()}";

    // 683 (audit 2026-11-26, X05-02): how long one PayPal call may take. There was only HttpClient's own 100 seconds,
    // so with PayPal accepting connections and answering slowly the hourly job's one-question-per-subscription run
    // lasted hours, and a checkout or a notice check held its request for over a minute and a half. Every call made
    // with CreatePayPalClient is timed here, each attempt on its own; the token request has its own, shorter time.
    internal static readonly TimeSpan PayPalCallTimeout = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan PayPalTokenTimeout = TimeSpan.FromSeconds(15);

    // The time one call gets, as this service reads it (a test shortens it).
    internal TimeSpan CallTimeout { get; init; } = PayPalCallTimeout;
    internal TimeSpan TokenTimeout { get; init; } = PayPalTokenTimeout;

    private HttpClient CreatePayPalClient() =>
        new(new RefusedTokenRetryHandler(this, _httpClientFactory.CreateClient()), disposeHandler: true)
        {
            // Each attempt is timed in the handler below (X05-02), not by this outer client.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };

    // X05-02: sends one request with an end to the wait. A call that runs out of time fails the way HttpClient's own
    // timeout always has (a TaskCanceledException holding a TimeoutException), which is what every caller already
    // met after 100 seconds; a request the caller itself cancelled is passed on untouched. Nothing is sent again.
    private static async Task<HttpResponseMessage> SendWithTimeoutAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> send, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        try
        {
            return await send(timer.Token);
        }
        catch (OperationCanceledException ex) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var message = $"PayPal did not answer within {timeout.TotalSeconds:0} seconds.";
            throw new TaskCanceledException(message, new TimeoutException(message, ex));
        }
    }

    private sealed class RefusedTokenRetryHandler : HttpMessageHandler
    {
        private readonly PayPalBillingService _service;
        private readonly HttpClient _inner;

        public RefusedTokenRetryHandler(PayPalBillingService service, HttpClient inner)
        {
            _service = service;
            _inner = inner;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // A request message can be sent once only, so each attempt sends a copy with the body read once here.
            var body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var sentToken = request.Headers.Authorization is { Scheme: "Bearer" } bearer ? bearer.Parameter : null;

            var response = await SendWithTimeoutAsync(
                token => _inner.SendAsync(Copy(request, body, sentToken), token), _service.CallTimeout, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized || string.IsNullOrEmpty(sentToken))
            {
                return response;
            }

            response.Dispose();
            _service._accessTokens.Invalidate(_service.PayPalTokenKey, sentToken);
            var freshToken = await _service.GetPayPalAccessTokenAsync();
            _service._logger.LogWarning(
                "PayPal refused the access token (401) for {Method} {Path}; a new token was fetched and the request sent once more.",
                request.Method, request.RequestUri?.AbsolutePath);
            return await SendWithTimeoutAsync(
                token => _inner.SendAsync(Copy(request, body, freshToken), token), _service.CallTimeout, cancellationToken);
        }

        private static HttpRequestMessage Copy(HttpRequestMessage request, byte[]? body, string? bearerToken)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy
            };
            foreach (var header in request.Headers)
            {
                if (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase)) continue;
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            copy.Headers.Authorization = string.IsNullOrEmpty(bearerToken)
                ? request.Headers.Authorization
                : new AuthenticationHeaderValue("Bearer", bearerToken);

            if (body != null && request.Content != null)
            {
                copy.Content = new ByteArrayContent(body);
                foreach (var header in request.Content.Headers)
                {
                    if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
            return copy;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
