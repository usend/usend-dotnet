using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Usend;

/// <summary>Options for <see cref="UsendClient"/>. All are optional.</summary>
public sealed class UsendClientOptions
{
    /// <summary>Defaults to <c>USEND_BASE_URL</c> or <c>https://api.usend.et</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Retries after the first attempt (default 2).</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Per-request timeout (default 30 seconds). Ignored when you pass your own HttpClient.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Your own HttpClient (for example from IHttpClientFactory). It is not disposed by the client.</summary>
    public HttpClient? HttpClient { get; set; }
}

/// <summary>
/// Client for the usend API. Responses are returned as <see cref="JsonElement"/>; request bodies can be
/// anonymous objects, dictionaries or any System.Text.Json-serializable value (property names are sent as written,
/// so use the API's snake_case names, for example <c>scheduled_at</c>).
/// Failures throw <see cref="UsendException"/>.
/// </summary>
public sealed class UsendClient : IDisposable
{
    public const string Version = "1.3.0";
    public const string DefaultBaseUrl = "https://api.usend.et";

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly int _maxRetries;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public EmailsResource Emails { get; }
    public BatchResource Batch { get; }
    public ReceivedResource Received { get; }
    public TemplatesResource Templates { get; }
    public DomainsResource Domains { get; }
    public ApiKeysResource ApiKeys { get; }
    public SegmentsResource Segments { get; }
    public ContactsResource Contacts { get; }
    public TopicsResource Topics { get; }
    public ShortLinksResource ShortLinks { get; }
    public BroadcastsResource Broadcasts { get; }
    public WebhooksResource Webhooks { get; }
    public SuppressionsResource Suppressions { get; }
    public ContactPropertiesResource ContactProperties { get; }
    public EventsResource Events { get; }
    public AutomationsResource Automations { get; }
    public InboxesResource Inboxes { get; }
    public LogsResource Logs { get; }
    public ToolsResource Tools { get; }
    public OAuthResource OAuth { get; }

    /// <param name="apiKey">Defaults to the <c>USEND_API_KEY</c> environment variable.</param>
    public UsendClient(string? apiKey = null, UsendClientOptions? options = null)
    {
        var key = string.IsNullOrEmpty(apiKey) ? Environment.GetEnvironmentVariable("USEND_API_KEY") : apiKey;
        if (string.IsNullOrEmpty(key))
            throw new UsendException("Missing API key. Pass it to new UsendClient(\"us_...\") or set USEND_API_KEY.", "missing_api_key");
        options ??= new UsendClientOptions();
        var baseUrl = options.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl)) baseUrl = Environment.GetEnvironmentVariable("USEND_BASE_URL");
        if (string.IsNullOrEmpty(baseUrl)) baseUrl = DefaultBaseUrl;

        _apiKey = key;
        _baseUrl = baseUrl.TrimEnd('/');
        _maxRetries = Math.Max(0, options.MaxRetries);
        if (options.HttpClient is not null)
        {
            _http = options.HttpClient;
        }
        else
        {
            _http = new HttpClient { Timeout = options.Timeout };
            _ownsHttp = true;
        }

        Emails = new EmailsResource(this);
        Batch = new BatchResource(this);
        Received = new ReceivedResource(this);
        Templates = new TemplatesResource(this);
        Domains = new DomainsResource(this);
        ApiKeys = new ApiKeysResource(this);
        Segments = new SegmentsResource(this);
        Contacts = new ContactsResource(this);
        Topics = new TopicsResource(this);
        ShortLinks = new ShortLinksResource(this);
        Broadcasts = new BroadcastsResource(this);
        Webhooks = new WebhooksResource(this);
        Suppressions = new SuppressionsResource(this);
        ContactProperties = new ContactPropertiesResource(this);
        Events = new EventsResource(this);
        Automations = new AutomationsResource(this);
        Inboxes = new InboxesResource(this);
        Logs = new LogsResource(this);
        Tools = new ToolsResource(this);
        OAuth = new OAuthResource(this);
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    /// <summary>A fresh random idempotency key.</summary>
    public static string NewIdempotencyKey() => Guid.NewGuid().ToString();

    /// <summary>SMTP settings for this key (port 465 or 587).</summary>
    public SmtpConfig GetSmtpConfig(int port = 465, string? host = null) => SmtpConfig.Create(_apiKey, port, host, _baseUrl);

    // ---- request core ----

    internal static string Enc(string v) => Uri.EscapeDataString(v);

    internal static string Qs(IDictionary<string, object?>? query)
    {
        if (query is null || query.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (var (k, v) in query)
        {
            if (v is null) continue;
            var s = v switch
            {
                bool b => b ? "true" : "false",
                IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => v.ToString() ?? "",
            };
            sb.Append(sb.Length == 0 ? '?' : '&').Append(Enc(k)).Append('=').Append(Enc(s));
        }
        return sb.ToString();
    }

    internal async Task<JsonElement> RequestAsync(
        HttpMethod method, string path, object? body = null, IDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        var json = body is null ? null : JsonSerializer.Serialize(body);
        var safe = method == HttpMethod.Get || method == HttpMethod.Delete || method == HttpMethod.Put
                   || (headers is not null && headers.ContainsKey("Idempotency-Key"));

        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, _baseUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            req.Headers.UserAgent.ParseAdd("usend-dotnet/" + Version);
            req.Headers.Accept.ParseAdd("application/json");
            if (headers is not null)
                foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            if (json is not null)
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            else if (method != HttpMethod.Get && method != HttpMethod.Delete)
                req.Content = new StringContent("{}", Encoding.UTF8, "application/json");

            var delay = TimeSpan.FromMilliseconds(Math.Min(8000, 500 << attempt));
            HttpResponseMessage res;
            try
            {
                res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                if (!safe || attempt >= _maxRetries)
                    throw new UsendException(e.Message, "application_error", 0, e);
                await Task.Delay(delay, ct).ConfigureAwait(false);
                continue;
            }

            using (res)
            {
                var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var status = (int)res.StatusCode;
                if (status is >= 200 and < 300)
                {
                    if (string.IsNullOrWhiteSpace(text))
                        return JsonDocument.Parse("{}").RootElement.Clone();
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        return doc.RootElement.Clone();
                    }
                    catch (JsonException e)
                    {
                        throw new UsendException("Invalid JSON in response", "application_error", status, e);
                    }
                }

                var name = "application_error";
                var message = $"HTTP {status}";
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                            name = n.GetString() ?? name;
                        if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                            message = m.GetString() ?? message;
                        // OAuth endpoints answer { error, error_description }
                        if (!doc.RootElement.TryGetProperty("name", out _)
                            && doc.RootElement.TryGetProperty("error", out var oe) && oe.ValueKind == JsonValueKind.String)
                        {
                            name = oe.GetString() ?? name;
                            if (doc.RootElement.TryGetProperty("error_description", out var od) && od.ValueKind == JsonValueKind.String)
                                message = od.GetString() ?? message;
                        }
                    }
                }
                catch (JsonException)
                {
                    // keep the generic error
                }

                var retry = (status == 429 && name == "rate_limit_exceeded") || (safe && status >= 500 && status != 501);
                if (!retry || attempt >= _maxRetries)
                    throw new UsendException(message, name, status);

                if (res.Headers.TryGetValues("retry-after", out var values)
                    && double.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var secs))
                    delay = TimeSpan.FromSeconds(Math.Clamp(secs, 0, 30));
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Downloads a file (attachment or raw message) as bytes. Not retried.</summary>
    internal async Task<byte[]> DownloadAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        req.Headers.UserAgent.ParseAdd("usend-dotnet/" + Version);
        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new UsendException(e.Message, "application_error", 0, e);
        }
        using (res)
        {
            var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var status = (int)res.StatusCode;
            if (status is >= 200 and < 300) return bytes;
            var name = "application_error";
            var message = $"HTTP {status}";
            try
            {
                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString() ?? name;
                    if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? message;
                }
            }
            catch (JsonException)
            {
                // keep the generic error
            }
            throw new UsendException(message, name, status);
        }
    }

    /// <summary>Sending statistics: <c>totals</c> and a <c>daily</c> series. Query: <c>days</c>.</summary>
    public Task<JsonElement> StatsAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, "/stats" + Qs(query), null, null, ct);

    internal static Dictionary<string, string>? Idem(string? key) =>
        string.IsNullOrEmpty(key) ? null : new Dictionary<string, string> { ["Idempotency-Key"] = key };

    // ---- resources ----

    public abstract class Resource
    {
        internal readonly UsendClient C;
        internal Resource(UsendClient c) { C = c; }
    }

    /// <summary>create / list / get / update / delete over one collection.</summary>
    public abstract class CrudResource : Resource
    {
        private readonly string _path;
        internal CrudResource(UsendClient c, string path) : base(c) { _path = path; }

        public Task<JsonElement> CreateAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, _path, body, null, ct);

        public Task<JsonElement> ListAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, _path + Qs(query), null, null, ct);

        public Task<JsonElement> GetAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"{_path}/{Enc(id)}", null, null, ct);

        public Task<JsonElement> UpdateAsync(string id, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"{_path}/{Enc(id)}", body, null, ct);

        public Task<JsonElement> DeleteAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"{_path}/{Enc(id)}", null, null, ct);
    }

    public sealed class EmailsResource : Resource
    {
        public Task<JsonElement> MetricsAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/emails/metrics" + Qs(query), null, null, ct);

        public Task<JsonElement> ShareAsync(string id, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/emails/{Enc(id)}/share", body, null, ct);

        public Task<JsonElement> TestAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/emails/test", body, null, ct);

        public Task<JsonElement> InsightsAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/emails/{Enc(id)}/insights", null, null, ct);

        internal EmailsResource(UsendClient c) : base(c) { }

        /// <summary>Sends an email. A repeated <paramref name="idempotencyKey"/> returns the first result instead of sending twice.</summary>
        public Task<JsonElement> SendAsync(object email, string? idempotencyKey = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, "/emails", email, Idem(idempotencyKey), ct);

        public Task<JsonElement> GetAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/emails/{Enc(id)}", null, null, ct);

        public Task<JsonElement> ListAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, "/emails" + Qs(query), null, null, ct);

        /// <summary>Reschedules a scheduled email.</summary>
        public Task<JsonElement> UpdateAsync(string id, string scheduledAt, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"/emails/{Enc(id)}", new Dictionary<string, object?> { ["scheduled_at"] = scheduledAt }, null, ct);

        public Task<JsonElement> CancelAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/emails/{Enc(id)}/cancel", null, null, ct);

        /// <summary>The email's events (a JSON array), oldest first.</summary>
        public Task<JsonElement> EventsAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/emails/{Enc(id)}/events", null, null, ct);

        public Task<JsonElement> AttachmentsAsync(string emailId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/emails/{Enc(emailId)}/attachments", null, null, ct);

        public Task<JsonElement> AttachmentAsync(string emailId, string attachmentId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/emails/{Enc(emailId)}/attachments/{Enc(attachmentId)}", null, null, ct);
    }

    public sealed class BatchResource : Resource
    {
        internal BatchResource(UsendClient c) : base(c) { }

        /// <param name="validation"><c>"strict"</c> or <c>"permissive"</c> (optional).</param>
        public Task<JsonElement> SendAsync(IEnumerable<object> emails, string? idempotencyKey = null, string? validation = null, CancellationToken ct = default)
        {
            var h = Idem(idempotencyKey) ?? new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(validation)) h["x-batch-validation"] = validation;
            return C.RequestAsync(HttpMethod.Post, "/emails/batch", emails, h, ct);
        }
    }

    /// <summary>Received (inbound) emails.</summary>
    public sealed class ReceivedResource : Resource
    {

        /// <summary>The raw RFC 822 message of a received email.</summary>
        public Task<byte[]> RawAsync(string id, CancellationToken ct = default) =>
            C.DownloadAsync($"/inbound/emails/{Enc(id)}/raw", ct);

        /// <summary>The bytes of a received email's attachment.</summary>
        public Task<byte[]> AttachmentAsync(string id, string attachmentId, CancellationToken ct = default) =>
            C.DownloadAsync($"/inbound/emails/{Enc(id)}/attachments/{Enc(attachmentId)}", ct);

        internal ReceivedResource(UsendClient c) : base(c) { }

        public Task<JsonElement> ListAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, "/inbound/emails" + Qs(query), null, null, ct);

        public Task<JsonElement> GetAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inbound/emails/{Enc(id)}", null, null, ct);
    }

    public sealed class TemplatesResource : CrudResource
    {
        public Task<JsonElement> VersionsAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/templates/{Enc(id)}/versions" + Qs(query), null, null, ct);

        public Task<JsonElement> VersionAsync(string id, string versionId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/templates/{Enc(id)}/versions/{Enc(versionId)}", null, null, ct);

        public Task<JsonElement> RestoreVersionAsync(string id, string versionId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/templates/{Enc(id)}/versions/{Enc(versionId)}/restore", null, null, ct);

        internal TemplatesResource(UsendClient c) : base(c, "/templates") { }

        public Task<JsonElement> PublishAsync(string idOrAlias, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/templates/{Enc(idOrAlias)}/publish", null, null, ct);

        public Task<JsonElement> DuplicateAsync(string idOrAlias, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/templates/{Enc(idOrAlias)}/duplicate", null, null, ct);
    }

    public sealed class DomainsResource : CrudResource
    {
        public Task<JsonElement> CreateClaimAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/domains/claim", body, null, ct);

        public Task<JsonElement> GetClaimAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/domains/claim/{Enc(id)}", null, null, ct);

        public Task<JsonElement> VerifyClaimAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/domains/claim/{Enc(id)}/verify", null, null, ct);

        public Task<JsonElement> InsightsAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/domains/{Enc(id)}/insights", null, null, ct);

        internal DomainsResource(UsendClient c) : base(c, "/domains") { }

        public Task<JsonElement> VerifyAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/domains/{Enc(id)}/verify", null, null, ct);

        /// <summary>Publishes the domain's DNS records at Cloudflare with a one-time API token (never stored).</summary>
        public Task<JsonElement> AutoConfigureAsync(string id, string apiToken, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/domains/{Enc(id)}/auto-configure",
                new Dictionary<string, object?> { ["provider"] = "cloudflare", ["api_token"] = apiToken }, null, ct);
    }

    public sealed class ApiKeysResource : Resource
    {
        public Task<JsonElement> UpdateAsync(string id, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"/api-keys/{Enc(id)}", body, null, ct);

        internal ApiKeysResource(UsendClient c) : base(c) { }

        public Task<JsonElement> CreateAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, "/api-keys", body, null, ct);

        public Task<JsonElement> ListAsync(CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, "/api-keys", null, null, ct);

        public Task<JsonElement> DeleteAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/api-keys/{Enc(id)}", null, null, ct);
    }

    public sealed class SegmentsResource : Resource
    {
        public Task<JsonElement> UpdateAsync(string id, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"/segments/{Enc(id)}", body, null, ct);

        public Task<JsonElement> ContactsAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/segments/{Enc(id)}/contacts" + Qs(query), null, null, ct);

        public Task<JsonElement> MetricsAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/segments/{Enc(id)}/metrics", null, null, ct);

        internal SegmentsResource(UsendClient c) : base(c) { }

        public Task<JsonElement> CreateAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, "/segments", body, null, ct);

        public Task<JsonElement> ListAsync(CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, "/segments", null, null, ct);

        public Task<JsonElement> GetAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/segments/{Enc(id)}", null, null, ct);

        public Task<JsonElement> DeleteAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/segments/{Enc(id)}", null, null, ct);
    }

    public sealed class ContactsResource : CrudResource
    {
        public Task<JsonElement> StatsAsync(CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/contacts/stats", null, null, ct);

        public Task<JsonElement> ImportContactsAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/contacts/import", body, null, ct);

        public Task<JsonElement> CreateImportAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/contacts/imports", body, null, ct);

        public Task<JsonElement> ListImportsAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/contacts/imports" + Qs(query), null, null, ct);

        public Task<JsonElement> GetImportAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/contacts/imports/{Enc(id)}", null, null, ct);

        internal ContactsResource(UsendClient c) : base(c, "/contacts") { }

        public Task<JsonElement> SegmentsAsync(string idOrEmail, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/contacts/{Enc(idOrEmail)}/segments", null, null, ct);

        public Task<JsonElement> AddToSegmentAsync(string idOrEmail, string segmentId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/contacts/{Enc(idOrEmail)}/segments/{Enc(segmentId)}", null, null, ct);

        public Task<JsonElement> RemoveFromSegmentAsync(string idOrEmail, string segmentId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/contacts/{Enc(idOrEmail)}/segments/{Enc(segmentId)}", null, null, ct);

        /// <summary>The contact's topic subscriptions (a JSON array).</summary>
        public Task<JsonElement> TopicsAsync(string idOrEmail, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/contacts/{Enc(idOrEmail)}/topics", null, null, ct);

        /// <summary>Body: <c>{ topics = new[] { new { id = "...", subscription = "opt_in" } } }</c>.</summary>
        public Task<JsonElement> UpdateTopicsAsync(string idOrEmail, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"/contacts/{Enc(idOrEmail)}/topics", body, null, ct);
    }

    public sealed class TopicsResource : CrudResource
    {
        internal TopicsResource(UsendClient c) : base(c, "/topics") { }
    }

    /// <summary>
    /// Short links on the shared tracking host that redirect to a target URL and count clicks. Create with
    /// <c>new { target_url = "https://acme.com/sale", code = "sale" }</c>; update takes <c>target_url</c>, <c>title</c>,
    /// <c>disabled</c> and <c>expires_at</c> (null clears the expiry).
    /// </summary>
    public sealed class ShortLinksResource : CrudResource
    {
        internal ShortLinksResource(UsendClient c) : base(c, "/short-links") { }

        /// <summary>Click statistics for the last <paramref name="days"/> days (1 to 365; null = 30).</summary>
        public Task<JsonElement> StatsAsync(string id, int? days = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/short-links/{Enc(id)}/stats" + Qs(new Dictionary<string, object?> { ["days"] = days }), null, null, ct);
    }

    public sealed class BroadcastsResource : CrudResource
    {

        /// <summary>
        /// Recipients who had an event. <paramref name="type"/> is required: sent, delivered, opened, clicked, bounced,
        /// complained, unsubscribed or suppressed. Rows are <c>{ id, contact_id, email, count?, bounce_type?, clicked_links? }</c>.
        /// Extra query: <c>limit</c>, <c>after</c>, <c>before</c>, <c>email</c>, <c>bounce_type</c>.
        /// </summary>
        public Task<JsonElement> RecipientsAsync(string id, string type, IDictionary<string, object?>? query = null, CancellationToken ct = default)
        {
            var q = new Dictionary<string, object?>(query ?? new Dictionary<string, object?>()) { ["type"] = type };
            return C.RequestAsync(HttpMethod.Get, $"/broadcasts/{Enc(id)}/recipients" + Qs(q), null, null, ct);
        }
        public Task<JsonElement> CancelAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/broadcasts/{Enc(id)}/cancel", null, null, ct);

        public Task<JsonElement> DuplicateAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/broadcasts/{Enc(id)}/duplicate", null, null, ct);

        public Task<JsonElement> ClickedLinksAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/broadcasts/{Enc(id)}/clicked-links", null, null, ct);

        public Task<JsonElement> PerformanceAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/broadcasts/{Enc(id)}/performance", null, null, ct);

        internal BroadcastsResource(UsendClient c) : base(c, "/broadcasts") { }

        /// <summary>Sends now, or at <paramref name="scheduledAt"/> when given.</summary>
        public Task<JsonElement> SendAsync(string id, string? scheduledAt = null, CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?>();
            if (!string.IsNullOrEmpty(scheduledAt)) body["scheduled_at"] = scheduledAt;
            return C.RequestAsync(HttpMethod.Post, $"/broadcasts/{Enc(id)}/send", body, null, ct);
        }

        public Task<JsonElement> TestAsync(string id, string to, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/broadcasts/{Enc(id)}/test", new Dictionary<string, object?> { ["to"] = to }, null, ct);
    }

    public sealed class WebhooksResource : CrudResource
    {
        public Task<JsonElement> ListEventsAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/webhooks/events" + Qs(query), null, null, ct);

        public Task<JsonElement> GetEventAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/webhooks/events/{Enc(id)}", null, null, ct);

        public Task<JsonElement> ReplayEventAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/webhooks/events/{Enc(id)}/replay", null, null, ct);

        public Task<JsonElement> EventAttemptsAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/webhooks/events/{Enc(id)}/attempts" + Qs(query), null, null, ct);

        public Task<JsonElement> RotateSecretAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/webhooks/{Enc(id)}/rotate-secret", null, null, ct);

        internal WebhooksResource(UsendClient c) : base(c, "/webhooks") { }

        public Task<JsonElement> DeliveriesAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/webhooks/{Enc(id)}/deliveries" + Qs(query), null, null, ct);

        public Task<JsonElement> ReplayAsync(string id, string deliveryId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/webhooks/{Enc(id)}/deliveries/{Enc(deliveryId)}/replay", null, null, ct);

        /// <summary>Same as <see cref="Usend.Webhook.Verify"/>.</summary>
        public JsonElement Verify(string payload, IEnumerable<KeyValuePair<string, string>> headers, string secret, int toleranceSeconds = 300) =>
            Usend.Webhook.Verify(payload, headers, secret, toleranceSeconds);
    }

    public sealed class SuppressionsResource : Resource
    {
        public Task<JsonElement> GetAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/suppressions/{Enc(id)}", null, null, ct);

        public Task<JsonElement> BatchCreateAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/suppressions/batch", body, null, ct);

        public Task<JsonElement> BatchRemoveAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/suppressions/batch", body, null, ct);

        internal SuppressionsResource(UsendClient c) : base(c) { }

        public Task<JsonElement> ListAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, "/suppressions" + Qs(query), null, null, ct);

        public Task<JsonElement> CreateAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, "/suppressions", body, null, ct);

        public Task<JsonElement> DeleteAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/suppressions/{Enc(id)}", null, null, ct);
    }

    public sealed class ContactPropertiesResource : CrudResource
    {
        internal ContactPropertiesResource(UsendClient c) : base(c, "/contact-properties") { }

    }

    public sealed class EventsResource : CrudResource
    {
        internal EventsResource(UsendClient c) : base(c, "/events") { }

        public Task<JsonElement> SendAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/events/send", body, null, ct);
    }

    public sealed class AutomationsResource : CrudResource
    {
        internal AutomationsResource(UsendClient c) : base(c, "/automations") { }

        public Task<JsonElement> DuplicateAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/automations/{Enc(id)}/duplicate", null, null, ct);

        public Task<JsonElement> StopAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/automations/{Enc(id)}/stop", null, null, ct);

        public Task<JsonElement> RunsAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/automations/{Enc(id)}/runs" + Qs(query), null, null, ct);

        public Task<JsonElement> RunAsync(string id, string runId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/automations/{Enc(id)}/runs/{Enc(runId)}", null, null, ct);
    }

    public sealed class InboxesResource : CrudResource
    {
        internal InboxesResource(UsendClient c) : base(c, "/inboxes") { }

        public Task<JsonElement> CreateLabelAsync(string id, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/inboxes/{Enc(id)}/labels", body, null, ct);

        public Task<JsonElement> ListLabelsAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/labels" + Qs(query), null, null, ct);

        public Task<JsonElement> GetLabelAsync(string id, string labelId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/labels/{Enc(labelId)}", null, null, ct);

        public Task<JsonElement> UpdateLabelAsync(string id, string labelId, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"/inboxes/{Enc(id)}/labels/{Enc(labelId)}", body, null, ct);

        public Task<JsonElement> DeleteLabelAsync(string id, string labelId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/inboxes/{Enc(id)}/labels/{Enc(labelId)}", null, null, ct);

        public Task<JsonElement> ListThreadsAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/threads" + Qs(query), null, null, ct);

        public Task<JsonElement> GetThreadAsync(string id, string threadId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/threads/{Enc(threadId)}", null, null, ct);

        public Task<JsonElement> UpdateThreadAsync(string id, string threadId, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"/inboxes/{Enc(id)}/threads/{Enc(threadId)}", body, null, ct);

        public Task<JsonElement> DeleteThreadAsync(string id, string threadId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/inboxes/{Enc(id)}/threads/{Enc(threadId)}", null, null, ct);

        public Task<JsonElement> ListThreadEmailsAsync(string id, string threadId, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/threads/{Enc(threadId)}/emails" + Qs(query), null, null, ct);

        public Task<JsonElement> GetThreadEmailAsync(string id, string threadId, string emailId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/threads/{Enc(threadId)}/emails/{Enc(emailId)}", null, null, ct);

        public Task<JsonElement> ReplyAsync(string id, string threadId, string emailId, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/inboxes/{Enc(id)}/threads/{Enc(threadId)}/emails/{Enc(emailId)}/reply", body, null, ct);

        public Task<JsonElement> ForwardAsync(string id, string threadId, string emailId, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/inboxes/{Enc(id)}/threads/{Enc(threadId)}/emails/{Enc(emailId)}/forward", body, null, ct);

        public Task<JsonElement> CreateDraftAsync(string id, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/inboxes/{Enc(id)}/drafts", body, null, ct);

        public Task<JsonElement> ListDraftsAsync(string id, IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/drafts" + Qs(query), null, null, ct);

        public Task<JsonElement> GetDraftAsync(string id, string draftId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/inboxes/{Enc(id)}/drafts/{Enc(draftId)}", null, null, ct);

        public Task<JsonElement> UpdateDraftAsync(string id, string draftId, object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Patch, $"/inboxes/{Enc(id)}/drafts/{Enc(draftId)}", body, null, ct);

        public Task<JsonElement> DeleteDraftAsync(string id, string draftId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Delete, $"/inboxes/{Enc(id)}/drafts/{Enc(draftId)}", null, null, ct);

        public Task<JsonElement> SendDraftAsync(string id, string draftId, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/inboxes/{Enc(id)}/drafts/{Enc(draftId)}/send", null, null, ct);
    }

    public sealed class LogsResource : Resource
    {
        internal LogsResource(UsendClient c) : base(c) { }

        public Task<JsonElement> ListAsync(IDictionary<string, object?>? query = null, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/logs" + Qs(query), null, null, ct);

        public Task<JsonElement> GetAsync(string id, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/logs/{Enc(id)}", null, null, ct);

        public Task<JsonElement> UserAgentsAsync(CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/logs/user-agents", null, null, ct);
    }

    public sealed class ToolsResource : Resource
    {
        internal ToolsResource(UsendClient c) : base(c) { }

        public Task<JsonElement> DmarcCheckAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/tools/dmarc-check", body, null, ct);
    }

    public sealed class OAuthResource : Resource
    {
        internal OAuthResource(UsendClient c) : base(c) { }

        public Task<JsonElement> MetadataAsync(CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Get, $"/.well-known/oauth-authorization-server", null, null, ct);

        public Task<JsonElement> RegisterAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/oauth/register", body, null, ct);

        public Task<JsonElement> TokenAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/oauth/token", body, null, ct);

        public Task<JsonElement> RevokeAsync(object body, CancellationToken ct = default) =>
            C.RequestAsync(HttpMethod.Post, $"/oauth/revoke", body, null, ct);
    }
}
