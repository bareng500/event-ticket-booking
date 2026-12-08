using Microsoft.AspNetCore.Mvc;

namespace TicketBooking.Api.Modules.Events;

public static class EventEndpoints
{
    public static IEndpointRouteBuilder MapEventEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/events").WithTags("Events");

        group.MapGet("/", async (EventService events, CancellationToken ct) =>
                TypedResults.Ok(await events.ListAsync(ct)))
            .WithSummary("Etkinlikleri ve koltuk doluluk özetini listeler");

        group.MapGet("/{eventId:guid}", async (Guid eventId, EventService events, CancellationToken ct) =>
                TypedResults.Ok(await events.GetAsync(eventId, ct)))
            .WithSummary("Etkinlik detayı");

        group.MapPost("/", async (
                CreateEventRequest request,
                [FromHeader(Name = IdempotencyMiddleware.HeaderName)] string? idempotencyKey,
                EventService events,
                CancellationToken ct) =>
            {
                var created = await events.CreateAsync(request, ct);
                return TypedResults.Created($"/api/events/{created.Id}", created);
            })
            .WithIdempotency(required: false)
            .WithSummary("Etkinlik ve koltuk envanterini oluşturur (yönetici)")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        return app;
    }
}
