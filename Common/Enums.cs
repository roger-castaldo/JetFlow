namespace JetFlow;

internal enum WorkflowEventTypes 
{
    Start,
    End,
    DelayStart,
    DelayEnd,
    Timer,
    StepStart,
    StepEnd,
    StepRetry,
    Archived,
    Config,
    Suspended,
    Resumed,
    Cancelled
}

internal enum ActivityEventTypes
{
    Start,
    Timer,
    Timeout
}