using Eap.Contracts;

namespace Eap.Host;

/// <summary>EAP 事件的去處。</summary>
public interface IEventSink : IAsyncDisposable
{
    void Publish(EapEvent value);
}

/// <summary>沒有設定 RabbitMQ 時只寫進日誌。</summary>
public sealed class LogEventSink(SecsLog log) : IEventSink
{
    public void Publish(EapEvent value) => log.Event("eap.event", new() { ["payload"] = value.ToJson() });
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
