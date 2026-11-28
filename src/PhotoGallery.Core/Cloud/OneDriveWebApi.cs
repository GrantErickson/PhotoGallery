using System.Net;
using System.Text.Json;

namespace PhotoGallery.Core.Cloud;

/// <summary>
/// Requests to OneDrive's web API (the one onedrive.live.com's own pages call) with the web session's Authorization
/// header. The header is kept in memory by <see cref="IOneDriveWebToken"/> and only ever sent to the API host. A request
/// is retried once after a refreshed sign-in, and while OneDrive is busy (then it wasn't applied, so a change can be
/// sent again).
/// </summary>
internal sealed class OneDriveWebApi(IOneDriveWebToken token, HttpMessageHandler? handler, string name, string notConnected)
{
    public const string Host = "my.microsoftpersonalcontent.com";
    public const string Root = $"https://{Host}/_api/v2.1";
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromMinutes(2) };
    private readonly HttpClient _http = handler is null ? Shared : new HttpClient(handler);

    public bool IsConnected => token.IsConnected;

    public Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct) => SendAsync(HttpMethod.Get, url, null, null, ct);

    /// <summary>
    /// Sends the request (with a fresh body from <paramref name="content"/> each try) and returns OneDrive's JSON answer,
    /// or an empty object when it answered without one (204). Not connected or refused: <see cref="OneDriveWebUnavailableException"/>;
    /// any other failure: <see cref="HttpRequestException"/> with the status and OneDrive's own message.
    /// </summary>
    public async Task<JsonDocument> SendAsync(HttpMethod method, string url, Func<HttpContent>? content,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"OneDrive's {name} is only called on its own host.");
        for (var attempt = 1; ; attempt++)
        {
            var auth = await token.GetAsync(forceRefresh: attempt == 2, ct) ?? throw new OneDriveWebUnavailableException(notConnected);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("Authorization", auth);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            foreach (var (header, value) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(header, value);
            if (content is not null) request.Content = content();
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized when attempt == 1:
                    continue; // token expired: refresh once and retry
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    throw new OneDriveWebUnavailableException("OneDrive refused the web session; sign in again in Settings.");
                case HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout
                    when attempt < 5:
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10 * attempt);
                    Log.Info($"OneDrive {name} busy ({(int)response.StatusCode}); waiting {wait.TotalSeconds:0}s");
                    await Task.Delay(wait, ct);
                    continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"OneDrive {name} returned {(int)response.StatusCode}{await ErrorMessageAsync(response, ct)}.", null, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(ct);
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
        }
    }

    /// <summary>The continuation link, only if it stays on the API host (the token is never sent anywhere else).</summary>
    public static string? NextLink(JsonElement root)
    {
        if (Str(root, "@odata.nextLink") is not { } link) return null;
        return Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
               string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase)
            ? link
            : throw new InvalidDataException($"OneDrive returned a continuation link to an unexpected host ({uri?.Host}).");
    }

    public static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>OneDrive's own explanation of an error (<c>{"error":{"message":…}}</c>), if it gave one.</summary>
    private static async Task<string> ErrorMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return json.RootElement.TryGetProperty("error", out var error) && Str(error, "message") is { Length: > 0 } message
                ? $": {(message.Length > 200 ? message[..200] + "…" : message)}"
                : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }
}
