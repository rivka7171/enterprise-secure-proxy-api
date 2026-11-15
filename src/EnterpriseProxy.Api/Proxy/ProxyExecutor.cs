using System.Security.Cryptography;
using System.Text.Json;
using EnterpriseProxy.Api.Audit;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Errors;
using EnterpriseProxy.Api.Security;
using Microsoft.Extensions.Options;

namespace EnterpriseProxy.Api.Proxy;

public sealed class ProxyExecutor(
    IOptions<ProxyOptions> options,
    IConfigStore configStore,
    AesGcmPayloadDecryptor decryptor,
    UpstreamClient upstreamClient,
    DestinationGate gate,
    IAuditWriter auditWriter,
    TimeProvider time,
    ILogger<ProxyExecutor> logger)
{
    private static readonly TimeSpan AuditCompletionTimeout = TimeSpan.FromSeconds(5);

    public async Task ExecuteAsync(HttpContext http, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var audit = new RequestLog
        {
            CorrelationId = http.TraceIdentifier,
            StartedAtUtc = time.GetUtcNow().UtcDateTime,
            Outcome = AuditOutcome.Rejected,
        };
        try
        {
            await RunAsync(http, audit, ct);
            audit.Outcome = AuditOutcome.Forwarded;
            audit.ProxyStatusCode = http.Response.StatusCode;
            audit.Reason = "forwarded";
        }
        catch (ProxyException ex)
        {
            audit.Outcome = audit.Forwarded ? AuditOutcome.Failed : AuditOutcome.Rejected;
            audit.ProxyStatusCode = ex.Error.Status;
            audit.Reason = ex.Reason;
            await ProblemFactory.WriteAsync(http, ex.Error, ex.Extensions);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            audit.Outcome = AuditOutcome.Cancelled;
            audit.ProxyStatusCode = 499;
            audit.Reason = "caller_cancelled";
            if (!http.Response.HasStarted)
            {
                http.Response.StatusCode = 499;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception {ExceptionType}", ex.GetType().Name);
            audit.Outcome = audit.Forwarded ? AuditOutcome.Failed : AuditOutcome.Rejected;
            audit.ProxyStatusCode = ProxyError.InternalError.Status;
            audit.Reason = ProxyError.InternalError.Code;
            await ProblemFactory.WriteAsync(http, ProxyError.InternalError);
        }
        finally
        {
            await CompleteAuditAsync(audit, started);
        }
    }

    /// <summary>
    /// Audit policy: a request that is going to be forwarded must have its row stored first (see
    /// <see cref="RunAsync"/>). The final state, and the row of any rejected request, is best-effort:
    /// a failure is logged with the same fields and never changes the response.
    /// </summary>
    private async Task CompleteAuditAsync(RequestLog audit, long startedTimestamp)
    {
        audit.CompletedAtUtc = time.GetUtcNow().UtcDateTime;
        audit.DurationMs = (long)time.GetElapsedTime(startedTimestamp).TotalMilliseconds;

        try
        {
            using var timeout = new CancellationTokenSource(AuditCompletionTimeout);
            if (audit.Id == 0)
            {
                await auditWriter.InsertAsync(audit, timeout.Token);
            }
            else
            {
                await auditWriter.UpdateAsync(audit, timeout.Token);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Audit write failed ({ExceptionType}) for {CorrelationId} {OperationKey} {Outcome} {ProxyStatus}",
                ex.GetType().Name, audit.CorrelationId, audit.OperationKey, audit.Outcome, audit.ProxyStatusCode);
        }

        logger.Log(
            audit.Outcome == AuditOutcome.Failed ? LogLevel.Warning : LogLevel.Information,
            "Proxy request {CorrelationId} {OperationKey} {DestinationId} {Outcome} forwarded={Forwarded} proxyStatus={ProxyStatus} upstreamStatus={UpstreamStatus} durationMs={DurationMs} reason={Reason}",
            audit.CorrelationId, audit.OperationKey, audit.DestinationId, audit.Outcome, audit.Forwarded,
            audit.ProxyStatusCode, audit.UpstreamStatusCode, audit.DurationMs, audit.Reason);
    }

    private async Task RunAsync(HttpContext http, RequestLog audit, CancellationToken ct)
    {
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.Headers.Allow = "POST";
            throw new ProxyException(ProxyError.MethodNotAllowed);
        }

        var envelope = await EnvelopeReader.ReadAsync(http.Request, options.Value.MaxEnvelopeBytes, ct);
        audit.OperationKey = envelope.ClientId; // already matched against a strict character set

        var operation = await configStore.GetOperationAsync(envelope.ClientId, ct)
            ?? throw new ProxyException(ProxyError.OperationNotFound);

        if (!operation.Enabled)
        {
            throw new ProxyException(ProxyError.OperationDisabled);
        }

        var destination = operation.Destination;
        if (destination is not { Enabled: true })
        {
            throw new ProxyException(ProxyError.DestinationUnavailable, destination is null ? "destination_missing" : "destination_disabled");
        }

        audit.DestinationId = destination.Id;

        var invalid = ConfigValidator.Check(operation) ?? ConfigValidator.Check(destination);
        if (invalid is not null)
        {
            throw new ProxyException(ProxyError.InvalidConfiguration, invalid);
        }

        if (envelope.BodyBytes > operation.MaxRequestBytes)
        {
            throw new ProxyException(ProxyError.RequestTooLarge, "over_operation_limit");
        }

        var parameters = ParameterValidator.Validate(operation, ReadParameters(operation, envelope));
        var target = UpstreamUrlBuilder.Build(operation, destination, parameters);
        var headers = HeaderFilter.SelectRequestHeaders(http.Request.Headers, operation.AllowedHeaders);

        // Every check has passed. From here on the destination may be contacted.
        var call = new UpstreamCall(
            new HttpMethod(operation.Method),
            target,
            headers,
            RequestBodyBuilder.Build(operation.Method, parameters),
            http.TraceIdentifier,
            TimeSpan.FromSeconds(operation.TimeoutSeconds ?? destination.TimeoutSeconds),
            destination.AllowPrivateAddress);

        // The concurrency limit comes before the audit row: refusing here costs no database write.
        using var slot = gate.TryEnter(destination)
            ?? throw new ProxyException(ProxyError.DestinationBusy, "destination_at_max_concurrency");

        // Mandatory audit: if the row cannot be stored the request is refused, so nothing is
        // forwarded without a trace.
        // The stored row reads "in progress" until the final state is written, so a crash in between
        // leaves a visible Failed/in_progress row rather than a misleading one.
        audit.Forwarded = true;
        audit.Outcome = AuditOutcome.Failed;
        audit.Reason = "in_progress";
        try
        {
            await auditWriter.InsertAsync(audit, ct);
        }
        catch (Exception ex)
        {
            audit.Forwarded = false; // nothing was sent
            if (ex is OperationCanceledException)
            {
                throw;
            }

            logger.LogError("Audit store unavailable ({ExceptionType}) for {CorrelationId}", ex.GetType().Name, audit.CorrelationId);
            throw new ProxyException(ProxyError.AuditUnavailable, "audit_store_failed");
        }

        using var upstream = await upstreamClient.SendAsync(call, ct);
        audit.UpstreamStatusCode = (int)upstream.Message.StatusCode;
        await RelayAsync(http, upstream, destination, ct);
    }

    private IReadOnlyDictionary<string, JsonElement> ReadParameters(OperationConfig operation, Envelope envelope)
    {
        if (!operation.RequiresEncryption)
        {
            return envelope.Json ?? throw new ProxyException(ProxyError.InvalidEnvelope, "encrypted_payload_not_expected");
        }

        if (envelope.EncryptedPayload is null)
        {
            throw new ProxyException(ProxyError.InvalidEncryptedPayload, "plaintext_sent_to_encrypted_operation");
        }

        var plaintext = decryptor.Decrypt(operation.Encryption!, envelope.ClientId, envelope.EncryptedPayload);
        try
        {
            return JsonObjectReader.Parse(plaintext, ProxyError.InvalidEncryptedPayload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Upstream 2xx/4xx pass through. 3xx and 5xx become a proxy error that names only the status,
    /// never the upstream body. The body is streamed through a byte limit; nothing is written to
    /// the caller until the first chunk has been read and checked.
    /// </summary>
    private static async Task RelayAsync(HttpContext http, UpstreamResponse upstream, DestinationConfig destination, CancellationToken ct)
    {
        var message = upstream.Message;
        var status = (int)message.StatusCode;
        var upstreamStatus = new Dictionary<string, object?> { ["upstreamStatus"] = status };

        if (status is >= 300 and < 400)
        {
            throw new ProxyException(ProxyError.UpstreamRedirect, $"upstream_{status}", upstreamStatus);
        }

        if (status >= 500)
        {
            throw new ProxyException(ProxyError.UpstreamError, $"upstream_{status}", upstreamStatus);
        }

        var limit = destination.MaxResponseBytes;
        var declaredLength = message.Content.Headers.ContentLength;
        if (declaredLength > limit)
        {
            throw new ProxyException(ProxyError.ResponseTooLarge, "declared_length_over_limit");
        }

        var started = false;
        var buffer = new byte[16 * 1024];
        long total = 0;
        try
        {
            await using var source = await message.Content.ReadAsStreamAsync(upstream.Token);
            int read;
            while ((read = await source.ReadAsync(buffer, upstream.Token)) > 0)
            {
                total += read;
                if (total > limit)
                {
                    throw new ProxyException(ProxyError.ResponseTooLarge, "streamed_length_over_limit");
                }

                if (!started)
                {
                    WriteHead(http, message, declaredLength);
                    started = true;
                }

                await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            if (!started)
            {
                WriteHead(http, message, declaredLength);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (started)
        {
            // Headers may already be on the wire: the only honest signal left is to drop the connection.
            http.Abort();
            throw ex switch
            {
                ProxyException => ex,
                OperationCanceledException => new ProxyException(ProxyError.UpstreamTimeout, "timeout_while_streaming"),
                _ => new ProxyException(ProxyError.UpstreamConnectionFailed, "failed_while_streaming"),
            };
        }
        catch (OperationCanceledException)
        {
            throw new ProxyException(ProxyError.UpstreamTimeout, "timeout_before_body");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ProxyException(ProxyError.UpstreamConnectionFailed, "failed_before_body");
        }
    }

    private static void WriteHead(HttpContext http, HttpResponseMessage message, long? declaredLength)
    {
        var response = http.Response;
        response.StatusCode = (int)message.StatusCode;
        foreach (var header in message.Headers.Concat(message.Content.Headers))
        {
            if (HeaderFilter.IsAllowedResponseHeader(header.Key))
            {
                response.Headers[header.Key] = header.Value.ToArray();
            }
        }

        response.Headers[ProxyError.SourceHeader] = "upstream";
        if (declaredLength is not null)
        {
            response.ContentLength = declaredLength;
        }
    }
}

public sealed class ProxyOptions
{
    public const string Section = "Proxy";

    /// <summary>How long a loaded operation (with its destination and rules) is served from memory.</summary>
    public int ConfigCacheSeconds { get; set; } = 30;

    /// <summary>Hard cap on the incoming envelope, applied before the operation is known.</summary>
    public int MaxEnvelopeBytes { get; set; } = 1_048_576;

    public RateLimitOptions RateLimit { get; set; } = new();
}

public sealed class RateLimitOptions
{
    public int PermitLimit { get; set; } = 100;
    public int WindowSeconds { get; set; } = 60;
}
