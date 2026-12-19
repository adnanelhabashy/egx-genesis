using EgxGenesis.Modules.Integrations;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#234: records each Data Operation call and returns queued outcomes.</summary>
public sealed class FakeDataOperation : IDataSourceConnector
{
    public const string Sentinel = "lookup-secret-sentinel";
    public const string DataSourceKey = Sentinel + "-ds";
    public const string Sql =
        $"select '{Sentinel}' as value, '{Sentinel}' as name_ar, '{Sentinel}' as name_en where :lang is not null";

    private readonly Queue<Func<CancellationToken, Task<OperationResult>>> results = new();

    public List<(DataOperation Operation, IReadOnlyDictionary<string, object?> Input)> Calls { get; } = [];

    /// <summary>Overrides the queued results for dependent lookups whose answer depends on inputs.</summary>
    public Func<DataOperation, IReadOnlyDictionary<string, object?>, OperationResult>? Handler { get; set; }

    public void Enqueue(OperationResult result) => results.Enqueue(_ => Task.FromResult(result));

    public void EnqueueOk(params IReadOnlyDictionary<string, object?>[] rows) =>
        Enqueue(OperationResult.Ok(rows));

    public void EnqueueWait() => results.Enqueue(async ct =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return OperationResult.Timeout();
    });

    public Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        Calls.Add((operation, input));
        if (Handler is not null)
            return Task.FromResult(Handler(operation, input));
        return results.TryDequeue(out var result)
            ? result(ct)
            : throw new InvalidOperationException("No queued FakeDataOperation result.");
    }
}
