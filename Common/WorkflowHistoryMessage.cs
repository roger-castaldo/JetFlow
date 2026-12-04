using JetFlow.Configs;
using NATS.Client.Core;
using NATS.Client.JetStream;
using System.Collections;

namespace JetFlow;

internal readonly record struct WorkflowHistoryMessage(
    string Subject,
    NatsHeaders? Headers,
    BufferPointer Data);

internal sealed class WorkflowHistory(
    string suspendedSubject,
    string resumedSubject,
    string cancelledSubject
    ) :
    IEnumerable<WorkflowHistoryMessage>,
    IDisposable
{
    private readonly PooledHistoryBuffer buffer = new();
    private readonly List<WorkflowHistoryMessage> messages = [];

    public int Count => messages.Count;
    public ulong LastSequenceNumber { get; private set; } = 0;
    public TimeSpan EstimatedLoadTime { get; set; } = TimeSpan.Zero;
    public EventMessage? StartMessage { get; set; }
    public WorkflowOptions? Options { get; set; }
    public bool IsSuspended { get; private set; } = false;
    private int? cancelledIndex = null;
    public bool IsCancelled => cancelledIndex.HasValue;
    public WorkflowHistoryMessage? CancellationMessage => cancelledIndex.HasValue ? messages[cancelledIndex.Value] : null;

    public void Add(INatsJSMsg<byte[]> message)
    {
        if (Equals(message.Subject, suspendedSubject))
            IsSuspended = true;
        else if (Equals(message.Subject, resumedSubject))
            IsSuspended = false;
        else if (Equals(message.Subject, cancelledSubject))
            cancelledIndex = messages.Count;
        BufferPointer pointer = buffer.Write(message.Data);
        LastSequenceNumber = message.Metadata?.Sequence.Stream??LastSequenceNumber;

        messages.Add(new WorkflowHistoryMessage(
            message.Subject,
            message.Headers,
            pointer));
    }

    public WorkflowHistoryMessage this[int index]
        => messages[index];

    public ReadOnlyMemory<byte>? GetData(
        WorkflowHistoryMessage message)
        => buffer.GetMemory(message.Data);

    public IEnumerator<WorkflowHistoryMessage> GetEnumerator()
        => messages.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator()
        => GetEnumerator();

    public void Dispose()
    {
        messages.Clear();
        buffer.Dispose();
    }
}