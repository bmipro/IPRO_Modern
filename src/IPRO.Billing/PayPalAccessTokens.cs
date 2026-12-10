namespace IPRO.Billing;

// 630 (582's item 4): one PayPal access token per app, kept until shortly before PayPal says it expires.
// Every PayPal call used to fetch a fresh token first: the hourly reconcile asked for one per subscription,
// and every notice posted to /billing/webhook (anyone can post one) made iPro ask PayPal for a token before
// the signature check. Registered as a singleton in both apps; a service built without one (tests) keeps
// its own, so nothing is shared between test cases.
public sealed class PayPalAccessTokens
{
    // Asked again this long before PayPal's own expiry, so a token never runs out mid-request.
    internal static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    // 683 (audit 2026-11-26, X05-04): how long a caller waits for the one request that is fetching a token. The fetch
    // itself gives up sooner (PayPalBillingService.PayPalTokenTimeout), so a waiter normally leaves with that fetch's
    // token or its failure; this is the backstop for a fetch that does not come back at all.
    internal static readonly TimeSpan MostWaitForFetch = TimeSpan.FromSeconds(20);

    // X05-04: a failed fetch is remembered this long, and callers in that time get the same failure at once. Before,
    // nothing was kept, so with PayPal's token address hanging each queued request made its own try, one after
    // another: the tenth waited for nine timeouts before its own.
    internal static readonly TimeSpan RememberFailureFor = TimeSpan.FromSeconds(5);

    private sealed record Entry(string Key, string Token, DateTime RenewAtUtc);
    private sealed record Failure(string Key, System.Runtime.ExceptionServices.ExceptionDispatchInfo Error, DateTime UntilUtc);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DateTime> _utcNow;
    private volatile Entry? _entry;
    private volatile Failure? _failure;

    public PayPalAccessTokens() : this(() => DateTime.UtcNow) { }

    internal PayPalAccessTokens(Func<DateTime> utcNow) => _utcNow = utcNow;

    // key: the PayPal address and client id, so a sandbox token is never sent to live PayPal or the reverse.
    // fetch: asks PayPal for a new token; returns it with PayPal's expires_in (seconds).
    public async Task<string> GetAsync(string key, Func<Task<(string Token, int ExpiresInSeconds)>> fetch)
    {
        if (Current(key) is { } token) return token;
        ThrowRecentFailure(key);

        // X05-04: the wait has an end. It had none, so every request behind a hanging fetch hung with it.
        if (!await _gate.WaitAsync(MostWaitForFetch))
        {
            // The same kind of failure as a PayPal call that timed out, which every caller already handles.
            const string waited = "PayPal did not answer the request for an access token in time.";
            throw new TaskCanceledException(waited, new TimeoutException(waited));
        }
        try
        {
            if (Current(key) is { } fresh) return fresh;
            // The request this one waited behind failed a moment ago: the same failure, without asking PayPal again.
            ThrowRecentFailure(key);

            string newToken;
            int expiresIn;
            try
            {
                (newToken, expiresIn) = await fetch();
            }
            catch (Exception ex)
            {
                // Captured once: each queued caller throws this capture, so the stack trace does not grow per caller.
                _failure = new Failure(key, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex), _utcNow() + RememberFailureFor);
                throw;
            }
            _failure = null;
            if (string.IsNullOrEmpty(newToken)) return newToken;

            // PayPal gives about nine hours. A short or missing expires_in keeps the token for a minute at most.
            var keepFor = TimeSpan.FromSeconds(Math.Max(expiresIn, 0)) - RenewBefore;
            if (keepFor <= TimeSpan.Zero) keepFor = TimeSpan.FromSeconds(Math.Clamp(expiresIn, 0, 60));

            _entry = new Entry(key, newToken, _utcNow() + keepFor);
            return newToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    // 683 (audit 2026-11-26, B01-28): PayPal refused this token (401), so it is dropped and the next caller asks for
    // a new one; before, a revoked token was kept until its renewal time, about nine hours. Only the token that was
    // refused is dropped: if another request has already put a newer one in its place, that one stays.
    public void Invalidate(string key, string token)
    {
        var entry = _entry;
        if (entry != null && entry.Key == key && entry.Token == token)
        {
            Interlocked.CompareExchange(ref _entry, null, entry);
        }
    }

    // X05-04: the remembered failure is thrown again as it was (the same type and message), so a caller sees what
    // it would have seen had it asked PayPal itself. Kept per key, like the token.
    private void ThrowRecentFailure(string key)
    {
        var failure = _failure;
        if (failure != null && failure.Key == key && _utcNow() < failure.UntilUtc)
        {
            failure.Error.Throw();
        }
    }

    private string? Current(string key)
    {
        var entry = _entry;
        return entry != null && entry.Key == key && _utcNow() < entry.RenewAtUtc ? entry.Token : null;
    }
}
