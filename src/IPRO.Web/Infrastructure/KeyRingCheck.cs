using System.Security.Cryptography;
using Azure.Core;
using Azure.Security.KeyVault.Keys.Cryptography;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace IPRO.Web.Infrastructure;

// TODO 714 (1) (2026-12-03): the vault reader used Azure's default policy, which waits up to 100 seconds for each
// try, so one slow answer at start-up could hold a sign-in for minutes. Short tries, a few more of them.
public static class KeyVaultRetry
{
    public static CryptographyClientOptions Options()
    {
        var options = new CryptographyClientOptions();
        options.Retry.Mode = RetryMode.Exponential;
        options.Retry.MaxRetries = 5;
        options.Retry.Delay = TimeSpan.FromSeconds(1);
        options.Retry.MaxDelay = TimeSpan.FromSeconds(10);
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(10);
        return options;
    }
}

public sealed record KeyCheckFailure(Guid KeyId, bool NotReached, string Reason);

public sealed record KeyCheckReport(int Opened, IReadOnlyList<KeyCheckFailure> Failures)
{
    public bool AllOpen => Failures.Count == 0;
}

// TODO 714 (2) (2026-12-03): a key in the ring that cannot be opened (the vault refuses it, the key was made with
// another vault key, the file is damaged) showed only when an adviser's two-step code or Google token needed it.
// About 30 seconds after start this opens every key that is not revoked and logs an Error naming each one that does
// not open, and whether the vault or the network simply did not answer (KeyRingReach). It tries again a few times,
// like KeyRingLockService. It never stops the app: every failure is logged and the app keeps running.
public sealed class KeyRingCheckService : BackgroundService
{
    public static readonly TimeSpan FirstCheckAfter = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(5);
    public const int Tries = 4;

    private readonly IServiceProvider _services;
    private readonly ILogger<KeyRingCheckService> _logger;

    public KeyRingCheckService(IServiceProvider services, ILogger<KeyRingCheckService> logger)
    {
        _services = services;
        _logger = logger;
    }

    public KeyCheckReport CheckNow()
    {
        var keys = _services.GetRequiredService<IKeyManager>();
        var opened = 0;
        var failures = new List<KeyCheckFailure>();
        foreach (var key in keys.GetAllKeys())
        {
            if (key.IsRevoked) continue;
            try
            {
                _ = key.Descriptor;
                opened++;
            }
            catch (Exception ex)
            {
                var notReached = KeyRingReach.NotReached(ex as CryptographicException ?? new CryptographicException(ex.Message, ex));
                failures.Add(new KeyCheckFailure(key.KeyId, notReached, ex.GetType().Name + ": " + ex.Message));
            }
        }
        return new KeyCheckReport(opened, failures);
    }

    // Logs what a check found; true when there is nothing left to try again for.
    public bool Report(KeyCheckReport report, int attempt)
    {
        if (report.AllOpen)
        {
            Console.WriteLine($"[KeyRing] check: all {report.Opened} key(s) open.");
            return true;
        }
        foreach (var failure in report.Failures)
        {
            _logger.LogError(
                "714: key {KeyId} in the key ring does not open (vault or network did not answer: {NotReached}; try {Attempt} of {Tries}). " +
                "Two-step codes and Google tokens sealed with it fail until it does. {Reason}",
                failure.KeyId, failure.NotReached, attempt, Tries, failure.Reason);
        }
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (var attempt = 1; attempt <= Tries; attempt++)
        {
            try
            {
                await Task.Delay(attempt == 1 ? FirstCheckAfter : RetryEvery, stoppingToken);
                if (Report(CheckNow(), attempt)) return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "714: the key ring could not be read for its check (try {Attempt} of {Tries})", attempt, Tries);
            }
        }
    }
}
