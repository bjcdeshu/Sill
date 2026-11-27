#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Sill.Core.Lyrics.Providers;

/// <summary>
/// <c>FlClash</c> TUN (<c>198.18.0.1</c>) hardened HTTP transport:
/// <list type="bullet">
/// <item><c>2.5s</c> <see cref="SocketsHttpHandler.ConnectTimeout"/></item>
/// <item>Strict <c>&lt;= 4.0s</c> total wall-clock budget across initial attempt + <c>1x</c> TLS EOF retry</item>
/// <item>Automatic <c>1x</c> instant retry exclusively on transient SSL/TLS EOF or socket reset exceptions</item>
/// </list>
/// </summary>
internal sealed class FlClashHttpClient : IDisposable
{
    public const int DefaultConnectTimeoutMs = 2_500;
    public const int StrictMaxRequestTimeoutMs = 4_000;
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public FlClashHttpClient(HttpMessageHandler? customHandler = null, bool disposeHandler = true)
    {
        if (customHandler is not null)
        {
            _httpClient = new HttpClient(customHandler, disposeHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsClient = disposeHandler;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(DefaultConnectTimeoutMs),
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                UseCookies = false
            };

            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsClient = true;
        }

        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Sill/0.1");
    }

    public async Task<string?> SendForStringAsync(
        Func<HttpRequestMessage> requestFactory,
        int timeoutMs,
        CancellationToken cancel,
        bool requireSuccessStatus = false)
    {
        byte[]? bytes = await SendForBytesAsync(requestFactory, timeoutMs, cancel, requireSuccessStatus).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        return Encoding.UTF8.GetString(bytes);
    }

    public async Task<JsonNode?> SendForJsonAsync(
        Func<HttpRequestMessage> requestFactory,
        int timeoutMs,
        CancellationToken cancel,
        bool requireSuccessStatus = false)
    {
        string? raw = await SendForStringAsync(requestFactory, timeoutMs, cancel, requireSuccessStatus).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(raw);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public async Task<byte[]?> SendForBytesAsync(
        Func<HttpRequestMessage> requestFactory,
        int timeoutMs,
        CancellationToken cancel,
        bool requireSuccessStatus = false)
    {
        ArgumentNullException.ThrowIfNull(requestFactory);
        int clampedTimeoutMs = Math.Clamp(timeoutMs > 0 ? timeoutMs : StrictMaxRequestTimeoutMs, 250, StrictMaxRequestTimeoutMs);

        // Single outer budget CTS bounds attempt 0 + 1x TLS retry strictly within <= clampedTimeoutMs (<= 4.0s total).
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budgetCts.CancelAfter(clampedTimeoutMs);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            if (budgetCts.IsCancellationRequested)
            {
                return null;
            }

            try
            {
                using HttpRequestMessage request = requestFactory();
                using HttpResponseMessage response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budgetCts.Token)
                    .ConfigureAwait(false);

                if (requireSuccessStatus && !response.IsSuccessStatusCode)
                {
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                await using Stream stream = await response.Content.ReadAsStreamAsync(budgetCts.Token).ConfigureAwait(false);
                using var ms = new MemoryStream();
                byte[] chunk = new byte[8192];
                int total = 0;

                while (true)
                {
                    int read = await stream.ReadAsync(chunk.AsMemory(), budgetCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > MaxResponseBytes)
                    {
                        return null;
                    }

                    ms.Write(chunk, 0, read);
                }

                return ms.ToArray();
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                // Total per-provider budget expired; fail fast without blocking caller.
                return null;
            }
            catch (Exception ex) when (
                attempt == 0 &&
                !cancel.IsCancellationRequested &&
                !budgetCts.IsCancellationRequested &&
                IsTransientTlsOrEofError(ex))
            {
                // Instant 1x retry (0ms delay) on FlClash TUN SSL handshake EOF / unexpected 0-byte transport drop.
                continue;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or AuthenticationException or SocketException)
            {
                return null;
            }
        }

        return null;
    }

    internal static bool IsTransientTlsOrEofError(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException)
            {
                return true;
            }

            if (cur is SocketException sock &&
                sock.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown)
            {
                return true;
            }

            if (cur is IOException)
            {
                // Covers TLS handshake drops & mid-stream EOF across English and localized (e.g. zh-CN) OS messages.
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
