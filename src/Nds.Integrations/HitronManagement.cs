using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Nds.Integrations;

public sealed record HitronManagementOptions(Uri DeviceUri, TimeSpan? Timeout = null)
{
    public TimeSpan EffectiveTimeout => Timeout ?? TimeSpan.FromSeconds(3);

    public HitronManagementOptions Validate()
    {
        ArgumentNullException.ThrowIfNull(DeviceUri);
        if (!DeviceUri.IsAbsoluteUri || DeviceUri.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(DeviceUri.Host) || !string.IsNullOrEmpty(DeviceUri.UserInfo)
            || DeviceUri.AbsolutePath is not ("/" or "") || !string.IsNullOrEmpty(DeviceUri.Query)
            || !string.IsNullOrEmpty(DeviceUri.Fragment) || !IsLikelyLocalHost(DeviceUri.IdnHost))
        {
            throw new ArgumentException("Enter the local HT-EM4 management address using HTTP or HTTPS, without credentials, path, query, or fragment.", nameof(DeviceUri));
        }

        if (EffectiveTimeout < TimeSpan.FromMilliseconds(100) || EffectiveTimeout > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Management checks must time out between 100 ms and 10 seconds.");

        return this;
    }

    private static bool IsLikelyLocalHost(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal)
                return true;

            var bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return bytes[0] == 10
                    || bytes[0] == 172 && bytes[1] is >= 16 and <= 31
                    || bytes[0] == 192 && bytes[1] == 168
                    || bytes[0] == 169 && bytes[1] == 254;
            }

            return address.AddressFamily == AddressFamily.InterNetworkV6 && (bytes[0] & 0xfe) == 0xfc;
        }

        var normalized = host.TrimEnd('.');
        return normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("rev_a1000000", StringComparison.OrdinalIgnoreCase)
            || !normalized.Contains('.')
            || normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }
}

public enum HitronManagementState
{
    ManagementPageDetected,
    AuthenticationRequired,
    RedirectNotFollowed,
    UnsupportedResponse,
    ResponseTooLarge,
    InvalidResponse,
    Timeout,
    NetworkUnavailable
}

public sealed record HitronManagementCheck(DateTimeOffset CheckedAtUtc, string DeviceAddress,
    HitronManagementState State, string Summary, int? StatusCode = null, string? AuthenticationScheme = null);

/// <summary>
/// Capability check for the documented HT-EM4 browser-management root. It never authenticates,
/// follows redirects, parses device metrics, or sends requests to anything except the configured root.
/// </summary>
public sealed class HitronManagementClient : IDisposable
{
    private const int MaximumResponseBytes = 256 * 1024;
    private readonly HitronManagementOptions _options;
    private readonly HttpClient _httpClient;
    private bool _disposed;

    public HitronManagementClient(HitronManagementOptions options)
        : this(options, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            MaxConnectionsPerServer = 1
        })
    {
    }

    internal HitronManagementClient(HitronManagementOptions options, HttpMessageHandler handler)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Validate();
        _httpClient = new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler)), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<HitronManagementCheck> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.EffectiveTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, _options.DeviceUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var scheme = response.Headers.WwwAuthenticate.FirstOrDefault()?.Scheme;
                return Result(HitronManagementState.AuthenticationRequired,
                    "The management page responded but requires authentication. Studio does not send or store device credentials; use the vendor GUI manually.",
                    statusCode, scheme);
            }

            if (statusCode is >= 300 and < 400)
                return Result(HitronManagementState.RedirectNotFollowed,
                    "The management page requested a redirect. Studio did not follow it.", statusCode);

            if (!response.IsSuccessStatusCode)
                return Result(HitronManagementState.UnsupportedResponse,
                    "The configured address returned an HTTP error. Check the local management address and firmware GUI availability.", statusCode);

            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                return Result(HitronManagementState.UnsupportedResponse,
                    "The configured address did not return an HTML management page. No response data was stored.", statusCode);

            var bytes = await ReadBoundedContentAsync(response.Content, timeout.Token).ConfigureAwait(false);
            string html;
            try { html = new UTF8Encoding(false, true).GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }

            return html.Contains("HT-EM4", StringComparison.OrdinalIgnoreCase)
                ? Result(HitronManagementState.ManagementPageDetected,
                    "An HT-EM4 management page responded. The vendor does not publish a machine-readable status format, so telemetry remains manual.", statusCode)
                : Result(HitronManagementState.UnsupportedResponse,
                    "An HTML page responded, but it did not identify itself as an HT-EM4 page. No telemetry was inferred or stored.", statusCode);
        }
        catch (ResponseTooLargeException)
        {
            return Result(HitronManagementState.ResponseTooLarge,
                "The management page exceeded the 256 KiB response limit.");
        }
        catch (DecoderFallbackException)
        {
            return Result(HitronManagementState.InvalidResponse,
                "The management page did not contain valid UTF-8 HTML.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result(HitronManagementState.Timeout,
                "The local management page did not respond before the configured timeout.");
        }
        catch (HttpRequestException)
        {
            return Result(HitronManagementState.NetworkUnavailable,
                "The local management page could not be reached or its TLS certificate was not trusted.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _httpClient.Dispose();
    }

    private HitronManagementCheck Result(HitronManagementState state, string summary,
        int? statusCode = null, string? authenticationScheme = null) =>
        new(DateTimeOffset.UtcNow, _options.DeviceUri.ToString(), state, summary, statusCode, authenticationScheme);

    private static async Task<byte[]> ReadBoundedContentAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
            throw new ResponseTooLargeException();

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
                    throw new ResponseTooLargeException();
                await buffer.WriteAsync(rented.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private sealed class ResponseTooLargeException : Exception { }
}

