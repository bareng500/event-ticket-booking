using System.Diagnostics;
using StackExchange.Redis;

namespace TicketBooking.Api.Infrastructure.Locking;

/// <summary>
/// Redis tabanlı dağıtık kilit.
/// <list type="bullet">
/// <item><b>Alma:</b> Lua betiği tüm anahtarları tek seferde kontrol eder, hiçbiri doluysa hepsini
/// <c>SET key token PX ttl</c> ile yazar. Hepsi ya da hiçbiri → kısmi kilit / deadlock yok.</item>
/// <item><b>Bırakma:</b> Lua betiği yalnızca değeri BİZİM token'ımız olan anahtarları siler; TTL'i dolup
/// başkası tarafından alınmış bir kilidi yanlışlıkla silmeyiz.</item>
/// <item><b>TTL:</b> süreç çökse bile kilit kendiliğinden düşer.</item>
/// </list>
/// Not: Kilit bir verimlilik/çakışma optimizasyonudur. Asıl doğruluk garantisi veritabanındaki koşullu
/// güncellemeler ve UNIQUE kısıtlarıdır (bkz. README → "Neden sadece kilit yetmez?").
/// Redis Cluster'da çok anahtarlı betik için anahtarlar aynı hash slot'ta olmalıdır; koltuk kilitlerinde
/// bu yüzden <c>{event:ID}</c> hash tag'i kullanılır.
/// </summary>
public sealed class RedisDistributedLock(IConnectionMultiplexer redis, ILogger<RedisDistributedLock> logger) : IDistributedLock
{
    private const string AcquireScript = """
        for i = 1, #KEYS do
            if redis.call('EXISTS', KEYS[i]) == 1 then
                return 0
            end
        end
        for i = 1, #KEYS do
            redis.call('SET', KEYS[i], ARGV[1], 'PX', ARGV[2])
        end
        return 1
        """;

    private const string ReleaseScript = """
        local released = 0
        for i = 1, #KEYS do
            if redis.call('GET', KEYS[i]) == ARGV[1] then
                redis.call('DEL', KEYS[i])
                released = released + 1
            end
        end
        return released
        """;

    private const string ExtendScript = """
        for i = 1, #KEYS do
            if redis.call('GET', KEYS[i]) ~= ARGV[1] then
                return 0
            end
        end
        for i = 1, #KEYS do
            redis.call('PEXPIRE', KEYS[i], ARGV[2])
        end
        return 1
        """;

    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(200);

    public async Task<ILockHandle?> TryAcquireAsync(
        IReadOnlyCollection<string> resources,
        TimeSpan ttl,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        if (resources.Count == 0)
            throw new ArgumentException("En az bir kaynak belirtilmelidir.", nameof(resources));
        if (ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl), "TTL pozitif olmalıdır.");

        // Tekilleştir + sırala: aynı kaynak kümesi her istekte aynı anahtar dizisiyle istenir.
        var keys = resources
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(resource => (RedisKey)resource)
            .ToArray();
        var token = Guid.NewGuid().ToString("N");
        var ttlMilliseconds = (long)ttl.TotalMilliseconds;
        var db = redis.GetDatabase();
        var stopwatch = Stopwatch.StartNew();
        var backoff = InitialBackoff;

        while (true)
        {
            var acquired = (long)await db.ScriptEvaluateAsync(AcquireScript, keys, new RedisValue[] { token, ttlMilliseconds });
            if (acquired == 1)
            {
                logger.LogDebug("Kilit alındı: {Keys}", string.Join(", ", keys));
                return new RedisLockHandle(db, keys, token, logger);
            }

            if (stopwatch.Elapsed >= wait)
                return null;

            // Jitter'lı üstel geri çekilme: aynı anda bekleyen istekler Redis'i aynı anda dövmesin.
            var jitter = TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * 20);
            await Task.Delay(backoff + jitter, cancellationToken);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private sealed class RedisLockHandle(IDatabase db, RedisKey[] keys, string token, ILogger logger) : ILockHandle
    {
        private int _released;

        public IReadOnlyList<string> Resources => keys.Select(key => key.ToString()).ToArray();

        public string Token => token;

        public async Task<bool> ExtendAsync(TimeSpan ttl) =>
            (long)await db.ScriptEvaluateAsync(ExtendScript, keys, new RedisValue[] { token, (long)ttl.TotalMilliseconds }) == 1;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1)
                return;

            try
            {
                await db.ScriptEvaluateAsync(ReleaseScript, keys, new RedisValue[] { token });
            }
            catch (Exception ex)
            {
                // Bırakılamayan kilit TTL dolunca kendiliğinden düşer; burada hata fırlatıp işi bozmayalım.
                logger.LogWarning(ex, "Kilit bırakılamadı, TTL sonunda düşecek: {Keys}", string.Join(", ", keys));
            }
        }
    }
}
