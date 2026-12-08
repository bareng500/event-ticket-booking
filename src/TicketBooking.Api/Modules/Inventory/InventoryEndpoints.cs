namespace TicketBooking.Api.Modules.Inventory;

public static class InventoryEndpoints
{
    public static IEndpointRouteBuilder MapInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/events/{eventId:guid}/seats", async (
                Guid eventId,
                SeatStatus? status,
                SeatInventoryService inventory,
                CancellationToken ct) =>
                TypedResults.Ok(await inventory.GetSeatMapAsync(eventId, status, ct)))
            .WithTags("Seat Inventory")
            .WithSummary("Koltuk haritası (isteğe bağlı ?status=Available|Held|Sold filtresi)");

        return app;
    }
}
