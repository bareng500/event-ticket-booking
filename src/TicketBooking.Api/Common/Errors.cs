namespace TicketBooking.Api.Common;

/// <summary>
/// İş kuralı ihlalleri için temel istisna. <see cref="AppExceptionHandler"/> bunu RFC 7807
/// ProblemDetails yanıtına çevirir; <see cref="Code"/> istemcinin makine tarafından okuyacağı hata kodudur.
/// </summary>
public class AppException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public string Code { get; } = code;
}

public sealed class BadRequestException(string code, string message)
    : AppException(StatusCodes.Status400BadRequest, code, message)
{
}

public sealed class NotFoundException(string code, string message)
    : AppException(StatusCodes.Status404NotFound, code, message)
{
}

public sealed class ConflictException(string code, string message)
    : AppException(StatusCodes.Status409Conflict, code, message)
{
}

public sealed class PaymentDeclinedException(string message)
    : AppException(StatusCodes.Status402PaymentRequired, "PAYMENT_DECLINED", message)
{
}

public sealed class ServiceUnavailableException(string code, string message)
    : AppException(StatusCodes.Status503ServiceUnavailable, code, message)
{
}
