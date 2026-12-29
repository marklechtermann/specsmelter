using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Trackers;

/// <summary>Small JSON-over-HTTP helper shared by the GitHub and Azure DevOps adapters.</summary>
/// <param name="asksForChanges">
/// Keeps the last answers and asks the host only whether something changed. GitHub does not count the
/// answer "nothing changed" against the requests per hour, so SpecSmelter may ask often.
/// </param>
public sealed class RestClient(
    HttpClient http, Func<CancellationToken, Task<AccessToken>> tokenSource, IReadOnlyDictionary<string, string>? defaultHeaders = null, bool asksForChanges = false)
{
    private const int MaxAnswers = 400;
    private const int MaxAnswerLength = 500_000;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, Answer> _answers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Allowance> _allowances = new(StringComparer.Ordinal);
    private long _uses;

    private sealed record Answer(string Tag, string Text)
    {
        public long LastUse { get; set; }
    }

    /// <summary>What the host said last about one kind of requests.</summary>
    private sealed record Allowance(long Limit, long Left, DateTimeOffset Until);

    public static readonly string UserAgent = "specsmelter/" + (typeof(RestClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    public async Task<JsonNode?> SendAsync(HttpMethod method, string url, object? body, CancellationToken cancellationToken, string contentType = "application/json", bool allowNotFound = false)
    {
        var (status, node, _) = await SendRawAsync(method, url, body, cancellationToken, contentType);
        if (status == HttpStatusCode.NotFound)
        {
            return allowNotFound ? null : throw new TrackerException($"{method} {RedactUrl(url)} returned 404 Not Found.");
        }

        return node;
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseHeaders Headers)> SendRawAsync(
        HttpMethod method, string url, object? body, CancellationToken cancellationToken, string contentType = "application/json", bool throwOnError = true)
    {
        var token = await tokenSource(cancellationToken);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Authorization", token.AuthorizationHeader);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        if (defaultHeaders is not null)
        {
            foreach (var (key, value) in defaultHeaders)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (body is not null)
        {
            var json = body is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, Encoding.UTF8);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        var known = asksForChanges && method == HttpMethod.Get ? Recall(url) : null;
        if (known is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", known.Tag);
        }

        using var response = await SendAsync(request, cancellationToken);
        NoteAllowance(response.Headers);
        var unchanged = known is not null && response.StatusCode == HttpStatusCode.NotModified;
        var text = unchanged ? known!.Text : await response.Content.ReadAsStringAsync(cancellationToken);
        if (asksForChanges && method == HttpMethod.Get && response.StatusCode == HttpStatusCode.OK)
        {
            Keep(url, response.Headers, text);
        }

        JsonNode? parsed = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                parsed = null;
            }
        }

        if (unchanged)
        {
            return (HttpStatusCode.OK, parsed, response.Headers);
        }

        if (throwOnError && !response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
        {
            var snippet = text.Length > 400 ? text[..400] : text;
            throw new TrackerException($"{method} {RedactUrl(url)} returned {(int)response.StatusCode} {response.ReasonPhrase}: {snippet}");
        }

        return (response.StatusCode, parsed, response.Headers);
    }

    /// <summary>Less than a fifth of the requests that the host allows in this period is left.</summary>
    public bool IsNearLimit(DateTimeOffset now)
    {
        lock (_sync)
        {
            return _allowances.Values.Any(a => a.Until > now && a.Left * 5 < a.Limit);
        }
    }

    private void NoteAllowance(HttpResponseHeaders headers)
    {
        if (Number("X-RateLimit-Limit") is not { } limit || Number("X-RateLimit-Remaining") is not { } left || Number("X-RateLimit-Reset") is not { } reset)
        {
            return;
        }

        var kind = headers.TryGetValues("X-RateLimit-Resource", out var names) ? names.First() : "";
        lock (_sync)
        {
            _allowances[kind] = new Allowance(limit, left, DateTimeOffset.FromUnixTimeSeconds(reset));
        }

        long? Number(string name) =>
            headers.TryGetValues(name, out var values) && long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= int.MaxValue ? number : null;
    }

    private Answer? Recall(string url)
    {
        lock (_sync)
        {
            if (!_answers.TryGetValue(url, out var answer))
            {
                return null;
            }

            answer.LastUse = ++_uses;
            return answer;
        }
    }

    private void Keep(string url, HttpResponseHeaders headers, string text)
    {
        lock (_sync)
        {
            if (!headers.TryGetValues("ETag", out var tags) || text.Length > MaxAnswerLength)
            {
                _answers.Remove(url);
                return;
            }

            _answers[url] = new Answer(tags.First(), text) { LastUse = ++_uses };
            if (_answers.Count > MaxAnswers)
            {
                _answers.Remove(_answers.MinBy(a => a.Value.LastUse).Key);
            }
        }
    }

    /// <summary>Sends a GraphQL query. Errors in the answer are exceptions.</summary>
    public async Task<JsonNode?> GraphQlAsync(string url, string query, JsonObject variables, string what, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Post, url, new JsonObject { ["query"] = query, ["variables"] = variables }, cancellationToken);
        return result?["errors"] is JsonArray { Count: > 0 } errors
            ? throw new TrackerException($"{what} failed: {errors.ToJsonString()}")
            : result;
    }

    /// <summary>Reads plain text, for example a build log. Returns null when the server does not give it.</summary>
    public async Task<string?> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        var token = await tokenSource(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", token.AuthorizationHeader);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        using var response = await SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(cancellationToken) : null;
    }

    /// <summary>A timeout of the client is an error of the host, not a wish to stop SpecSmelter.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TrackerException($"{request.Method} {RedactUrl(request.RequestUri!.ToString())} got no answer in time.");
        }
    }

    private static string RedactUrl(string url)
    {
        var q = url.IndexOf('?', StringComparison.Ordinal);
        return q < 0 ? url : url[..q];
    }
}

internal static class JsonNodeExtensions
{
    public static string Str(this JsonNode? node, string property) =>
        node?[property] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    public static string? StrOrNull(this JsonNode? node, string property) =>
        node?[property] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static int Int(this JsonNode? node, string property) =>
        node?[property] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    public static DateTimeOffset Time(this JsonNode? node, string property) =>
        DateTimeOffset.TryParse(node.Str(property), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : DateTimeOffset.MinValue;

    public static bool Bool(this JsonNode? node, string property) =>
        node?[property] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static IEnumerable<JsonNode> Items(this JsonNode? node) =>
        node is JsonArray array ? array.Where(x => x is not null).Select(x => x!) : [];
}
