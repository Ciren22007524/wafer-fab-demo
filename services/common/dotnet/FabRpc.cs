using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace FabBus;

internal sealed record RpcResult(bool Ok, object? Result, string? Error, object? Detail, bool Remember)
{
    public static RpcResult Success(object? result) => new(true, result, null, null, true);
    public static RpcResult Failure(string error, object? detail = null, bool remember = true) =>
        new(false, null, error, detail, remember);
}

internal sealed class RpcClient(Uri uri)
{
    private const string ReplyTo = "amq.rabbitmq.reply-to";

    public async Task<JsonElement> CallAsync(string target, string operation, object args, TimeSpan timeout,
        CancellationToken cancellation, string? commandId = null)
    {
        commandId ??= Guid.NewGuid().ToString();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var started = Stopwatch.GetTimestamp();
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var factory = new ConnectionFactory { Uri = uri, AutomaticRecoveryEnabled = false };
        try
        {
            await using var connection = await factory.CreateConnectionAsync(token);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                if (delivery.BasicProperties.CorrelationId == commandId)
                {
                    try
                    {
                        var reply = JsonSerializer.Deserialize<JsonElement>(delivery.Body.Span);
                        if (reply.ValueKind == JsonValueKind.Object)
                            completion.TrySetResult(reply);
                        else
                            completion.TrySetException(new JsonException("RPC reply must be an object"));
                    }
                    catch (JsonException error)
                    {
                        completion.TrySetException(error);
                    }
                }
                return Task.CompletedTask;
            };
            await channel.BasicConsumeAsync(ReplyTo, true, consumer, token);
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"{target} {operation} {commandId}: no time left to publish");
            var properties = new BasicProperties
            {
                ContentType = "application/json", MessageId = commandId, CorrelationId = commandId,
                ReplyTo = ReplyTo, Type = operation, UserId = factory.UserName,
                Expiration = Math.Ceiling(remaining.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
            };
            await channel.BasicPublishAsync("fab.rpc", target, false, properties,
                JsonSerializer.SerializeToUtf8Bytes(new { commandId, operation, args }, RpcServer.Json), token);
            return await completion.Task.WaitAsync(token);
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"{target} {operation} {commandId}: no reply in {timeout.TotalSeconds:g} s", error);
        }
    }
}

internal sealed class RpcServer(Uri uri, string queue, IReadOnlySet<string> callers,
    Func<string, JsonElement, CancellationToken, Task<RpcResult>> handle, Action<string> log,
    Func<string, string, bool>? allowed = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int Capacity = 1000;
    private volatile IChannel? activeChannel;

    public bool Connected => activeChannel is { IsOpen: true };
    private readonly Dictionary<(string User, string Id), byte[]> replies = new();
    private readonly Queue<(string User, string Id)> order = new();

    public async Task RunAsync(CancellationToken cancellation)
    {
        var factory = new ConnectionFactory { Uri = uri, AutomaticRecoveryEnabled = false };
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await using var connection = await factory.CreateConnectionAsync(cancellation);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellation);
                await channel.QueueDeclarePassiveAsync(queue, cancellation);
                await channel.BasicQosAsync(0, 1, false, cancellation);
                var consumer = new AsyncEventingBasicConsumer(channel);
                var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
                consumer.ReceivedAsync += async (_, delivery) =>
                {
                    try { await DeliverAsync(channel, delivery, cancellation); }
                    catch (Exception error) { failed.TrySetResult(error); }
                };
                await channel.BasicConsumeAsync(queue, false, consumer, cancellation);
                activeChannel = channel;
                log($"RPC ready: {queue}");
                while (channel.IsOpen && connection.IsOpen && !failed.Task.IsCompleted)
                    await Task.WhenAny(Task.Delay(500, cancellation), failed.Task).WaitAsync(cancellation);
                if (failed.Task.IsCompletedSuccessfully)
                    log($"RPC {queue} delivery failed: {(await failed.Task).Message}");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                log($"RPC {queue}: {error.GetType().Name}: {error.Message}");
            }
            finally { activeChannel = null; }
            try { await Task.Delay(1000, cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
        }
    }

    private async Task DeliverAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken cancellation)
    {
        var properties = delivery.BasicProperties;
        // 只接受 direct reply-to，避免預設 exchange 把回覆轉送到任意 queue。
        if (properties.ReplyTo is { } replyTo && replyTo.StartsWith("amq.rabbitmq.reply-to.", StringComparison.Ordinal))
        {
            var body = await ReplyAsync(properties, delivery.Body, cancellation);
            await channel.BasicPublishAsync("", replyTo, false,
                new BasicProperties { ContentType = "application/json", CorrelationId = properties.CorrelationId ?? properties.MessageId },
                body, cancellation);
        }
        await channel.BasicAckAsync(delivery.DeliveryTag, false, cancellation);
    }

    private async Task<byte[]> ReplyAsync(IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body,
        CancellationToken cancellation)
    {
        var id = properties.MessageId;
        var user = properties.UserId;
        if (user is null || !callers.Contains(user))
            return Encode(id, RpcResult.Failure("forbidden", user));
        if (string.IsNullOrWhiteSpace(id) || properties.CorrelationId != id)
            return Encode(id, RpcResult.Failure("invalid_request"));
        var key = (user, id);
        if (replies.TryGetValue(key, out var cached))
            return cached;

        RpcResult reply;
        try
        {
            var request = JsonSerializer.Deserialize<Request>(body.Span, Json);
            if (allowed is not null && request?.Operation is { } operation && !allowed(user, operation))
                return Encode(id, RpcResult.Failure("forbidden", $"{user} {operation}"));
            reply = request is { Operation.Length: > 0, Args.ValueKind: JsonValueKind.Object } && request.CommandId == id
                ? await handle(request.Operation, request.Args, cancellation)
                : RpcResult.Failure("invalid_request");
        }
        catch (JsonException) { reply = RpcResult.Failure("invalid_request"); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            log($"RPC {queue} {id}: {error.GetType().Name}: {error.Message}");
            reply = RpcResult.Failure("internal_error", remember: false);
        }

        var encoded = Encode(id, reply);
        if (reply.Remember)
        {
            replies.Add(key, encoded);
            order.Enqueue(key);
            if (order.Count > Capacity)
                replies.Remove(order.Dequeue());
        }
        return encoded;
    }

    private static byte[] Encode(string? commandId, RpcResult reply) => reply.Ok
        ? JsonSerializer.SerializeToUtf8Bytes(new { commandId, ok = true, reply.Result }, Json)
        : JsonSerializer.SerializeToUtf8Bytes(new { commandId, ok = false, reply.Error, reply.Detail }, Json);

    private sealed record Request(string? CommandId, string? Operation, JsonElement Args);
}
