namespace EgxGenesis.Modules.Records;

/// <summary>One typed filter on a readable field (#101). <c>Op</c> is one of eq, neq,
/// lt, lte, gt, gte, contains or starts_with.</summary>
public sealed record RecordFilter(string Field, string Op, string Value);

/// <summary>One sort key on a readable field (#101).</summary>
public sealed record RecordSort(string Field, bool Descending = false);

/// <summary>The Records query contract (#101): filters, sort, server-side paging and
/// optional search. Take is capped at 100.</summary>
public sealed record RecordQuery(
    IReadOnlyList<RecordFilter>? Filters = null,
    IReadOnlyList<RecordSort>? Sort = null,
    int Take = 50,
    int Skip = 0,
    string? Search = null);

public sealed record RecordQueryResult(RecordOutcome Outcome,
    IReadOnlyList<BusinessRecord>? Records = null, long Total = 0,
    string? Error = null, string? ErrorField = null);

public sealed record RecordAggregate(string Function, string? GroupBy = null,
    string? ValueField = null, IReadOnlyList<RecordFilter>? Filters = null, string? Search = null);

public sealed record RecordAggregateRow(string? Group, decimal? Value);

public sealed record RecordAggregateResult(RecordOutcome Outcome,
    IReadOnlyList<RecordAggregateRow>? Rows = null, string? Error = null, string? ErrorField = null);
