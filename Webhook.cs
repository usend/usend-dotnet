using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Usend;

/// <summary>Verifies usend webhook deliveries (Standard Webhooks signatures).</summary>
public static class Webhook
{
    /// <summary>
    /// Verifies a delivery and returns the parsed event. Throws <see cref="UsendException"/> with name
    /// <c>invalid_webhook</c> if it is not valid.
    /// </summary>
    /// <param name="payload">The raw request body, exactly as received.</param>
    /// <param name="headers">The request headers (names are matched case-insensitively).</param>
    /// <param name="secret">The endpoint's signing secret (<c>whsec_...</c>).</param>
    /// <param name="toleranceSeconds">How far the timestamp may be from now.</param>
    public static JsonElement Verify(string payload, IEnumerable<KeyValuePair<string, string>> headers, string secret, int toleranceSeconds = 300)
    {
        string? id = null, ts = null, sigs = null;
        foreach (var (name, value) in headers)
        {
            if (name.Equals("webhook-id", StringComparison.OrdinalIgnoreCase)) id = value;
            else if (name.Equals("webhook-timestamp", StringComparison.OrdinalIgnoreCase)) ts = value;
            else if (name.Equals("webhook-signature", StringComparison.OrdinalIgnoreCase)) sigs = value;
        }
        if (id is null || ts is null || sigs is null)
            throw Invalid("Missing webhook-id, webhook-timestamp or webhook-signature header");
        if (!long.TryParse(ts.Trim(), out var t))
            throw Invalid("Invalid webhook timestamp");
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t) > toleranceSeconds)
            throw Invalid("Webhook timestamp is too old or too new");

        byte[] key;
        try
        {
            key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
        }
        catch (FormatException)
        {
            throw Invalid("Invalid webhook secret");
        }
        using var hmac = new HMACSHA256(key);
        var expected = Encoding.UTF8.GetBytes(Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{id}.{ts}.{payload}"))));

        var ok = false;
        foreach (var part in sigs.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var comma = part.IndexOf(',');
            if (comma < 0 || part[..comma] != "v1") continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(part[(comma + 1)..]), expected)) ok = true;
        }
        if (!ok) throw Invalid("Invalid webhook signature");

        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw Invalid("Webhook payload is not valid JSON");
        }
    }

    private static UsendException Invalid(string message) => new(message, "invalid_webhook");
}
