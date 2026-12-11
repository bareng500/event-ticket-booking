using System.Text.Json.Serialization;
using Scalar.AspNetCore;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// Hatalı ayar (ör. 0 süre → PeriodicTimer istisnası, 0 koltuk sınırı → tüm rezervasyonlar reddedilir)
// ilk istekte değil, uygulama açılırken anlaşılır bir mesajla yakalansın.
builder.Services.AddOptions<TicketingOptions>()
    .Bind(builder.Configuration.GetSection(TicketingOptions.SectionName))
    .Validate(o => o.MaxSeatsPerBooking > 0, "Ticketing:MaxSeatsPerBooking 0'dan büyük olmalıdır.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.Currency), "Ticketing:Currency boş olamaz.")
    .Validate(o => new[]
        {
            o.HoldDuration, o.SeatLockTtl, o.BookingLockTtl, o.HoldExpirationInterval, o.OutboxPollInterval,
            o.PaymentReconciliationInterval, o.IdempotencyRetention, o.IdempotencyInProgressTimeout,
            o.IdempotencyCleanupInterval
        }.All(t => t > TimeSpan.Zero),
        "Ticketing altındaki süre, TTL ve aralık ayarları 0'dan büyük olmalıdır.")
    // Bekleme süresi 0 geçerlidir: kilit bir kez denenir, alınamazsa hemen 409 döner.
    .Validate(o => o.SeatLockWait >= TimeSpan.Zero && o.BookingLockWait >= TimeSpan.Zero
                   && o.PaymentReconciliationAge >= TimeSpan.Zero,
        "Ticketing:SeatLockWait, BookingLockWait ve PaymentReconciliationAge negatif olamaz.")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);

// Bağlantı dizeleri dosyada TUTULMAZ: ortam değişkeni (ConnectionStrings__Postgres / ConnectionStrings__Redis),
// yerelde user-secrets, bulutta App Settings / Key Vault üzerinden gelir.
static string RequiredConnectionString(IConfiguration configuration, string name) =>
    configuration.GetConnectionString(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException(
            $"'ConnectionStrings:{name}' tanımlı değil. 'ConnectionStrings__{name}' ortam değişkenini ya da user-secrets'ı ayarlayın (bkz. README).");

// --- PostgreSQL: kaynak doğruluk (source of truth) ---
// İstek başına (scoped) DbContext + idempotency deposunun kendi kısa ömürlü context'leri için fabrika.
var postgres = RequiredConnectionString(builder.Configuration, "Postgres");
builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(postgres));
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

// --- Redis: dağıtık kilit (+ demo ödeme sağlayıcısının durumu) ---
var redis = RequiredConnectionString(builder.Configuration, "Redis");
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var configuration = ConfigurationOptions.Parse(redis);
    configuration.AbortOnConnectFail = false; // Redis henüz hazır değilse uygulama çökmesin, yeniden bağlansın.
    return ConnectionMultiplexer.Connect(configuration);
});
builder.Services.AddSingleton<IDistributedLock, RedisDistributedLock>();

// --- Modüller ---
builder.Services.AddScoped<EventService>();
builder.Services.AddScoped<SeatInventoryService>();
builder.Services.AddScoped<BookingService>();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddSingleton<IPaymentGateway, FakePaymentGateway>();
builder.Services.AddSingleton<INotificationSender, LoggingNotificationSender>();
builder.Services.AddScoped<IOutboxMessageHandler, NotificationOutboxHandler>();

// --- Altyapı ---
builder.Services.AddSingleton<IdempotencyStore>();
builder.Services.AddSingleton<DatabaseInitializer>();

// Arka plan işleri her replikada çalışır; hepsi eşzamanlı çalışmaya karşı güvenlidir.
builder.Services.AddHostedService<HoldExpirationWorker>();
builder.Services.AddHostedService<PaymentReconciliationWorker>();
builder.Services.AddHostedService<OutboxProcessor>();
builder.Services.AddHostedService<IdempotencyCleanupWorker>();

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<AppExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var app = builder.Build();

// Şema + demo verisi (dağıtık kilit altında: aynı anda açılan replikalardan yalnızca biri yapar).
await app.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync(app.Lifetime.ApplicationStopping);

// Hangi replikanın yanıt verdiğini görmek için (docker compose: 2 replika + nginx).
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Instance"] = Environment.MachineName;
        return Task.CompletedTask;
    });
    await next(context);
});

// SIRA ÖNEMLİ: Idempotency middleware'i ExceptionHandler'ın DIŞINDA durur;
// böylece domain istisnalarından üretilen 4xx yanıtlar da saklanır ve aynen tekrar oynatılır.
app.UseMiddleware<IdempotencyMiddleware>();
app.UseExceptionHandler();

app.MapOpenApi();
app.MapScalarApiReference();
app.MapGet("/", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();
app.MapHealthChecks("/health");

app.MapEventEndpoints();
app.MapInventoryEndpoints();
app.MapBookingEndpoints();
app.MapPaymentEndpoints();
app.MapNotificationEndpoints();

app.Run();
