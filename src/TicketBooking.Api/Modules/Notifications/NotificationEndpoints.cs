namespace TicketBooking.Api.Modules.Notifications;

public sealed record NotificationResponse(
    Guid Id,
    Guid BookingId,
    string Type,
    string Channel,
    string Recipient,
    string Subject,
    string Body,
    DateTimeOffset SentAt);

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/notifications", async (string? email, AppDbContext db, CancellationToken ct) =>
            {
                var query = db.Notifications.AsNoTracking();
                if (!string.IsNullOrWhiteSpace(email))
                {
                    var normalized = email.Trim().ToLowerInvariant();
                    query = query.Where(n => n.Recipient == normalized);
                }

                var notifications = await query
                    .OrderByDescending(n => n.SentAt)
                    .Take(100)
                    .Select(n => new NotificationResponse(
                        n.Id, n.BookingId, n.Type, n.Channel, n.Recipient, n.Subject, n.Body, n.SentAt))
                    .ToListAsync(ct);

                return TypedResults.Ok(notifications);
            })
            .WithTags("Notifications")
            .WithSummary("Gönderilen bildirimler (isteğe bağlı ?email= filtresi)");

        return app;
    }
}
