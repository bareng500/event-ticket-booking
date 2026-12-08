namespace TicketBooking.Api.Common;

/// <summary>
/// Belirli aralıklarla, her turda yeni bir DI scope'u içinde çalışan arka plan işi.
/// Her API replikasında bir kopyası çalışır; bu yüzden alt sınıflar eşzamanlı çalışmaya karşı
/// güvenli olmalıdır (dağıtık kilit, koşullu UPDATE, FOR UPDATE SKIP LOCKED ...).
/// </summary>
public abstract class PeriodicWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;

    protected PeriodicWorker(IServiceScopeFactory scopeFactory, ILogger logger)
    {
        _scopeFactory = scopeFactory;
        Logger = logger;
    }

    protected ILogger Logger { get; }

    protected abstract TimeSpan Interval { get; }

    protected abstract Task RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    await RunOnceAsync(scope.ServiceProvider, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Tek bir turdaki hata işi öldürmesin; bir sonraki turda tekrar denenir.
                    Logger.LogError(ex, "{Worker} turunda hata oluştu.", GetType().Name);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Uygulama kapanıyor.
        }
    }
}
