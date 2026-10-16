namespace Usend;

/// <summary>
/// An error from the usend API: HTTP status code, error name and message (the API's
/// <c>{ statusCode, name, message }</c> shape). Network failures have <see cref="StatusCode"/> 0 and
/// <see cref="ErrorName"/> <c>application_error</c>.
/// </summary>
public class UsendException : Exception
{
    public UsendException(string message, string errorName = "application_error", int statusCode = 0, Exception? inner = null)
        : base(message, inner)
    {
        ErrorName = errorName;
        StatusCode = statusCode;
    }

    /// <summary>HTTP status, or 0 when no response was received.</summary>
    public int StatusCode { get; }

    /// <summary>The API's error name, for example <c>validation_error</c> or <c>rate_limit_exceeded</c>.</summary>
    public string ErrorName { get; }
}
