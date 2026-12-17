namespace EgxGenesis.Modules.Integrations;

public sealed record OperationIncidentContext(Guid ApplicationId, string OperationKey,
    Guid WorkflowInstanceId, string ActivityId)
{
    /// <summary>The raw Elsa Workflow Instance id when it is not a Guid; used in the source key.</summary>
    public string? WorkflowInstanceRef { get; init; }
}

/// <summary>Retries reads and idempotent writes with 1, 2, 4 and 8 second backoff, never
/// retries a non-idempotent write and opens one data_operation Incident on failure (#95,
/// ADR-0040). The connector sees an overall 30 second linked token.</summary>
public sealed class RetryPolicy(IDataSourceConnector connector, IIncidents incidents,
    TimeProvider? time = null)
{
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
    ];
    private const int MaxAttempts = 5;
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeProvider clock = time ?? TimeProvider.System;

    public async Task<OperationResult> ExecuteAsync(
        DataOperation operation,
        IReadOnlyDictionary<string, object?> input,
        OperationIncidentContext context,
        CancellationToken cancellationToken = default)
    {
        var retryable = operation.ReadOnly || operation.Idempotent;
        var allowedAttempts = retryable ? MaxAttempts : 1;
        using var window = new CancellationTokenSource(OverallTimeout, clock);
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);

        OperationResult? last = null;
        var attempt = 0;
        while (attempt < allowedAttempts)
        {
            attempt++;
            OperationResult result;
            try
            {
                result = await connector.ExecuteAsync(context.ApplicationId, operation, input, overall.Token);
            }
            catch (SecretStoreUnavailableException)
            {
                result = OperationResult.Refused("secret_store_unavailable");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = OperationResult.Timeout();
            }
            if (result.Outcome == OperationOutcome.Ok)
                return result;
            last = result;

            if (!retryable || attempt == allowedAttempts)
                break;
            try
            {
                await Task.Delay(Delays[attempt - 1], clock, overall.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // The 30 second overall cap ended the retries early.
                break;
            }
        }

        last ??= OperationResult.Timeout();
        var errorCode = ErrorCode(last);
        var outcome = retryable ? "retries_exhausted" : "outcome_uncertain";
        var instance = context.WorkflowInstanceRef ?? context.WorkflowInstanceId.ToString();
        var sourceKey = $"data_operation:{instance}:{context.ActivityId}:{context.OperationKey}";
        await incidents.OpenAsync(context.ApplicationId, new IncidentSource(
            "data_operation", sourceKey, context.WorkflowInstanceId, context.ActivityId,
            context.OperationKey, attempt, outcome, errorCode), cancellationToken);
        return last with { IncidentOpened = true };
    }

    private static string ErrorCode(OperationResult result)
    {
        if (string.Equals(result.ErrorCode, "secret_store_unavailable", StringComparison.Ordinal))
            return "secret_store_unavailable";
        return result.Outcome switch
        {
            OperationOutcome.Timeout => "timeout",
            OperationOutcome.Refused => "refused",
            OperationOutcome.SourceError => "source_error",
            OperationOutcome.InvalidResult => "invalid_result",
            _ => "source_error",
        };
    }
}
