# usend for .NET

The official .NET SDK for [usend](https://usend.et), the email API for developers. Targets .NET 8; it uses only
`System.Net.Http` and `System.Text.Json`, no other packages.

> Status: written against the API contract but not yet compiled or tested in CI. Please report problems.

## Install

```bash
dotnet add package Usend
```

## Quick start

```csharp
using Usend;

using var usend = new UsendClient(Environment.GetEnvironmentVariable("USEND_API_KEY"));

var sent = await usend.Emails.SendAsync(new
{
    from = "Acme <hello@acme.com>",
    to = new[] { "ann@example.com" },
    subject = "Your login code",
    html = "<p>Your code is <b>482913</b></p>",
});

Console.WriteLine(sent.GetProperty("id").GetString());
```

Every method is async, takes an optional `CancellationToken`, and returns a `System.Text.Json.JsonElement`.
Request bodies are anonymous objects or dictionaries; property names are sent as written, so use the API's names
(`scheduled_at`, `reply_to`).

- The key defaults to `USEND_API_KEY`; the base URL to `USEND_BASE_URL` or `https://api.usend.et`
  (`new UsendClient(key, new UsendClientOptions { BaseUrl = "https://api.example.com" })`). Pass
  `UsendClientOptions.HttpClient` to use an `IHttpClientFactory` client.
- Resources: `Emails`, `Batch`, `Received`, `Templates`, `Domains`, `ApiKeys`, `Segments`, `Contacts`, `Topics`,
  `Broadcasts`, `Webhooks`, `Suppressions`. List calls take an optional query dictionary
  (`usend.Emails.ListAsync(new Dictionary<string, object?> { ["limit"] = 20 })`). Email events: `Emails.EventsAsync(id)`.
- Idempotency: `usend.Emails.SendAsync(email, UsendClient.NewIdempotencyKey())`.
- Retries (`MaxRetries`, default 2): `429 rate_limit_exceeded` honours `retry-after`; idempotent requests (GET, DELETE,
  or a POST with an idempotency key) are also retried on 5xx and network errors. Quota errors are never retried.

## SMTP

The API key is the SMTP password: host `smtp.usend.et`, port 465 (implicit TLS) or 587 (STARTTLS), username `usend`.

```csharp
var smtp = usend.GetSmtpConfig();            // or usend.GetSmtpConfig(587)

// MailKit
using var client = new MailKit.Net.Smtp.SmtpClient();
await client.ConnectAsync(smtp.Host, smtp.Port,
    smtp.UseSsl ? MailKit.Security.SecureSocketOptions.SslOnConnect : MailKit.Security.SecureSocketOptions.StartTls);
await client.AuthenticateAsync(smtp.Username, smtp.Password);
```

`System.Net.Mail.SmtpClient` only supports STARTTLS, so use port 587 with `EnableSsl = true` there. For a
self-hosted platform the host comes from `USEND_SMTP_HOST`, an explicit `host`, or the base URL
(`https://api.x.com` gives `smtp.x.com`).

## Webhooks

Verify a delivery with the raw body and headers; it returns the parsed event or throws.

```csharp
// ASP.NET Core minimal API
app.MapPost("/webhooks/usend", async (HttpRequest req) =>
{
    using var reader = new StreamReader(req.Body);
    var raw = await reader.ReadToEndAsync();
    var headers = req.Headers.Select(h => new KeyValuePair<string, string>(h.Key, h.Value.ToString()));
    try
    {
        var evt = Webhook.Verify(raw, headers, Environment.GetEnvironmentVariable("USEND_WEBHOOK_SECRET")!);
        return Results.Ok();
    }
    catch (UsendException)
    {
        return Results.BadRequest();
    }
});
```

Header names are matched case-insensitively; the default timestamp tolerance is 300 seconds.

## Errors

Failures throw `UsendException` with `StatusCode` (0 for network errors), `ErrorName` (the API's `name`, such as
`validation_error`, `not_found`, `rate_limit_exceeded`; `application_error` for network failures; `invalid_webhook`
for bad signatures) and `Message`.

```csharp
try { await usend.Domains.GetAsync(id); }
catch (UsendException e) when (e.StatusCode == 404) { /* ... */ }
```

## More resources

`Events` (custom events, `SendAsync` returns 202), `Automations` (`DuplicateAsync`, `StopAsync`, `RunsAsync`,
`RunAsync`), `Inboxes` (labels, threads, drafts, `ReplyAsync`, `ForwardAsync`), `ContactProperties`, `Logs`,
`Tools.DmarcCheckAsync`, `OAuth` (metadata, register, token, revoke; an OAuth access token `usa_...` can be passed as the
key), plus extras on the resources above: email `MetricsAsync`/`ShareAsync`/`TestAsync`/`InsightsAsync`, domain
`CreateClaimAsync`/`VerifyClaimAsync`/`InsightsAsync`, template `VersionsAsync`/`RestoreVersionAsync`, segment
`UpdateAsync`/`ContactsAsync`/`MetricsAsync`, contact `StatsAsync`/`ImportContactsAsync`/`CreateImportAsync`/
`ListImportsAsync`, broadcast `CancelAsync`/`DuplicateAsync`/`PerformanceAsync`/`ClickedLinksAsync`, webhook
`ListEventsAsync`/`ReplayEventAsync`/`RotateSecretAsync`, suppression `BatchCreateAsync`/`BatchRemoveAsync`, and
`usend.StatsAsync()`.

`usend.Broadcasts.RecipientsAsync(id, type)` requires a `type` (sent, delivered, opened, clicked, bounced, complained,
unsubscribed, suppressed) and returns rows `{ id, contact_id, email, count?, bounce_type?, clicked_links? }`.
`usend.Received.RawAsync(id)` and `AttachmentAsync(id, attachmentId)` return `byte[]`. Downloads are not retried.

Not covered: session-only endpoints (organization, billing, members), the `/audiences` routes and `/emails/receiving`
aliases. Docs: https://usend.et/docs
