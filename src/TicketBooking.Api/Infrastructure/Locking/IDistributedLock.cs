namespace TicketBooking.Api.Infrastructure.Locking;

/// <summary>Birden çok uygulama örneği (replika) arasında geçerli, TTL'li dağıtık kilit.</summary>
public interface IDistributedLock
{
    /// <summary>
    /// Verilen kaynakların TAMAMINI atomik olarak kilitlemeyi dener (hepsi ya da hiçbiri).
    /// <paramref name="wait"/> süresince kısa aralıklarla yeniden dener; alamazsa <c>null</c> döner.
    /// </summary>
    Task<ILockHandle?> TryAcquireAsync(
        IReadOnlyCollection<string> resources,
        TimeSpan ttl,
        TimeSpan wait,
        CancellationToken cancellationToken = default);
}

/// <summary>Alınmış kilit. Dispose edildiğinde yalnızca KENDİ token'ı ile tutulan anahtarları bırakır.</summary>
public interface ILockHandle : IAsyncDisposable
{
    IReadOnlyList<string> Resources { get; }

    string Token { get; }

    /// <summary>Uzun süren işlemlerde kilidin TTL'ini uzatır. Kilit kaybedilmişse <c>false</c> döner.</summary>
    Task<bool> ExtendAsync(TimeSpan ttl);
}

public static class DistributedLockExtensions
{
    public static Task<ILockHandle?> TryAcquireAsync(
        this IDistributedLock distributedLock,
        string resource,
        TimeSpan ttl,
        TimeSpan wait,
        CancellationToken cancellationToken = default) =>
        distributedLock.TryAcquireAsync(new[] { resource }, ttl, wait, cancellationToken);
}
