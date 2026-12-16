using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace TicketBooking.Api.Infrastructure.Idempotency;

/// <summary>Endpoint'in Idempotency-Key ile korunduğunu (ve anahtarın zorunlu olup olmadığını) belirtir.</summary>
public sealed record IdempotencyMetadata(bool Required);

public static class IdempotencyEndpointExtensions
{
    /// <summary>Endpoint'i <c>Idempotency-Key</c> başlığıyla korur.</summary>
    public static TBuilder WithIdempotency<TBuilder>(this TBuilder builder, bool required = true)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new IdempotencyMetadata(required));
}

/// <summary>
/// <c>Idempotency-Key</c> başlığıyla gelen yan etkili istekleri "en fazla bir kez" çalıştırır.
/// <list type="number">
/// <item>Parmak izi = SHA-256(method + path + gövde). Anahtar DB'ye atomik olarak "InProgress" yazılır
/// (<c>INSERT ... ON CONFLICT DO NOTHING</c>); yarışan aynı anahtarlı isteklerden yalnızca biri kazanır.</item>
/// <item>Aynı anahtarla gelen sonraki istek: tamamlanmışsa saklı yanıt aynen döner (<c>Idempotent-Replayed: true</c>),
/// hâlâ işleniyorsa 409, farklı gövdeyle gelmişse 422 alır.</item>
/// <item>2xx/4xx yanıtlar saklanır. 5xx/istisna durumunda kayıt silinir; istemci aynı anahtarla güvenle tekrar dener.</item>
/// </list>
/// </summary>
public sealed class IdempotencyMiddleware(RequestDelegate next, IdempotencyStore store, ILogger<IdempotencyMiddleware> logger)
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeaderName = "Idempotent-Replayed";
    public const int MaxKeyLength = 128;
    private const long MaxBodyBytes = 256 * 1024;

    public async Task InvokeAsync(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<IdempotencyMetadata>();
        if (metadata is null)
        {
            await next(context);
            return;
        }

        var key = context.Request.Headers[HeaderName].ToString().Trim();
        if (key.Length == 0)
        {
            if (!metadata.Required)
            {
                await next(context);
                return;
            }

            await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_REQUIRED",
                $"Bu işlem için '{HeaderName}' başlığı zorunludur (ör. yeni bir GUID).");
            return;
        }

        if (key.Length > MaxKeyLength)
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "IDEMPOTENCY_KEY_TOO_LONG",
                $"'{HeaderName}' en fazla {MaxKeyLength} karakter olabilir.");
            return;
        }

        if (context.Request.ContentLength > MaxBodyBytes)
        {
            await WriteProblemAsync(context, StatusCodes.Status413PayloadTooLarge, "PAYLOAD_TOO_LARGE",
                "İstek gövdesi çok büyük.");
            return;
        }

        var fingerprint = await ComputeFingerprintAsync(context.Request, context.RequestAborted);
        if (fingerprint is null)
        {
            await WriteProblemAsync(context, StatusCodes.Status413PayloadTooLarge, "PAYLOAD_TOO_LARGE",
                "İstek gövdesi çok büyük.");
            return;
        }

        var begin = await store.TryBeginAsync(key, fingerprint, context.RequestAborted);

        switch (begin.Outcome)
        {
            case IdempotencyOutcome.Replay:
                logger.LogInformation("Idempotency-Key {Key}: saklı yanıt tekrar oynatılıyor (işlem yeniden çalıştırılmadı).", key);
                await ReplayAsync(context, begin.Record!);
                return;

            case IdempotencyOutcome.InProgress:
                context.Response.Headers.RetryAfter = "1";
                await WriteProblemAsync(context, StatusCodes.Status409Conflict, "IDEMPOTENCY_REQUEST_IN_PROGRESS",
                    "Aynı Idempotency-Key ile gönderilen önceki istek hâlâ işleniyor. Kısa süre sonra tekrar deneyin.");
                return;

            case IdempotencyOutcome.FingerprintMismatch:
                await WriteProblemAsync(context, StatusCodes.Status422UnprocessableEntity, "IDEMPOTENCY_KEY_REUSED",
                    "Bu Idempotency-Key daha önce farklı bir istek için kullanılmış.");
                return;
        }

        // Started: yanıtı saklayabilmek için gövdeyi geçici olarak belleğe yönlendir.
        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await next(context);
            await context.Response.BodyWriter.FlushAsync(context.RequestAborted);
        }
        catch
        {
            context.Response.Body = originalBody;
            await store.ReleaseAsync(key, CancellationToken.None);
            throw;
        }

        context.Response.Body = originalBody;
        var statusCode = context.Response.StatusCode;
        var bodyBytes = buffer.ToArray();

        if (statusCode >= StatusCodes.Status500InternalServerError)
        {
            // Geçici hata: kaydı sil ki istemci aynı anahtarla yeniden deneyebilsin.
            await store.ReleaseAsync(key, CancellationToken.None);
        }
        else
        {
            var location = context.Response.Headers.Location.ToString();
            await store.CompleteAsync(
                key,
                statusCode,
                context.Response.ContentType,
                string.IsNullOrEmpty(location) ? null : location,
                bodyBytes.Length == 0 ? null : Encoding.UTF8.GetString(bodyBytes),
                CancellationToken.None);
        }

        if (bodyBytes.Length > 0)
            await originalBody.WriteAsync(bodyBytes, context.RequestAborted);
    }

    private static async Task ReplayAsync(HttpContext context, IdempotencyRecord record)
    {
        context.Response.StatusCode = record.ResponseStatusCode ?? StatusCodes.Status200OK;
        if (!string.IsNullOrEmpty(record.ResponseContentType))
            context.Response.ContentType = record.ResponseContentType;
        if (!string.IsNullOrEmpty(record.ResponseLocation))
            context.Response.Headers.Location = record.ResponseLocation;
        context.Response.Headers[ReplayedHeaderName] = "true";

        if (!string.IsNullOrEmpty(record.ResponseBody))
            await context.Response.WriteAsync(record.ResponseBody, context.RequestAborted);
    }

    private static Task WriteProblemAsync(HttpContext context, int statusCode, string code, string title)
    {
        var problem = new ProblemDetails { Status = statusCode, Title = title };
        problem.Extensions["code"] = code;
        return TypedResults.Problem(problem).ExecuteAsync(context);
    }

    /// <returns>Parmak izi; gövde <see cref="MaxBodyBytes"/> sınırını aşıyorsa <c>null</c>.</returns>
    private static async Task<string?> ComputeFingerprintAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        using var body = new MemoryStream();

        // Content-Length başlığı olmayan (chunked) isteklerde InvokeAsync'teki kontrol devreye girmez;
        // sınır gövde okunurken uygulanır ki büyük bir gövde tamamen belleğe okunmasın.
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            body.Write(chunk, 0, read);
            if (body.Length > MaxBodyBytes)
                return null;
        }

        request.Body.Position = 0;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.Path}{request.QueryString}\n"));
        hash.AppendData(body.GetBuffer(), 0, (int)body.Length);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
