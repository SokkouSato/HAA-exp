using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Haa.Core.EngineBridge;

public sealed class EngineBridgeException : Exception
{
    public string ErrorCode { get; }
    public int? RpcCode { get; }

    public EngineBridgeException(
        string errorCode,
        string message,
        int? rpcCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        RpcCode = rpcCode;
    }
}

/// <summary>
/// 4-byte little-endian length-prefixed UTF-8 framing matching HAA-engine's
/// Named Pipe wire protocol (up to 4 MiB per frame).
/// </summary>
public static class EngineBridgeFraming
{
    public const int MaxFrameBytes = 4 * 1024 * 1024; // 4 MiB
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task WriteFrameAsync(
        Stream stream,
        string payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(payload);

        var body = Utf8NoBom.GetBytes(payload);
        if (body.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException(
                $"IPC frame size {body.Length} bytes exceeds maximum {MaxFrameBytes} bytes.");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new byte[4];
        var headerRead = await ReadExactAsync(stream, header, 4, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0)
            return null;
        if (headerRead < 4)
            throw new EndOfStreamException("Unexpected EOF while reading 4-byte IPC frame header.");

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length > MaxFrameBytes)
        {
            throw new InvalidDataException(
                $"Incoming IPC frame length {length} exceeds maximum {MaxFrameBytes} bytes.");
        }

        if (length == 0)
            return "";

        var bodyLength = (int)length;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(bodyLength, 4096));
        try
        {
            var bodyRead = await ReadExactAsync(stream, buffer, bodyLength, cancellationToken).ConfigureAwait(false);
            if (bodyRead < bodyLength)
            {
                throw new EndOfStreamException(
                    $"Unexpected EOF while reading IPC frame body ({bodyRead}/{bodyLength} bytes).");
            }

            return Utf8NoBom.GetString(buffer, 0, bodyRead);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<int> ReadExactAsync(
        Stream stream,
        byte[] buffer,
        int count,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(
                buffer.AsMemory(total, count - total),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return total;
            total += read;
        }

        return total;
    }
}

/// <summary>
/// Thin opt-in Named Pipe JSON-RPC 2.0 client for talking to a running HAA-engine host.
/// Enforces PipeOptions.CurrentUserOnly and 4-byte LE length-prefixed framing (up to 4 MiB).
/// </summary>
public sealed class HaaEnginePipeClient : IHaaEngineClient
{
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _requestTimeout;

    public HaaEnginePipeClient(
        string pipeName,
        TimeSpan? connectTimeout = null,
        TimeSpan? requestTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name must not be empty.", nameof(pipeName));

        _pipeName = pipeName.Trim();
        _connectTimeout = ValidateTimeout(connectTimeout ?? DefaultConnectTimeout, nameof(connectTimeout));
        _requestTimeout = ValidateTimeout(requestTimeout ?? DefaultRequestTimeout, nameof(requestTimeout));
    }

    public static HaaEnginePipeClient ForInstallDirectory(
        string? installDirectory = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? requestTimeout = null)
        => new(
            EngineBridgeAddressing.BuildEnginePipeName(installDirectory),
            connectTimeout,
            requestTimeout);

    public string PipeName => _pipeName;

    public async Task<bool> IsHostAvailableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var ping = await CallAsync<object?, EnginePingResult>(
                "host.ping",
                parameters: null,
                paramsTypeInfo: null,
                resultTypeInfo: EngineBridgeJsonContext.Default.EnginePingResult,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return ping.Ok;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public Task<EngineCatalogDescribeResult> DescribeCatalogAsync(
        string languageCode = "zh_cn",
        CancellationToken cancellationToken = default)
    {
        var effectiveLang = string.IsNullOrWhiteSpace(languageCode) ? "zh_cn" : languageCode.Trim();
        return CallAsync(
            "catalog.describe",
            new EngineCatalogDescribeParams(effectiveLang),
            EngineBridgeJsonContext.Default.EngineCatalogDescribeParams,
            EngineBridgeJsonContext.Default.EngineCatalogDescribeResult,
            cancellationToken);
    }

    public Task<EngineStateSnapshot> GetStateSnapshotAsync(
        CancellationToken cancellationToken = default)
        => CallAsync<object?, EngineStateSnapshot>(
            "state.snapshot",
            parameters: null,
            paramsTypeInfo: null,
            resultTypeInfo: EngineBridgeJsonContext.Default.EngineStateSnapshot,
            cancellationToken: cancellationToken);

    public Task<EngineDiagnosticReport> InspectDiagnosticsAsync(
        CancellationToken cancellationToken = default)
        => CallAsync<object?, EngineDiagnosticReport>(
            "diagnose.inspect",
            parameters: null,
            paramsTypeInfo: null,
            resultTypeInfo: EngineBridgeJsonContext.Default.EngineDiagnosticReport,
            cancellationToken: cancellationToken);

    public Task<EngineInventoryQueryResult> QueryInventoryAsync(
        EngineInventoryQueryRequest? request = null,
        CancellationToken cancellationToken = default)
        => CallAsync(
            "inventory.query",
            request ?? new EngineInventoryQueryRequest(),
            EngineBridgeJsonContext.Default.EngineInventoryQueryRequest,
            EngineBridgeJsonContext.Default.EngineInventoryQueryResult,
            cancellationToken);

    public Task<EngineRunPreviewResult> PreviewRunAsync(
        EngineRunDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return CallAsync(
            "run.preview",
            draft,
            EngineBridgeJsonContext.Default.EngineRunDraft,
            EngineBridgeJsonContext.Default.EngineRunPreviewResult,
            cancellationToken);
    }

    public Task<EngineRunSubmitResult> SubmitRunAsync(
        EngineRunSubmitRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CallAsync(
            "run.submit",
            request,
            EngineBridgeJsonContext.Default.EngineRunSubmitRequest,
            EngineBridgeJsonContext.Default.EngineRunSubmitResult,
            cancellationToken);
    }

    public Task<EngineRunCancelResult> CancelRunAsync(
        EngineRunCancelRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CallAsync(
            "run.cancel",
            request,
            EngineBridgeJsonContext.Default.EngineRunCancelRequest,
            EngineBridgeJsonContext.Default.EngineRunCancelResult,
            cancellationToken);
    }

    public Task<EngineEventsReadResult> ReadEventsAsync(
        EngineEventsReadRequest? request = null,
        CancellationToken cancellationToken = default)
        => CallAsync(
            "events.read",
            request ?? new EngineEventsReadRequest(),
            EngineBridgeJsonContext.Default.EngineEventsReadRequest,
            EngineBridgeJsonContext.Default.EngineEventsReadResult,
            cancellationToken);

    internal async Task<TResult> CallAsync<TParams, TResult>(
        string method,
        TParams? parameters,
        JsonTypeInfo<TParams>? paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(method))
            throw new ArgumentException("RPC method must not be empty.", nameof(method));

        cancellationToken.ThrowIfCancellationRequested();

        await using var pipe = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_connectTimeout);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {_connectTimeout.TotalMilliseconds:F0} ms connecting to HAA engine pipe '{_pipeName}'.");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new EngineBridgeException(
                "PRIVILEGE_MISMATCH",
                "Cannot connect to HAA engine pipe due to privilege or ACL mismatch. Align elevation level with the running host.",
                innerException: ex);
        }

        JsonElement? paramElement = null;
        if (parameters is not null && paramsTypeInfo is not null)
        {
            var paramBytes = JsonSerializer.SerializeToUtf8Bytes(parameters, paramsTypeInfo);
            using var doc = JsonDocument.Parse(paramBytes);
            paramElement = doc.RootElement.Clone();
        }

        var requestId = Guid.NewGuid().ToString("N");
        var req = new EngineRpcRequest("2.0", requestId, method, paramElement);
        var reqJson = JsonSerializer.Serialize(req, EngineBridgeJsonContext.Default.EngineRpcRequest);

        string? respJson;
        try
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(_requestTimeout);

            await EngineBridgeFraming.WriteFrameAsync(pipe, reqJson, requestCts.Token).ConfigureAwait(false);
            respJson = await EngineBridgeFraming.ReadFrameAsync(pipe, requestCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {_requestTimeout.TotalMilliseconds:F0} ms waiting for HAA engine RPC '{method}' on pipe '{_pipeName}'.");
        }

        if (respJson is null)
            throw new EngineBridgeException("EOF", "Pipe server closed connection before sending a response.");

        EngineRpcResponse? resp;
        try
        {
            resp = JsonSerializer.Deserialize(respJson, EngineBridgeJsonContext.Default.EngineRpcResponse);
        }
        catch (JsonException ex)
        {
            throw new EngineBridgeException(
                "INVALID_RESPONSE",
                $"Failed to parse JSON-RPC response for method '{method}': {ex.Message}",
                innerException: ex);
        }

        if (resp is null)
            throw new EngineBridgeException("INVALID_RESPONSE", "Empty JSON-RPC response.");

        if (resp.Id is not null && !string.Equals(resp.Id, requestId, StringComparison.Ordinal))
        {
            throw new EngineBridgeException(
                "ID_MISMATCH",
                $"JSON-RPC response id '{resp.Id}' did not match request id '{requestId}'.");
        }

        if (resp.Error is not null)
        {
            throw new EngineBridgeException(
                resp.Error.ErrorCode ?? "RPC_ERROR",
                resp.Error.Message,
                resp.Error.Code);
        }

        if (!resp.Result.HasValue || resp.Result.Value.ValueKind == JsonValueKind.Null)
            throw new EngineBridgeException("EMPTY_RESULT", "JSON-RPC response contained neither result nor error.");

        var result = resp.Result.Value.Deserialize(resultTypeInfo);
        if (result is null)
        {
            throw new EngineBridgeException(
                "DESERIALIZE_FAILED",
                $"Failed to deserialize result for method '{method}'.");
        }

        return result;
    }

    private static TimeSpan ValidateTimeout(TimeSpan timeout, string paramName)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(paramName, timeout, "Timeout must be positive.");
        return timeout;
    }
}
