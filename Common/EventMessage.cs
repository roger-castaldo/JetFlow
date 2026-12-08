using JetFlow.Helpers;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Microsoft.Extensions.Primitives;
using System.Globalization;
using NATS.Client.ObjectStore;

namespace JetFlow;

internal record EventMessage
{
    private static readonly string[] SharedHeaders = [
        Constants.WorkflowTraceHeaderKey,
        Constants.WorkflowTraceSpanHeaderKey,
        Constants.WorkflowNameHeader
    ];
    public readonly record struct ParallelActivityExtract(string ActivitySubjectName, uint? ActivityId, uint? ParallelIndex, ActivityResultStatus? Status, WorkflowHistoryMessage OriginalMessage);

    public static ParallelActivityExtract? ExtractParallelActivityFromMessage(WorkflowHistoryMessage msg)
    {
        var match = RegexPatterns.WorkflowSubjectRegex.Match(msg.Subject);
        if (match.Success && match.Groups["stepName"].Success)
            return new(
                match.Groups["stepName"].Value,
                match.Groups["activityId"].Success ? uint.Parse(match.Groups["activityId"].Value) : null,
                match.Groups["parallelIndex"].Success ? uint.Parse(match.Groups["parallelIndex"].Value) : null,
                (msg.Headers?.TryGetValue(Constants.ActivityResultHeader, out var status)??false) && Enum.TryParse<ActivityResultStatus>(status.ToString(), out var resultStatus) ? resultStatus : null,
                msg
            );
        return null;
    }

    public static async ValueTask<EventMessage> CreateMessageAsync(INatsObjStore largeMessageStore, INatsJSMsg<byte[]> msg, CancellationToken cancellationToken)
        => new(
            msg.Subject, 
            msg.Headers, 
            await MessagesHelper.RetrieveMessageDataAsync(largeMessageStore, msg.Data, cancellationToken), 
            msg.Metadata,
            (token) => NatsResilienceHelper.ExecuteAsync((token)=> msg.AckAsync(new AckOpts { DoubleAck = true }, cancellationToken: token), cancellationToken:cancellationToken),
            (token) => NatsResilienceHelper.ExecuteAsync((token) => msg.NakAsync(new AckOpts { DoubleAck = true }, cancellationToken: token), cancellationToken: cancellationToken),
            (token) => NatsResilienceHelper.ExecuteAsync((token) => msg.AckProgressAsync(new AckOpts { DoubleAck = true }, cancellationToken: token), cancellationToken: cancellationToken)
        );

    public static async ValueTask<EventMessage> CreateMessageAsync(INatsObjStore largeMessageStore, WorkflowHistoryMessage msg, ReadOnlyMemory<byte>? data, CancellationToken cancellationToken)
        => new(
            msg.Subject,
            msg.Headers,
            await MessagesHelper.RetrieveMessageDataAsync(
                largeMessageStore,
                data?.ToArray(),
                cancellationToken),
            null,
            static _ => ValueTask.CompletedTask,
            static _ => ValueTask.CompletedTask,
            static _ => ValueTask.CompletedTask
        );

    private readonly Func<CancellationToken, ValueTask> ack;
    private readonly Func<CancellationToken, ValueTask> nak;
    private readonly Func<CancellationToken, ValueTask> inProgress;

    private static string? ExtractHeader(NatsHeaders? headers, string headerKey)
    {
        if (headers?.TryGetValue(headerKey, out var value)??false && !string.IsNullOrWhiteSpace(value))
            return value.ToString();
        return null;
    }

    private static T? ExtractHeader<T>(NatsHeaders? headers, string headerKey, Func<string, T?> converter)
        where T : struct
    {
        var svalue = ExtractHeader(headers, headerKey);
        if (!string.IsNullOrWhiteSpace(svalue))
            return converter(svalue);
        return null;
    }

    private static string[]? ExtractHeaders(NatsHeaders? headers, string headerKey, Func<StringValues, string[]> converter)
    {
        if (headers?.TryGetValue(headerKey, out var value)??false)
            return converter(value);
        return null;
    }

    private EventMessage(string subject, NatsHeaders? headers, byte[]? data, NatsJSMsgMetadata? metadata, 
        Func<CancellationToken,ValueTask> ack, Func<CancellationToken,ValueTask> nak, Func<CancellationToken, ValueTask> inProgress)
    {
        RecievedTimestamp = DateTimeOffset.Now;
        var match = RegexPatterns.WorkflowSubjectRegex.Match(subject);
        if (match.Success)
        {
            WorkflowEventType = Enum.Parse<WorkflowEventTypes>(match.Groups["eventType"].Value, true);
            ActivitySubjectName = match.Groups["stepName"].Success ? match.Groups["stepName"].Value : null;
        }
        else
        {
            match = RegexPatterns.ActivitySubjectRegex.Match(subject);
            if (match.Success)
            {
                ActivitySubjectName = match.Groups["activityName"].Value;
                ActivityEventType = Enum.Parse<ActivityEventTypes>(match.Groups["eventType"].Value, true);
                ActivityInstanceID = match.Groups["activityInstance"].Value;
                ActivityTimeout = ExtractHeader<TimeSpan>(headers, Constants.ActivityTimeoutHeader, value => (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var timeSpan) ? timeSpan : (TimeSpan?)null));
                ActivityAttempt = ExtractHeader<ushort>(headers, Constants.ActivityAttemptHeader, value => ushort.TryParse(value, out var attempt) ? attempt : (ushort)0)??0;
                if (headers?.TryGetValue(Constants.ActivityMaximumAttemptsHeader, out _)??false)
                    RetryConfiguration = new(
                        ExtractHeader<ushort>(headers, Constants.ActivityMaximumAttemptsHeader, value => ushort.TryParse(value, out var maxAttempt) ? maxAttempt : (ushort)0)??0,
                        ExtractHeader<TimeSpan>(headers, Constants.ActiviyRetryDelayBetweenHeader, value => (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var timeSpan) ? timeSpan : (TimeSpan?)null)),
                        ExtractHeader<bool>(headers, Constants.ActivityRetryOnTimeoutHeader, value => !bool.TryParse(value, out var retryOnTimeout)||retryOnTimeout)??false,
                        ExtractHeader<bool>(headers, Constants.ActivityRetryOnErrorHeader, value => !bool.TryParse(value, out var retryOnError)||retryOnError)??false,
                        ExtractHeaders(headers, Constants.ActivityRetryBlockedErrorsHeader, value => [.. value.Where(s => !string.IsNullOrWhiteSpace(s)).OfType<string>()])
                    );
            }
            else
            {
                match = RegexPatterns.PurgeWorkflowSubjectRegex.Match(subject);
                if (!match.Success)
                    throw new ArgumentException($"Invalid subject format: {subject}", nameof(subject));
            }
        }
        MessageID = ExtractHeader(headers, Constants.NatsMessageIdHeader)??string.Empty;
        ActivityID = match.Groups["activityId"].Success ? uint.Parse(match.Groups["activityId"].Value) : ExtractHeader<uint>(headers, Constants.ActivityIDHeader, value => uint.Parse(value));
        ParallelActivityIndex = match.Groups["parallelIndex"].Success ? uint.Parse(match.Groups["parallelIndex"].Value) : ExtractHeader<uint>(headers, Constants.ParalellActivityIndexHeader, value => uint.Parse(value));
        ActivityName = ExtractHeader(headers, Constants.ActivityNameHeader);
        WorkflowStepResultStatus = ExtractHeader<ActivityResultStatus>(headers, Constants.ActivityResultHeader, value => Enum.Parse<ActivityResultStatus>(value, true));
        ParallelActivityCount = ExtractHeader<uint>(headers, Constants.ParallelActivityCountHeader, value => uint.Parse(value));
        Namespace = match.Groups["namespace"].Success ? match.Groups["namespace"].Value : null;
        WorkflowSubjectName = match.Groups["workflowName"].Value;
        WorkflowName = ExtractHeader(headers, Constants.WorkflowNameHeader)??WorkflowSubjectName;
        WorkflowId = match.Groups["instance"].Value;
        ParentWorkflowId = ExtractHeader(headers, Constants.ParentWorkflowIdHeader);
        ParentWorkflowSubject = ExtractHeader(headers, Constants.ParentWorkflowSubjectHeader);
        ParentWorkflowActivitySubject = ExtractHeader(headers, Constants.ParentWorkflowActivitySubjectHeader);
        ParentWorkflowActivityName = ExtractHeader(headers, Constants.ParentWorkflowActivityNameHeader);
        ChildWorkflowId = ExtractHeader(headers, Constants.ChildWorkflowIdHeader);
        ChildWorkflowName = ExtractHeader(headers, Constants.ChildWorkflowNameHeader);
        Subject = subject;
        Data = data?? [];
        Headers = headers;
        Metadata = metadata;
        this.ack = ack;
        this.nak = nak;
        this.inProgress = inProgress;
    }

    public string MessageID {get; private init;}
    public DateTimeOffset RecievedTimestamp { get; private init; }
    public string? Namespace { get; private init; }
    public string WorkflowSubjectName { get; private init; }
    public string WorkflowName { get; private init; }
    public string WorkflowId { get; private init; }
    public string? ChildWorkflowId { get; private init; }
    public string? ChildWorkflowName { get; private init; }
    public string? ParentWorkflowId { get; private init; }
    public string? ParentWorkflowSubject { get; private init; }
    public string? ParentWorkflowActivitySubject { get; private init; }
    public string? ParentWorkflowActivityName { get; private init; }
    public WorkflowEventTypes? WorkflowEventType { get; private init; } = null;
    public ActivityResultStatus? WorkflowStepResultStatus { get; private init; } = null;
    public uint? ParallelActivityIndex { get; private init; } = null;
    public uint? ParallelActivityCount { get; private init; } = null;
    public string? ActivitySubjectName { get; private init; }
    public string? ActivityName { get; private init; }
    public ActivityEventTypes? ActivityEventType { get; private init; } = null;
    public uint? ActivityID { get; private init; } = null;
    public string? ActivityInstanceID { get; private init; } = null;
    public TimeSpan? ActivityTimeout { get; private init; } = null;
    public ushort ActivityAttempt { get; private init; } = 0;
    public ActivityRetryConfiguration? RetryConfiguration { get; private init; } = null;
    public string Subject { get; private init; }
    public byte[] Data { get; private init; }
    public NatsJSMsgMetadata? Metadata { get; private init; }
    public NatsHeaders? Headers { get; private init; }
    public NatsHeaders InjectHeaders(NatsHeaders? headers)
    {
        var result = new NatsHeaders(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(
            Headers==null ? [] : Headers.Where(pair=>SharedHeaders.Contains(pair.Key))
        ));
        if (headers!=null)
        {
            foreach(var pair in headers)
            {
                if (!result.ContainsKey(pair.Key))
                    result.Add(pair.Key, pair.Value);
            }
        }
        return result;
    }
    public ValueTask AckAsync(CancellationToken cancellationToken = default) => ack(cancellationToken);
    public ValueTask NakAsync(CancellationToken cancellationToken = default) => nak(cancellationToken);

    public ValueTask InProgressAsync(CancellationToken cancellationToken = default) => inProgress(cancellationToken);
}
