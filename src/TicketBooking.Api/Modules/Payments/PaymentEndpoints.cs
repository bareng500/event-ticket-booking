using Microsoft.AspNetCore.Mvc;

namespace TicketBooking.Api.Modules.Payments;

public static class PaymentEndpoints
{
    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/bookings/{bookingId:guid}/payment", async (
                Guid bookingId,
                PayBookingRequest request,
                [FromHeader(Name = IdempotencyMiddleware.HeaderName)] string idempotencyKey,
                PaymentService payments,
                CancellationToken ct) =>
                TypedResults.Ok(await payments.PayAsync(bookingId, request, ct)))
            .WithIdempotency()
            .WithTags("Payments")
            .WithSummary("Rezervasyonu öder; başarılıysa biletleri keser")
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return app;
    }
}
