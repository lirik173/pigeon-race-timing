using Npgsql;

namespace PigeonClub.Api;

/// <summary>
/// A database that is down or restarting answers <c>503</c> with <c>Retry-After</c> instead of a bare 500
/// (red team P2): senders retry anyway, and monitoring can tell an outage from a bug.
/// </summary>
internal static class StoreUnavailable
{
    private const int RetryAfterSeconds = 2;

    // Postgres "operator intervention" states sent while the server shuts down or starts up.
    private static readonly HashSet<string> ShutdownStates = ["57P01", "57P02", "57P03"];

    public static void UseStoreUnavailableAs503(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (Exception ex) when (IsOutage(ex) && !context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await context.Response.WriteAsJsonAsync(new { status = "db_unavailable" });
            }
        });

    private static bool IsOutage(Exception ex) =>
        ex is NpgsqlException { IsTransient: true } || ex is PostgresException pg && ShutdownStates.Contains(pg.SqlState);
}
