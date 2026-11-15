using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EnterpriseProxy.Tests.Support;

public sealed record RecordedRequest(
    HttpMethod Method,
    Uri Uri,
    IReadOnlyDictionary<string, string[]> Headers,
    string? Body);

/// <summary>
/// Mock destination: records every request that reaches it before answering.
/// Rejection tests assert <c>Assert.Empty(handler.Requests)</c>.
/// </summary>
public sealed class RecordingHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private int _cancellations;

    public IReadOnlyCollection<RecordedRequest> Requests => _requests.ToArray();

    /// <summary>Number of calls that observed their cancellation token being cancelled.</summary>
    public int Cancellations => _cancellations;

    public Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> Responder { get; set; } =
        (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"ok\":true}"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers
            .Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(request.Method, request.RequestUri!, headers, body);
        _requests.Enqueue(recorded);

        try
        {
            return await Responder(recorded, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _cancellations);
            throw;
        }
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>Keeps every log entry (message, structured values, exception) as text for assertions.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries.ToArray();

    public string AllText => string.Join("\n", _entries);

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<string> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = $"{category} {logLevel}: {formatter(state, exception)}";
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                text += " | " + string.Join(", ", values.Select(v => $"{v.Key}={v.Value}"));
            }
            if (exception is not null)
            {
                text += " | " + exception;
            }
            entries.Enqueue(text);
        }
    }
}

public static class HttpExtensions
{
    public static Task<HttpResponseMessage> PostRawAsync(
        this HttpClient client, string body, string contentType = "application/json", Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/proxy/execute")
        {
            Content = new StringContent(body, Encoding.UTF8),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        configure?.Invoke(request);
        return client.SendAsync(request);
    }

    /// <summary>Posts {"clientId": ..., "json": {...}}.</summary>
    public static Task<HttpResponseMessage> ExecuteAsync(
        this HttpClient client, string clientId, object? json = null, Action<HttpRequestMessage>? configure = null) =>
        client.PostRawAsync(
            JsonSerializer.Serialize(new { clientId, json = json ?? new { } }), configure: configure);

    public static async Task<string?> ErrorCodeAsync(this HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    public static string ProxySource(this HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Proxy-Source", out var values) ? values.Single() : "";
}

/// <summary>Client side of the encrypted payload format: base64(nonce[12] || ciphertext || tag[16]), AAD = clientId.</summary>
public static class PayloadEncryptor
{
    public static byte[] Encrypt(byte[] key, string clientId, string plaintext)
    {
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(clientId));
        return [.. nonce, .. cipher, .. tag];
    }

    public static string EncryptToBase64(byte[] key, string clientId, string plaintext) =>
        Convert.ToBase64String(Encrypt(key, clientId, plaintext));
}
