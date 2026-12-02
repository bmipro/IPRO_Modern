using System.Security.Cryptography;

namespace IPRO.Utility;

// 683 (audit 2026-11-26, KEY-3): when something sealed with the key ring (a two-step secret, a Google token)
// cannot be opened, Data Protection gives every caller the same CryptographicException, and the callers
// read all of them as "the keys are gone". Two different things arrive that way:
//   - the key is not in the ring, or the stored value is damaged: nothing will ever open it. The exception
//     has nothing inside it, or another CryptographicException, or a FormatException (not a sealed value);
//   - Key Vault, the app's Azure identity, storage or the network did not answer when the key was opened:
//     the value is fine and opens again later (after a restart, if the framework has remembered the
//     failure for that key). Data Protection wraps what went wrong, so the cause is inside the exception.
// This tells the second from the first, so a caller can say "try later" and not act as if the keys were gone.
// By type name for the Azure types, so this project needs no Azure reference for it.
public static class KeyRingReach
{
    public static bool NotReached(CryptographicException exception) => Inside(exception.InnerException, 0);

    private static bool Inside(Exception? cause, int depth)
    {
        if (cause == null || depth > 8) return false;
        if (cause is AggregateException many)
        {
            foreach (var one in many.InnerExceptions)
                if (Inside(one, depth + 1)) return true;
            return false;
        }
        if (IsRefusal(cause)) return false;
        if (IsNoAnswer(cause)) return true;
        return Inside(cause.InnerException, depth + 1);
    }

    // Key Vault DID answer, and said no: 403 (the app's access was taken away, or the key is disabled) or 404
    // (the key was deleted). That is "gone" until somebody puts it right, not "no answer": a caller that
    // waited for it would wait for ever. The status is read by name, as the type is (no Azure reference here).
    private static bool IsRefusal(Exception cause)
    {
        if (cause.GetType().FullName != "Azure.RequestFailedException") return false;
        return cause.GetType().GetProperty("Status")?.GetValue(cause) is int status && (status == 403 || status == 404);
    }

    private static bool IsNoAnswer(Exception cause) =>
        cause is System.Net.Http.HttpRequestException
            or System.Net.Sockets.SocketException
            or System.IO.IOException
            or TimeoutException
            or OperationCanceledException
        || (cause.GetType().FullName ?? string.Empty).StartsWith("Azure.", StringComparison.Ordinal);
}
