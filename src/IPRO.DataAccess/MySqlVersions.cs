using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 683 (audit 2026-11-26, W10-03).
//
// The MySQL version the SQL is written for, as one constant for the portal, SuperAdmin, the design-time factory and
// the tests. Pomelo only compares this number with fixed thresholds to decide which SQL forms it may use; 8.0.36 is
// above every threshold it knows, so the local server (8.0.44) and production (8.4) get the same SQL as before.
//
// It must never be HIGHER than the oldest server in use, and it is not found by asking the server:
// ServerVersion.AutoDetect opens a connection of its own each time it runs, and where it stood (inside the
// AddDbContext lambda) it ran for every request scope.
public static class MySqlVersions
{
    public static readonly ServerVersion Assumed = new MySqlServerVersion(new System.Version(8, 0, 36));
}
