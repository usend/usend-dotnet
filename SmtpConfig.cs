namespace Usend;

/// <summary>
/// SMTP settings for sending through usend. The API key is the password. Port 465 is implicit TLS
/// (MailKit <c>SecureSocketOptions.SslOnConnect</c>), 587 is STARTTLS (<c>SecureSocketOptions.StartTls</c>).
/// </summary>
public sealed record SmtpConfig(string Host, int Port, string Password)
{
    public string Username => "usend";

    /// <summary>True on port 465 (implicit TLS).</summary>
    public bool UseSsl => Port == 465;

    /// <summary>True on port 587 (STARTTLS).</summary>
    public bool StartTls => Port == 587;

    public override string ToString() => $"SmtpConfig {{ Host = {Host}, Port = {Port}, Username = usend, Password = *** }}";

    /// <summary>The key is the password; the host is <c>smtp.usend.et</c> unless overridden.</summary>
    public static SmtpConfig Create(string? apiKey = null, int port = 465, string? host = null, string? baseUrl = null)
    {
        var key = string.IsNullOrEmpty(apiKey) ? Environment.GetEnvironmentVariable("USEND_API_KEY") : apiKey;
        if (string.IsNullOrEmpty(key))
            throw new UsendException("Missing API key. Pass it to SmtpConfig.Create(\"us_...\") or set USEND_API_KEY.", "missing_api_key");
        if (port != 465 && port != 587)
            throw new UsendException("usend accepts SMTP on port 465 (TLS) or 587 (STARTTLS).", "invalid_port");
        var h = !string.IsNullOrEmpty(host) ? host : Environment.GetEnvironmentVariable("USEND_SMTP_HOST");
        if (string.IsNullOrEmpty(h)) h = HostFor(baseUrl);
        return new SmtpConfig(h, port, key);
    }

    internal static string HostFor(string? baseUrl)
    {
        if (!string.IsNullOrEmpty(baseUrl) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            && uri.Host.StartsWith("api.", StringComparison.Ordinal))
            return "smtp." + uri.Host[4..];
        return "smtp.usend.et";
    }
}
