using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace IPRO.DataAccess;

// 683 (audit 2026-11-26, DRV-1): opening the context's connection by hand. Since MySqlConnector 2.5 a connection
// that met a network error is left Broken, not Closed, and the driver refuses to open it again until it has been
// closed ("Cannot Open when State is Broken"). EF's own OpenConnectionAsync closes a broken connection first; the
// hand-written "if it is not open, open it" in the dump, the start-up guards, the seed lock, the erasers and the
// file-reference check did not, so the first maintenance step after a network blip failed where a retry on a
// fresh connection would have worked. One place now does what EF does.
public static class ConnectionReopen
{
    public static async Task OpenAsync(DbConnection connection, CancellationToken ct = default)
    {
        if (connection.State == ConnectionState.Open) return;
        if (connection.State != ConnectionState.Closed) await connection.CloseAsync();
        await connection.OpenAsync(ct);
    }

    public static void Open(DbConnection connection)
    {
        if (connection.State == ConnectionState.Open) return;
        if (connection.State != ConnectionState.Closed) connection.Close();
        connection.Open();
    }
}
