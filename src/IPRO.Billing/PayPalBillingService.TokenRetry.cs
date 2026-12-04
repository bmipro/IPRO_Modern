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

    private HttpClient CreatePayPalClient() =>
        new(new RefusedTokenRetryHandler(this, _httpClientFactory.CreateClient()), disposeHandler: true)
        {
            // Each attempt is timed by the factory's own client, as every call was before.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };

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

            var response = await _inner.SendAsync(Copy(request, body, sentToken), cancellationToken);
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
            return await _inner.SendAsync(Copy(request, body, freshToken), cancellationToken);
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
