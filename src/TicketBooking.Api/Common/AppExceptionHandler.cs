using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace TicketBooking.Api.Common;

/// <summary>İstisnaları RFC 7807 ProblemDetails yanıtlarına çevirir (makine tarafından okunur <c>code</c> alanıyla).</summary>
public sealed class AppExceptionHandler(ILogger<AppExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, code, title) = exception switch
        {
            AppException app => (app.StatusCode, app.Code, app.Message),
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "CONCURRENCY_CONFLICT",
                "Kayıt eşzamanlı olarak başka bir işlem tarafından değiştirildi. Lütfen tekrar deneyin."),
            DbUpdateException db when db.IsUniqueViolation() => (StatusCodes.Status409Conflict, "UNIQUE_VIOLATION",
                "Aynı kayıt eşzamanlı olarak oluşturuldu (benzersizlik kısıtı)."),
            BadHttpRequestException bad => (bad.StatusCode, "BAD_REQUEST",
                "İstek okunamadı. Gövdenin geçerli JSON olduğundan emin olun."),
            _ => (StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "Beklenmeyen bir hata oluştu.")
        };

        if (status >= StatusCodes.Status500InternalServerError)
            logger.LogError(exception, "İşlenmeyen hata ({Code})", code);
        else
            logger.LogInformation("İstek reddedildi: {Status} {Code} - {Title}", status, code, title);

        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Type = $"https://httpstatuses.io/{status}",
            Instance = httpContext.Request.Path
        };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = httpContext.TraceIdentifier;

        if (status == StatusCodes.Status503ServiceUnavailable)
            httpContext.Response.Headers.RetryAfter = "2";

        httpContext.Response.StatusCode = status;
        await TypedResults.Problem(problem).ExecuteAsync(httpContext);
        return true;
    }
}
