using Npgsql;

namespace TicketBooking.Api.Common;

public static class DbExceptionExtensions
{
    /// <summary>PostgreSQL benzersizlik kısıtı (23505) ihlali mi?</summary>
    public static bool IsUniqueViolation(this DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
