using System.Globalization;
using System.Text.Json;

namespace TicketBooking.Api.Modules.Notifications;

/// <summary>
/// Outbox'taki rezervasyon olaylarından e-posta bildirimi üretir.
/// İdempotent tüketici: aynı outbox mesajı ikinci kez gelirse (en-az-bir-kez teslim) yeni bildirim oluşturmaz.
/// </summary>
public sealed class NotificationOutboxHandler(AppDbContext db, INotificationSender sender, TimeProvider clock) : IOutboxMessageHandler
{
    private static readonly HashSet<string> SupportedTypes =
    [
        BookingEventTypes.BookingCreated,
        BookingEventTypes.BookingConfirmed,
        BookingEventTypes.BookingCancelled,
        BookingEventTypes.BookingExpired,
        BookingEventTypes.PaymentRefunded
    ];

    public bool CanHandle(string messageType) => SupportedTypes.Contains(messageType);

    public async Task HandleAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        if (await db.Notifications.AnyAsync(n => n.OutboxMessageId == message.Id, cancellationToken))
            return; // Bu olay için bildirim zaten gönderilmiş.

        var payload = JsonSerializer.Deserialize<BookingEventPayload>(message.Payload, JsonDefaults.Options)
                      ?? throw new InvalidOperationException($"Outbox mesajı okunamadı: {message.Id}");
        var (subject, body) = NotificationTemplates.Render(message.Type, payload);

        var notification = new Notification
        {
            Id = Guid.NewGuid(),
            OutboxMessageId = message.Id,
            BookingId = payload.BookingId,
            Type = message.Type,
            Channel = "Email",
            Recipient = payload.CustomerEmail,
            Subject = subject,
            Body = body
        };

        // Önce gönder, sonra kaydet: gönderim hata verirse kayıt eklenmez ve mesaj yeniden denenir.
        await sender.SendAsync(notification, cancellationToken);
        notification.SentAt = clock.GetUtcNow();
        db.Notifications.Add(notification);
    }
}

internal static class NotificationTemplates
{
    // Türkiye saati: UTC+3 (yaz saati uygulaması yok).
    private static readonly TimeSpan TurkeyOffset = TimeSpan.FromHours(3);

    private static readonly NumberFormatInfo TurkishNumbers = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = "."
    };

    public static (string Subject, string Body) Render(string type, BookingEventPayload payload)
    {
        var seats = string.Join(", ", payload.Seats);
        var amount = $"{payload.TotalAmount.ToString("N2", TurkishNumbers)} {payload.Currency}";

        return type switch
        {
            BookingEventTypes.BookingCreated => (
                $"Koltuklarınız ayrıldı - {payload.EventName}",
                $"{seats} koltukları {FormatTime(payload.HoldExpiresAt)} saatine kadar sizin için ayrıldı. " +
                $"Toplam: {amount}. Bu süre içinde ödeme yapılmazsa koltuklar serbest bırakılır."),

            BookingEventTypes.BookingConfirmed => (
                $"Biletleriniz hazır - {payload.EventName}",
                $"Ödemeniz alındı ({amount}). Etkinlik: {FormatTime(payload.EventStartsAt)}. " +
                $"Biletler: {string.Join(", ", payload.TicketCodes ?? Array.Empty<string>())}"),

            BookingEventTypes.BookingCancelled => (
                $"Rezervasyonunuz iptal edildi - {payload.EventName}",
                $"{seats} koltukları için rezervasyonunuz iptal edildi ve koltuklar serbest bırakıldı."),

            BookingEventTypes.BookingExpired => (
                $"Rezervasyon süreniz doldu - {payload.EventName}",
                $"{seats} koltukları için ödeme süresi doldu; koltuklar yeniden satışa açıldı."),

            BookingEventTypes.PaymentRefunded => (
                $"Ödemeniz iade edildi - {payload.EventName}",
                $"{amount} tutarındaki ödemeniz iade edildi. Sebep: {payload.Reason}"),

            _ => throw new NotSupportedException($"Bilinmeyen bildirim tipi: {type}")
        };
    }

    private static string FormatTime(DateTimeOffset? value) =>
        value is null
            ? "-"
            : value.Value.ToOffset(TurkeyOffset).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) + " (TSİ)";
}
