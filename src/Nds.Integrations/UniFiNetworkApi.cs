using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nds.Integrations;

public sealed record UniFiNetworkOptions(
    Uri ConsoleUri,
    int PageSize = 100,
    int MaximumItems = 1000,
    TimeSpan? MinimumRequestSpacing = null)
{
    public TimeSpan EffectiveRequestSpacing => MinimumRequestSpacing ?? TimeSpan.FromMilliseconds(250);

    public UniFiNetworkOptions Validate()
    {
        ArgumentNullException.ThrowIfNull(ConsoleUri);
        if (!ConsoleUri.IsAbsoluteUri || !string.Equals(ConsoleUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(ConsoleUri.Host) || !string.IsNullOrEmpty(ConsoleUri.UserInfo)
            || ConsoleUri.AbsolutePath is not ("/" or "") || !string.IsNullOrEmpty(ConsoleUri.Query)
            || !string.IsNullOrEmpty(ConsoleUri.Fragment))
        {
            throw new ArgumentException("Use an HTTPS console origin without credentials, path, query, or fragment.", nameof(ConsoleUri));
        }

        if (PageSize is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(PageSize), "UniFi API page size must be between 1 and 200.");
        if (MaximumItems is < 1 or > 2000 || MaximumItems < PageSize)
            throw new ArgumentOutOfRangeException(nameof(MaximumItems), "Maximum inventory must be between the page size and 2000 items.");
        if (EffectiveRequestSpacing < TimeSpan.Zero || EffectiveRequestSpacing > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(MinimumRequestSpacing), "Request spacing must be between zero and 30 seconds.");

        return this;
    }
}

public sealed record UniFiSite(string Id, string Name, string? InternalReference = null);

public sealed record UniFiDevice(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("firmwareVersion")] string? FirmwareVersion,
    [property: JsonPropertyName("ipAddress")] string? IpAddress,
    [property: JsonPropertyName("macAddress")] string? MacAddress,
    [property: JsonPropertyName("supported")] bool? Supported);

public sealed record UniFiClient(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("ipAddress")] string? IpAddress,
    [property: JsonPropertyName("macAddress")] string? MacAddress,
    [property: JsonPropertyName("connectedAt")] DateTimeOffset? ConnectedAt);

public sealed record UniFiWanInterface(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name);

public sealed record UniFiApplicationInfo(string? NetworkVersion);

public enum UniFiFailureKind
{
    MissingCredential,
    Unauthorized,
    Forbidden,
    Unsupported,
    Throttled,
    Timeout,
    NetworkUnavailable,
    InvalidResponse
}

public sealed class UniFiApiException : Exception
{
    public UniFiApiException(UniFiFailureKind kind, string message, HttpStatusCode? statusCode = null,
        TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public UniFiFailureKind Kind { get; }

    public HttpStatusCode? StatusCode { get; }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>
/// Read-only client for the documented local UniFi Network Integration API.
/// It uses fixed GET endpoints only, rejects redirects, and leaves TLS validation enabled.
/// </summary>
public sealed class UniFiNetworkClient : IDisposable
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly UniFiNetworkOptions _options;
    private readonly string? _apiKey;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private long _lastRequestTimestamp;
    private bool _disposed;

    public UniFiNetworkClient(UniFiNetworkOptions options, string? apiKey)
        : this(options, apiKey, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxConnectionsPerServer = 1
        })
    {
    }

    internal UniFiNetworkClient(UniFiNetworkOptions options, string? apiKey, HttpMessageHandler handler)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Validate();
        if (apiKey?.Length > 4096 || apiKey?.Any(char.IsControl) == true)
            throw new ArgumentException("The API key contains invalid characters or is too long.", nameof(apiKey));

        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        _httpClient = new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler)), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public async Task<UniFiApplicationInfo> GetApplicationInfoAsync(CancellationToken cancellationToken = default)
    {
        using var document = await GetJsonAsync("/v1/info", cancellationToken).ConfigureAwait(false);
        return new UniFiApplicationInfo(FindVersion(document.RootElement));
    }

    public Task<IReadOnlyList<UniFiSite>> GetSitesAsync(CancellationToken cancellationToken = default) =>
        GetPagesAsync<UniFiSite>("/v1/sites", cancellationToken);

    public Task<IReadOnlyList<UniFiDevice>> GetAdoptedDevicesAsync(string siteId,
        CancellationToken cancellationToken = default)
    {
        ValidateSiteId(siteId);
        return GetPagesAsync<UniFiDevice>($"/v1/sites/{Uri.EscapeDataString(siteId)}/devices", cancellationToken);
    }

    public Task<IReadOnlyList<UniFiClient>> GetConnectedClientsAsync(string siteId,
        CancellationToken cancellationToken = default)
    {
        ValidateSiteId(siteId);
        return GetPagesAsync<UniFiClient>($"/v1/sites/{Uri.EscapeDataString(siteId)}/clients", cancellationToken);
    }

    public Task<IReadOnlyList<UniFiWanInterface>> GetWanInterfacesAsync(string siteId,
        CancellationToken cancellationToken = default)
    {
        ValidateSiteId(siteId);
        return GetPagesAsync<UniFiWanInterface>($"/v1/sites/{Uri.EscapeDataString(siteId)}/wans", cancellationToken);
    }

    public async Task<(UniFiApplicationInfo Application, IReadOnlyList<UniFiSite> Sites)> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        var application = await GetApplicationInfoAsync(cancellationToken).ConfigureAwait(false);
        var sites = await GetSitesAsync(cancellationToken).ConfigureAwait(false);
        return (application, sites);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _httpClient.Dispose();
        _requestGate.Dispose();
    }

    private async Task<IReadOnlyList<T>> GetPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var results = new List<T>(Math.Min(_options.MaximumItems, _options.PageSize));
        var offset = 0;
        while (results.Count < _options.MaximumItems)
        {
            var pageSize = Math.Min(_options.PageSize, _options.MaximumItems - results.Count);
            using var document = await GetJsonAsync(path, cancellationToken, $"offset={offset}&limit={pageSize}")
                .ConfigureAwait(false);
            var (items, totalCount) = DeserializePage<T>(document.RootElement);
            if (items.Count > pageSize)
                throw new UniFiApiException(UniFiFailureKind.InvalidResponse, "UniFi returned more items than the requested page limit.");

            results.AddRange(items);
            if (items.Count == 0)
                break;
            if (items.Count < pageSize || totalCount is { } total && offset + items.Count >= total)
                break;

            offset += items.Count;
        }

        return results;
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken cancellationToken, string? query = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_apiKey is null)
            throw new UniFiApiException(UniFiFailureKind.MissingCredential, "A UniFi Network API key is required.");

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WaitForRequestSpacingAsync(cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(path, query));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation("X-API-KEY", _apiKey);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new UniFiApiException(UniFiFailureKind.Timeout, "The UniFi console did not respond before the request timeout.",
                    innerException: ex);
            }
            catch (HttpRequestException ex)
            {
                throw new UniFiApiException(UniFiFailureKind.NetworkUnavailable,
                    "The UniFi console could not be reached or its TLS certificate was not trusted.", innerException: ex);
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                    throw CreateStatusException(response);

                try
                {
                    var bytes = await ReadBoundedContentAsync(response.Content, cancellationToken).ConfigureAwait(false);
                    return JsonDocument.Parse(bytes);
                }
                catch (JsonException ex)
                {
                    throw new UniFiApiException(UniFiFailureKind.InvalidResponse,
                        "The UniFi console returned invalid JSON for a documented read request.", response.StatusCode, innerException: ex);
                }
            }
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task WaitForRequestSpacingAsync(CancellationToken cancellationToken)
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastRequestTimestamp != 0)
        {
            var elapsed = Stopwatch.GetElapsedTime(_lastRequestTimestamp, now);
            var remaining = _options.EffectiveRequestSpacing - elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
        }

        _lastRequestTimestamp = Stopwatch.GetTimestamp();
    }

    private Uri BuildRequestUri(string path, string? query)
    {
        var builder = new UriBuilder(_options.ConsoleUri)
        {
            Path = "/proxy/network/integration" + path,
            Query = query ?? string.Empty
        };
        return builder.Uri;
    }

    private static UniFiApiException CreateStatusException(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter?.Delta;
        var statusCode = (int)response.StatusCode;
        var kind = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => UniFiFailureKind.Unauthorized,
            HttpStatusCode.Forbidden => UniFiFailureKind.Forbidden,
            HttpStatusCode.NotFound => UniFiFailureKind.Unsupported,
            HttpStatusCode.TooManyRequests => UniFiFailureKind.Throttled,
            _ => UniFiFailureKind.NetworkUnavailable
        };
        if (statusCode is >= 300 and < 400) kind = UniFiFailureKind.Unsupported;
        var message = kind switch
        {
            UniFiFailureKind.Unauthorized => "UniFi rejected the API key. Check the key and local Network API permissions.",
            UniFiFailureKind.Forbidden => "The API key does not have permission to read this UniFi resource.",
            UniFiFailureKind.Unsupported => "This UniFi Network version or endpoint is unavailable; check its local API documentation.",
            UniFiFailureKind.Throttled => "UniFi is throttling API requests. Wait before refreshing again.",
            _ => "The UniFi console returned an error for a read request."
        };
        return new UniFiApiException(kind, message, response.StatusCode, retryAfter);
    }

    private static async Task<byte[]> ReadBoundedContentAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
            throw new UniFiApiException(UniFiFailureKind.InvalidResponse, "The UniFi API response exceeded the 2 MiB safety limit.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var rented = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(rented.AsMemory(0, rented.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MaximumResponseBytes)
                    throw new UniFiApiException(UniFiFailureKind.InvalidResponse, "The UniFi API response exceeded the 2 MiB safety limit.");
                await buffer.WriteAsync(rented.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static (List<T> Items, int? TotalCount) DeserializePage<T>(JsonElement root)
    {
        var page = root;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var dataObject)
            && dataObject.ValueKind == JsonValueKind.Object && dataObject.TryGetProperty("data", out _))
        {
            page = dataObject;
        }

        if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            throw new UniFiApiException(UniFiFailureKind.InvalidResponse, "The UniFi API response did not contain a documented data page.");
        }

        var items = data.Deserialize<List<T>>(JsonOptions);
        if (items is null || items.Any(static item => item is null))
            throw new UniFiApiException(UniFiFailureKind.InvalidResponse, "The UniFi API returned an empty or invalid data page.");

        int? totalCount = page.TryGetProperty("totalCount", out var totalElement)
            && totalElement.TryGetInt32(out var total) && total >= 0 ? total : null;
        return (items, totalCount);
    }

    private static string? FindVersion(JsonElement element, int depth = 0)
    {
        if (depth > 8 || element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, "applicationVersion", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }

            var nested = FindVersion(property.Value, depth + 1);
            if (!string.IsNullOrWhiteSpace(nested)) return nested;
        }

        if (element.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String)
            return version.GetString();

        return null;
    }

    private static void ValidateSiteId(string siteId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siteId);
        if (!Guid.TryParse(siteId, out _))
            throw new ArgumentException("UniFi site ID must be a UUID returned by GET /v1/sites.", nameof(siteId));
    }
}

