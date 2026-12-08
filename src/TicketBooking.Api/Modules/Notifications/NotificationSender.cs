namespace TicketBooking.Api.Modules.Notifications;

public interface INotificationSender
{
    /// <summary>
    /// Bildirimi gönderir. Outbox en-az-bir-kez teslim ettiğinden, gerçek bir sağlayıcıda (SendGrid, SES, SMS)
    /// <see cref="Notification.OutboxMessageId"/> tekilleştirme (dedup) anahtarı olarak gönderilmelidir.
    /// </summary>
    Task SendAsync(Notification notification, CancellationToken cancellationToken);
}

/// <summary>Demo gönderici: e-postayı göndermek yerine loglar.</summary>
public sealed class LoggingNotificationSender(ILogger<LoggingNotificationSender> logger) : INotificationSender
{
    public Task SendAsync(Notification notification, CancellationToken cancellationToken)
    {
        logger.LogInformation("[{Channel}] Kime: {Recipient} | Konu: {Subject} | {Body}",
            notification.Channel, notification.Recipient, notification.Subject, notification.Body);
        return Task.CompletedTask;
    }
}
