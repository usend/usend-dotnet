// Dependency-free tests: `dotnet run --project tests/Usend.Tests`. A local HttpListener stands in for the API;
// nothing leaves the machine. Exits non-zero on any failure.
using System.Net;
using System.Text;
using System.Text.Json;
using Usend;

var failures = 0;
var checks = 0;
void Check(bool ok, string what)
{
    checks++;
    if (!ok) { failures++; Console.WriteLine("FAIL: " + what); }
}

var port = 0;
using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
{
    probe.Start();
    port = ((IPEndPoint)probe.LocalEndpoint).Port;
}
var prefix = $"http://127.0.0.1:{port}/";
var seen = new List<string>();
using var listener = new HttpListener();
listener.Prefixes.Add(prefix);
listener.Start();
var serving = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx;
        try { ctx = await listener.GetContextAsync(); } catch { break; }
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        var path = ctx.Request.RawUrl ?? "";
        seen.Add($"{ctx.Request.HttpMethod} {path} | {body} | {ctx.Request.Headers["Authorization"]} | {ctx.Request.Headers["Idempotency-Key"]}");
        var status = 200;
        var resp = "{\"id\":\"abc\"}";
        if (path == "/domains/missing") { status = 404; resp = "{\"statusCode\":404,\"name\":\"not_found\",\"message\":\"Domain not found.\"}"; }
        if (path == "/limited" && seen.Count(x => x.Contains(" /limited ")) == 1)
        {
            status = 429; resp = "{\"statusCode\":429,\"name\":\"rate_limit_exceeded\",\"message\":\"slow down\"}";
            ctx.Response.Headers["retry-after"] = "0";
        }
        var bytes = Encoding.UTF8.GetBytes(resp);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }
});

var client = new UsendClient("us_test", new UsendClientOptions { BaseUrl = prefix.TrimEnd('/'), MaxRetries = 2 });

// Sending: bearer auth, JSON body, idempotency key.
var r = await client.Emails.SendAsync(new { from = "a@b.com", to = new[] { "c@d.com" } }, "key-1");
Check(r.GetProperty("id").GetString() == "abc", "send returns json");
Check(seen[0] == "POST /emails | {\"from\":\"a@b.com\",\"to\":[\"c@d.com\"]} | Bearer us_test | key-1", "send request: " + seen[0]);

// Query strings and path escaping.
await client.Emails.ListAsync(new Dictionary<string, object?> { ["limit"] = 5, ["after"] = null });
Check(seen.Last().StartsWith("GET /emails?limit=5 |"), "list query: " + seen.Last());
await client.Contacts.GetAsync("a b@x.com/y");
Check(seen.Last().StartsWith("GET /contacts/a%20b%40x.com%2Fy |"), "path escaping: " + seen.Last());

// Short links.
await client.ShortLinks.CreateAsync(new { target_url = "https://example.com", code = "abc" });
Check(seen.Last().StartsWith("POST /short-links | {\"target_url\":\"https://example.com\",\"code\":\"abc\"} |"), "short link create: " + seen.Last());
await client.ShortLinks.StatsAsync("l 1", 7);
Check(seen.Last().StartsWith("GET /short-links/l%201/stats?days=7 |"), "short link stats: " + seen.Last());
await client.ShortLinks.StatsAsync("l1");
Check(seen.Last().StartsWith("GET /short-links/l1/stats |"), "short link stats default: " + seen.Last());
await client.ShortLinks.UpdateAsync("l1", new Dictionary<string, object?> { ["disabled"] = true, ["expires_at"] = null });
Check(seen.Last().StartsWith("PATCH /short-links/l1 | {\"disabled\":true,\"expires_at\":null} |"), "short link update: " + seen.Last());
await client.ShortLinks.DeleteAsync("l1");
Check(seen.Last().StartsWith("DELETE /short-links/l1 |"), "short link delete: " + seen.Last());

// Errors surface as UsendException with the API's name and status.
try
{
    await client.Domains.GetAsync("missing");
    Check(false, "404 must throw");
}
catch (UsendException e)
{
    Check(e.StatusCode == 404 && e.ErrorName == "not_found", "error fields: " + e.StatusCode + " " + e.ErrorName);
}

// SMTP settings derive from the base URL.
var smtp = SmtpConfig.Create("us_k");
Check(smtp.Host == "smtp.usend.et" && smtp.Username == "usend" && smtp.Password == "us_k", "smtp defaults");

listener.Stop();
try { await serving; } catch { }
Console.WriteLine($"{checks} checks, {failures} failures");
return failures == 0 ? 0 : 1;
