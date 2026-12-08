using System.Text.Json;
using StackExchange.Redis;

namespace TicketBooking.Api.Modules.Payments;

public sealed record ChargeRequest(string IdempotencyKey, decimal Amount, string Currency, string CardToken, string CustomerEmail);

public sealed record ChargeResult(bool Succeeded, string? ChargeId, string? FailureReason);

public sealed record RefundRequest(string IdempotencyKey, string ChargeId, decimal Amount, string Currency);

public sealed record RefundResult(string RefundId);

/// <summary>Sağlayıcıya ulaşılamadı / zaman aşımı: çekimin gerçekleşip gerçekleşmediği BİLİNMİYOR.</summary>
public sealed class PaymentGatewayUnavailableException(string message) : Exception(message)
{
}

/// <summary>Harici ödeme sağlayıcısı (Stripe, iyzico vb.) soyutlaması. Tüm yazma çağrıları idempotency anahtarı taşır.</summary>
public interface IPaymentGateway
{
    Task<ChargeResult> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken);

    /// <summary>Bu anahtarla daha önce yapılmış bir çekim varsa sonucunu döner (mutabakat için).</summary>
    Task<ChargeResult?> FindChargeAsync(string idempotencyKey, CancellationToken cancellationToken);

    Task<RefundResult> RefundAsync(RefundRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Demo ödeme sağlayıcısı. Gerçek sağlayıcılar gibi sonucu idempotency anahtarına göre saklar:
/// aynı anahtarla gelen tekrar çağrı YENİ çekim yapmaz, ilk sonucu döner. Durum Redis'te tutulur ki
/// tüm API replikaları aynı "sağlayıcıyı" görsün.
/// Test kartları: <c>tok_visa</c> (başarılı), <c>tok_declined</c> (reddedilir),
/// <c>tok_timeout_once</c> (çekim yapılır ama ilk yanıt kaybolur).
/// </summary>
public sealed class FakePaymentGateway(IConnectionMultiplexer redis, ILogger<FakePaymentGateway> logger) : IPaymentGateway
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(1);

    public async Task<ChargeResult> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken)
    {
        var db = redis.GetDatabase();
        var key = ChargeKey(request.IdempotencyKey);

        var existing = await db.StringGetAsync(key);
        if (existing.HasValue)
        {
            logger.LogInformation("[FakeGateway] {Key} daha önce işlenmiş; YENİ çekim yapılmadan ilk sonuç döndürülüyor.",
                request.IdempotencyKey);
            return Deserialize<ChargeResult>(existing);
        }

        await Task.Delay(Random.Shared.Next(150, 500), cancellationToken); // ağ gecikmesi simülasyonu

        var result = request.CardToken switch
        {
            "tok_declined" => new ChargeResult(false, null, "Kart reddedildi: yetersiz bakiye."),
            _ => new ChargeResult(true, $"ch_{Guid.NewGuid():N}", null)
        };

        // İlk yazan kazanır: aynı anahtarla eşzamanlı iki çağrı tek bir çekime karşılık gelir.
        if (!await db.StringSetAsync(key, JsonSerializer.Serialize(result, JsonDefaults.Options), Retention, When.NotExists))
            return Deserialize<ChargeResult>(await db.StringGetAsync(key));

        if (result.Succeeded)
        {
            logger.LogInformation("[FakeGateway] ÇEKİM: {Amount} {Currency} ({Email}) charge={ChargeId}",
                request.Amount, request.Currency, request.CustomerEmail, result.ChargeId);
        }

        if (request.CardToken == "tok_timeout_once")
            throw new PaymentGatewayUnavailableException("Ödeme sağlayıcısı zaman aşımına uğradı (çekim yapıldı ama yanıt ulaşmadı).");

        return result;
    }

    public async Task<ChargeResult?> FindChargeAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        var value = await redis.GetDatabase().StringGetAsync(ChargeKey(idempotencyKey));
        return value.HasValue ? Deserialize<ChargeResult>(value) : null;
    }

    public async Task<RefundResult> RefundAsync(RefundRequest request, CancellationToken cancellationToken)
    {
        var db = redis.GetDatabase();
        var key = $"fakegateway:refund:{request.IdempotencyKey}";

        var existing = await db.StringGetAsync(key);
        if (existing.HasValue)
            return Deserialize<RefundResult>(existing);

        await Task.Delay(Random.Shared.Next(100, 300), cancellationToken);
        var result = new RefundResult($"re_{Guid.NewGuid():N}");

        if (!await db.StringSetAsync(key, JsonSerializer.Serialize(result, JsonDefaults.Options), Retention, When.NotExists))
            return Deserialize<RefundResult>(await db.StringGetAsync(key));

        logger.LogInformation("[FakeGateway] İADE: {Amount} {Currency} charge={ChargeId} refund={RefundId}",
            request.Amount, request.Currency, request.ChargeId, result.RefundId);
        return result;
    }

    private static string ChargeKey(string idempotencyKey) => $"fakegateway:charge:{idempotencyKey}";

    private static T Deserialize<T>(RedisValue value) where T : class =>
        JsonSerializer.Deserialize<T>(value.ToString(), JsonDefaults.Options)
        ?? throw new InvalidOperationException("Ödeme sağlayıcısı yanıtı okunamadı.");
}
