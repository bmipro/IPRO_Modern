using System.Threading.Channels;
using IPRO.DataAccess;
using IPRO.Entities;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W07-06): where a public page hands its page view, so the page does not wait for the row.
public interface IPageViewQueue
{
    // Takes the view to be written later. False when it was not taken (the queue is full): the view is dropped,
    // the page is never held up.
    bool TryQueue(WebsitePageView view);
}

// 683 (audit 2026-11-26, W07-06). Every view of an adviser's public page wrote its WebsitePageViews row INSIDE the
// request, before the page was drawn: the visitor waited for an insert that is nothing to them, on the busiest
// path of the product. PublicWebsiteController now builds the row and hands it here; this service writes the rows
// after the answer, a few at a time, each write with a database context of its own (the request's context is gone
// by then).
//
// What can be lost, and only ever a count, never a page:
//   - views still waiting when the app stops are written in the few seconds a stopping app has; the rest are lost;
//   - past Capacity waiting views (the database is slow or down) new ones are dropped, and the number is logged;
//   - a row the database refuses (its website was deleted a moment ago) is dropped alone, not with its batch.
// Nothing here can fail a request, and nothing here may stop the app: every failure ends in a log line.
public sealed class PageViewWriter : BackgroundService, IPageViewQueue
{
    public const int Capacity = 5000;
    public const int MostPerWrite = 200;
    private static readonly TimeSpan LastWriteWithin = TimeSpan.FromSeconds(5);

    // Bounded, and a full queue refuses the newest view (TryWrite answers false): a writer never waits.
    private readonly Channel<WebsitePageView> _queue = Channel.CreateBounded<WebsitePageView>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PageViewWriter> _logger;
    private long _dropped;

    public PageViewWriter(IServiceScopeFactory scopes, ILogger<PageViewWriter> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public bool TryQueue(WebsitePageView view)
    {
        if (_queue.Writer.TryWrite(view)) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<WebsitePageView>(MostPerWrite);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await _queue.Reader.WaitToReadAsync(stoppingToken)) break;
                batch.Clear();
                while (batch.Count < MostPerWrite && _queue.Reader.TryRead(out var view)) batch.Add(view);
                await WriteAsync(batch, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // WriteAsync logs its own failures; this is for anything else, so the loop (and the app) goes on.
                _logger.LogWarning(ex, "Public website analytics: the page-view writer met an error and goes on.");
            }
        }

        // The app is stopping: what is still waiting gets one short try.
        try
        {
            batch.Clear();
            while (batch.Count < MostPerWrite && _queue.Reader.TryRead(out var left)) batch.Add(left);
            if (batch.Count > 0)
            {
                using var last = new CancellationTokenSource(LastWriteWithin);
                await WriteAsync(batch, last.Token);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Public website analytics: the last page views before the stop were not recorded.");
        }
    }

    // Writes the rows in one statement batch. Public so a test can write what it queued without the service running.
    public async Task WriteAsync(IReadOnlyList<WebsitePageView> views, CancellationToken cancel)
    {
        if (views.Count == 0) return;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IPRODbContext>();
            try
            {
                db.WebsitePageViews.AddRange(views);
                await db.SaveChangesAsync(cancel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && views.Count > 1)
            {
                // One row the database refuses fails the whole batch. Each row again on its own, so only that
                // one is lost; three refusals in a row mean the database is the trouble, and the rest are left.
                db.ChangeTracker.Clear();
                var lost = 0;
                var inARow = 0;
                Exception lastError = ex;
                for (var i = 0; i < views.Count; i++)
                {
                    if (inARow >= 3)
                    {
                        lost += views.Count - i;
                        break;
                    }
                    try
                    {
                        db.WebsitePageViews.Add(views[i]);
                        await db.SaveChangesAsync(cancel);
                        db.ChangeTracker.Clear();
                        inARow = 0;
                    }
                    catch (Exception one) when (one is not OperationCanceledException)
                    {
                        db.ChangeTracker.Clear();
                        lost++;
                        inARow++;
                        lastError = one;
                    }
                }
                if (lost > 0)
                    _logger.LogWarning(lastError, "Public website analytics could not record {Lost} of {Count} page view(s).", lost, views.Count);
            }

            var dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0)
                _logger.LogWarning("Public website analytics: {Dropped} page view(s) were not recorded because {Capacity} were already waiting to be written.", dropped, Capacity);
        }
        catch (OperationCanceledException)
        {
            // The app is stopping: these views are not recorded.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Public website analytics could not record {Count} page view(s).", views.Count);
        }
    }
}
