using System.Globalization;
using EgxGenesis.Forms;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Records;

/// <summary>One parameterized SQL statement and its positional parameters (#101).</summary>
public sealed record RecordSql(string Sql, IReadOnlyList<NpgsqlParameter> Parameters);

/// <summary>
/// The single Records SQL builder (#101): filters, sort, paging and search are validated
/// against the Data Model fields the actor may read, then rendered as parameterized SQL for
/// either Record Store (JSONB) or a Managed Table (typed columns). Field identifiers on the
/// Managed path are already validated by <see cref="ManagedTables.ValidateIdentifiers"/> and
/// quoted; values and Record Store field names are always parameters.
/// </summary>
public static class RecordQueryBuilder
{
    public const int DefaultTake = 50;
    public const int MaxTake = 100;

    public static readonly IReadOnlyList<string> FilterOps =
        ["eq", "neq", "lt", "lte", "gt", "gte", "contains", "starts_with"];

    public static readonly IReadOnlyList<string> AggregateFunctions =
        ["count", "sum", "avg", "min", "max"];

    public static (RecordSql? Sql, RecordQueryResult? Error) Build(
        IReadOnlyList<DataModelField> fields, IReadOnlyCollection<string> readable,
        RecordQuery query, string storage, string targetSql, Guid applicationId, string entity)
    {
        var builder = new Builder(fields, readable, storage);
        if (query.Take is < 1 or > MaxTake)
            return (null, new RecordQueryResult(RecordOutcome.Invalid, Error: "take_out_of_range"));
        if (query.Skip < 0)
            return (null, new RecordQueryResult(RecordOutcome.Invalid, Error: "invalid_filter", ErrorField: "skip"));
        if (builder.TryWhere(applicationId, entity, query.Filters, query.Sort, query.Search,
                out var where, out var error) is false)
            return (null, error);
        var order = builder.OrderBy(query.Sort);
        var limit = builder.Add(NpgsqlDbType.Integer, query.Take);
        var skip = builder.Add(NpgsqlDbType.Integer, query.Skip);
        var select = storage == ManagedTables.ManagedStorage
            ? builder.ManagedSelectList()
            : "id, data_model_version, data, revision";
        var sql =
            $"SELECT {select}, count(*) OVER() AS total FROM {builder.FromSql(targetSql)} " +
            $"WHERE {where} ORDER BY {order} LIMIT {limit} OFFSET {skip}";
        return (new RecordSql(sql, builder.Parameters), null);
    }

    /// <summary>The export query (#102): the same filters, sort and Application/Partner WHERE
    /// clause as <see cref="Build"/>, with no paging window and limit + 1 rows so Records can
    /// detect one row over the export cap.</summary>
    public static (RecordSql? Sql, RecordQueryResult? Error) BuildExport(
        IReadOnlyList<DataModelField> fields, IReadOnlyCollection<string> readable,
        RecordQuery query, int limit, string storage, string targetSql, Guid applicationId, string entity)
    {
        if (limit < 1)
            return (null, new RecordQueryResult(RecordOutcome.Invalid, Error: "export_too_large"));
        var builder = new Builder(fields, readable, storage);
        if (builder.TryWhere(applicationId, entity, query.Filters, query.Sort, query.Search,
                out var where, out var error) is false)
            return (null, error);
        var order = builder.OrderBy(query.Sort);
        var take = builder.Add(NpgsqlDbType.Integer, limit + 1);
        var select = storage == ManagedTables.ManagedStorage
            ? builder.ManagedSelectList()
            : "id, data_model_version, data, revision";
        var sql = $"SELECT {select} FROM {builder.FromSql(targetSql)} " +
                  $"WHERE {where} ORDER BY {order} LIMIT {take}";
        return (new RecordSql(sql, builder.Parameters), null);
    }

    /// <summary>The matching-row count for a page past the end of the result set (#101).
    /// <c>count(*) OVER()</c> is empty when OFFSET skips every row, so this fills Total.</summary>
    public static (RecordSql? Sql, RecordQueryResult? Error) BuildCount(
        IReadOnlyList<DataModelField> fields, IReadOnlyCollection<string> readable,
        RecordQuery query, string storage, string targetSql, Guid applicationId, string entity)
    {
        var builder = new Builder(fields, readable, storage);
        if (query.Take is < 1 or > MaxTake)
            return (null, new RecordQueryResult(RecordOutcome.Invalid, Error: "take_out_of_range"));
        if (query.Skip < 0)
            return (null, new RecordQueryResult(RecordOutcome.Invalid, Error: "invalid_filter", ErrorField: "skip"));
        if (builder.TryWhere(applicationId, entity, query.Filters, query.Sort, query.Search,
                out var where, out var error) is false)
            return (null, error);
        return (new RecordSql(
            $"SELECT count(*) FROM {builder.FromSql(targetSql)} WHERE {where}", builder.Parameters), null);
    }

    public static (RecordSql? Sql, RecordAggregateResult? Error) BuildAggregate(
        IReadOnlyList<DataModelField> fields, IReadOnlyCollection<string> readable,
        RecordAggregate aggregate, string storage, string targetSql, Guid applicationId, string? entity)
    {
        var builder = new Builder(fields, readable, storage);
        if (!AggregateFunctions.Contains(aggregate.Function, StringComparer.Ordinal))
            return (null, new RecordAggregateResult(RecordOutcome.Invalid, Error: "invalid_aggregate"));

        DataModelField? valueField = null;
        if (aggregate.Function != "count")
        {
            if (string.IsNullOrWhiteSpace(aggregate.ValueField))
                return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                    Error: "invalid_aggregate", ErrorField: "valueField"));
            valueField = fields.FirstOrDefault(field => field.Name == aggregate.ValueField);
            if (valueField is null)
                return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                    Error: "invalid_aggregate", ErrorField: aggregate.ValueField));
            if (!readable.Contains(valueField.Name))
                return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                    Error: "unreadable_field", ErrorField: valueField.Name));
            if (valueField.Type is not ("number" or "integer" or "decimal"))
                return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                    Error: "invalid_aggregate", ErrorField: valueField.Name));
        }

        DataModelField? groupField = null;
        if (aggregate.GroupBy is { Length: > 0 })
        {
            groupField = fields.FirstOrDefault(field => field.Name == aggregate.GroupBy);
            if (groupField is null)
                return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                    Error: "invalid_aggregate", ErrorField: aggregate.GroupBy));
            if (!readable.Contains(groupField.Name))
                return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                    Error: "unreadable_field", ErrorField: groupField.Name));
            if (groupField.Type == "list")
                return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                    Error: "invalid_aggregate", ErrorField: groupField.Name));
        }

        if (builder.TryWhere(applicationId, entity, aggregate.Filters, null, aggregate.Search,
                out var where, out var filterError) is false)
            return (null, new RecordAggregateResult(RecordOutcome.Invalid,
                Error: filterError!.Error, ErrorField: filterError.ErrorField));

        var aggregateSql = aggregate.Function == "count"
            ? "count(*)::numeric"
            : builder.AggregateExpression(aggregate.Function, valueField!);
        var groupExpression = groupField is null ? "NULL::text" : builder.GroupTextExpression(groupField);
        var sql = $"SELECT {groupExpression} AS group_key, {aggregateSql} AS value " +
                  $"FROM {builder.FromSql(targetSql)} WHERE {where}";
        if (groupField is not null)
            sql += " GROUP BY 1 ORDER BY 1 NULLS LAST LIMIT 200";
        return (new RecordSql(sql, builder.Parameters), null);
    }

    private static bool IsText(DataModelField field) => field.Type is "string" or "localisedText";

    private sealed class FilterPlan(DataModelField field, string op, object value, NpgsqlDbType type)
    {
        public DataModelField Field { get; } = field;
        public string Op { get; } = op;
        public object Value { get; } = value;
        public NpgsqlDbType Type { get; } = type;
    }

    private sealed class Builder
    {
        private readonly IReadOnlyList<DataModelField> fields;
        private readonly HashSet<string> readable;
        private readonly string storage;
        private readonly Dictionary<string, string> fieldParameters = new(StringComparer.Ordinal);

        public List<NpgsqlParameter> Parameters { get; } = [];

        public Builder(IReadOnlyList<DataModelField> fields, IReadOnlyCollection<string> readable, string storage)
        {
            this.fields = fields;
            this.readable = readable as HashSet<string> ?? [.. readable];
            this.storage = storage;
        }

        public string Add(NpgsqlDbType type, object? value)
        {
            Parameters.Add(new NpgsqlParameter { NpgsqlDbType = type, Value = value ?? DBNull.Value });
            return "$" + Parameters.Count.ToString(CultureInfo.InvariantCulture);
        }

        private string FieldParameter(string fieldName)
        {
            if (fieldParameters.TryGetValue(fieldName, out var existing))
                return existing;
            var parameter = Add(NpgsqlDbType.Text, fieldName);
            fieldParameters[fieldName] = parameter;
            return parameter;
        }

        public string FromSql(string targetSql) => storage == ManagedTables.ManagedStorage
            ? targetSql
            : "records.business_records";

        public string ManagedSelectList()
        {
            var columns = RecordsModule.ManagedColumns(fields)
                .Select(column => ManagedTables.QuoteIdentifier(column.Name))
                .ToArray();
            return columns.Length == 0
                ? "id, data_model_version, revision"
                : "id, data_model_version, revision, " + string.Join(", ", columns);
        }

        public bool TryWhere(Guid applicationId, string? entity, IReadOnlyList<RecordFilter>? filters,
            IReadOnlyList<RecordSort>? sorts, string? search, out string where,
            out RecordQueryResult? error)
        {
            where = "";
            error = null;
            var application = Add(NpgsqlDbType.Uuid, applicationId);
            var parts = new List<string> { $"application_id = {application}" };
            if (storage != ManagedTables.ManagedStorage)
            {
                var entityParameter = Add(NpgsqlDbType.Text, entity ?? throw new ArgumentException(
                    "Record Store queries need an Entity.", nameof(entity)));
                parts.Add($"entity = {entityParameter}");
            }

            if (filters is not null)
            {
                foreach (var filter in filters)
                {
                    var plan = ValidateFilter(filter.Field, filter.Op, filter.Value,
                        out var errorCode, out var errorField);
                    if (plan is null)
                    {
                        error = new RecordQueryResult(RecordOutcome.Invalid, Error: errorCode, ErrorField: errorField);
                        return false;
                    }
                    parts.Add($"({FilterPredicate(plan)})");
                }
            }

            // Sort validation precedes SQL assembly, so a hidden sort column fails closed.
            if (sorts is not null)
            {
                foreach (var sort in sorts)
                {
                    var field = fields.FirstOrDefault(candidate => candidate.Name == sort.Field);
                    if (field is null)
                    {
                        error = new RecordQueryResult(RecordOutcome.Invalid,
                            Error: "invalid_sort", ErrorField: sort.Field);
                        return false;
                    }
                    if (!readable.Contains(field.Name))
                    {
                        error = new RecordQueryResult(RecordOutcome.Invalid,
                            Error: "unreadable_field", ErrorField: field.Name);
                        return false;
                    }
                    if (field.Type == "list")
                    {
                        error = new RecordQueryResult(RecordOutcome.Invalid,
                            Error: "invalid_sort", ErrorField: field.Name);
                        return false;
                    }
                }
            }

            if (search is not null && !string.IsNullOrWhiteSpace(search))
                parts.Add($"({SearchPredicate(search.Trim())})");

            where = string.Join(" AND ", parts);
            return true;
        }

        public string OrderBy(IReadOnlyList<RecordSort>? sorts)
        {
            var parts = new List<string>();
            if (sorts is not null)
            {
                foreach (var sort in sorts)
                {
                    var field = fields.First(candidate => candidate.Name == sort.Field);
                    var expression = SortExpression(field);
                    parts.Add($"{expression} {(sort.Descending ? "DESC" : "ASC")} NULLS LAST");
                }
            }
            parts.Add("id ASC");
            return string.Join(", ", parts);
        }

        private FilterPlan? ValidateFilter(string fieldName, string op, string value,
            out string? error, out string? errorField)
        {
            error = null;
            errorField = null;
            var field = fields.FirstOrDefault(candidate => candidate.Name == fieldName);
            if (field is null)
            {
                error = "invalid_filter";
                errorField = fieldName;
                return null;
            }
            if (!readable.Contains(fieldName))
            {
                error = "unreadable_field";
                errorField = fieldName;
                return null;
            }
            if (!RecordQueryBuilder.FilterOps.Contains(op, StringComparer.Ordinal) || field.Type == "list")
            {
                error = "invalid_filter";
                errorField = fieldName;
                return null;
            }
            if (op is "contains" or "starts_with" && !IsText(field))
            {
                error = "invalid_filter";
                errorField = fieldName;
                return null;
            }
            if (!TryParseValue(field, value, out var type, out var parsed))
            {
                error = "invalid_filter";
                errorField = fieldName;
                return null;
            }
            return new FilterPlan(field, op, parsed, type);
        }

        private string FilterPredicate(FilterPlan plan)
        {
            if (plan.Op is "contains" or "starts_with")
            {
                var text = TextExpression(plan.Field);
                var value = Add(NpgsqlDbType.Text, (string)plan.Value);
                var normalized = $"lower(records.arabic_normalize({value}))";
                return plan.Op == "contains"
                    ? $"strpos(lower(records.arabic_normalize({text})), {normalized}) > 0"
                    : $"starts_with(lower(records.arabic_normalize({text})), {normalized})";
            }
            var scalar = ScalarExpression(plan.Field);
            var parameter = Add(plan.Type, plan.Value);
            var comparison = plan.Op switch
            {
                "eq" => "=",
                "neq" => "<>",
                "lt" => "<",
                "lte" => "<=",
                "gt" => ">",
                "gte" => ">=",
                _ => throw new InvalidOperationException($"Unknown filter op \"{plan.Op}\"."),
            };
            return $"{scalar} {comparison} {parameter}";
        }

        private string SearchPredicate(string search)
        {
            // No text field the caller may read: nothing can match. Dropping the search would show every row.
            if (!fields.Any(field => readable.Contains(field.Name) && IsText(field)))
                return "false";
            var parameter = Add(NpgsqlDbType.Text, search);
            var normalizedSearch = $"lower(records.arabic_normalize({parameter}))";
            var predicates = new List<string>();
            foreach (var field in fields)
            {
                if (!readable.Contains(field.Name) || !IsText(field))
                    continue;
                foreach (var text in SearchTextExpressions(field))
                    predicates.Add($"strpos(lower(records.arabic_normalize({text})), {normalizedSearch}) > 0");
            }
            return string.Join(" OR ", predicates);
        }

        private IEnumerable<string> SearchTextExpressions(DataModelField field)
        {
            if (storage == ManagedTables.ManagedStorage)
            {
                if (field.Type == "string")
                {
                    yield return ManagedTables.QuoteIdentifier(field.Name);
                }
                else
                {
                    yield return ManagedTables.QuoteIdentifier($"{field.Name}_ar");
                    yield return ManagedTables.QuoteIdentifier($"{field.Name}_en");
                }
                yield break;
            }
            var name = FieldParameter(field.Name);
            if (field.Type == "string")
            {
                yield return $"(data ->> {name})";
            }
            else
            {
                yield return $"((data -> {name}) ->> 'ar')";
                yield return $"((data -> {name}) ->> 'en')";
            }
        }

        private string TextExpression(DataModelField field)
        {
            if (storage == ManagedTables.ManagedStorage)
            {
                if (field.Type == "localisedText")
                    return $"coalesce({ManagedTables.QuoteIdentifier($"{field.Name}_ar")}, " +
                           $"{ManagedTables.QuoteIdentifier($"{field.Name}_en")})";
                return ManagedTables.QuoteIdentifier(field.Type == "attachment" ? $"{field.Name}_id" : field.Name);
            }
            var name = FieldParameter(field.Name);
            if (field.Type == "localisedText")
                return $"coalesce((data -> {name}) ->> 'ar', (data -> {name}) ->> 'en')";
            return $"(data ->> {name})";
        }

        private string ScalarExpression(DataModelField field)
        {
            if (storage == ManagedTables.ManagedStorage)
                return TextExpression(field);
            var text = TextExpression(field);
            return field.Type switch
            {
                "number" or "decimal" => $"({text})::numeric",
                "integer" => $"({text})::bigint",
                "boolean" => $"({text})::boolean",
                "date" => $"({text})::date",
                "datetime" => $"({text})::timestamptz",
                "attachment" => $"({text})::uuid",
                _ => text,
            };
        }

        private string SortExpression(DataModelField field)
        {
            var expression = IsText(field) ? TextExpression(field) : ScalarExpression(field);
            return IsText(field) ? $"records.arabic_normalize({expression})" : expression;
        }

        public string GroupTextExpression(DataModelField field)
        {
            if (storage == ManagedTables.ManagedStorage)
                return $"({TextExpression(field)})::text";
            return TextExpression(field);
        }

        public string AggregateExpression(string function, DataModelField field)
        {
            var value = storage == ManagedTables.ManagedStorage
                ? $"({ScalarExpression(field)})::numeric"
                : ScalarExpression(field);
            return function switch
            {
                "sum" => $"sum({value})::numeric",
                "avg" => $"avg({value})::numeric",
                "min" => $"min({value})::numeric",
                "max" => $"max({value})::numeric",
                _ => throw new InvalidOperationException($"Unknown aggregate function \"{function}\"."),
            };
        }

        private static bool TryParseValue(DataModelField field, string value, out NpgsqlDbType type, out object parsed)
        {
            type = NpgsqlDbType.Text;
            parsed = value;
            switch (field.Type)
            {
                case "string":
                case "localisedText":
                    return true;
                case "number":
                case "decimal":
                    if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                        return false;
                    type = NpgsqlDbType.Numeric;
                    parsed = number;
                    return true;
                case "integer":
                    if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                        return false;
                    type = NpgsqlDbType.Bigint;
                    parsed = whole;
                    return true;
                case "boolean":
                    if (!bool.TryParse(value, out var flag))
                        return false;
                    type = NpgsqlDbType.Boolean;
                    parsed = flag;
                    return true;
                case "date":
                    if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var date))
                        return false;
                    type = NpgsqlDbType.Date;
                    parsed = date;
                    return true;
                case "datetime":
                    if (!FormioValidation.TryParseDateTime(value, out var timestamp))
                        return false;
                    type = NpgsqlDbType.TimestampTz;
                    parsed = timestamp.UtcDateTime;
                    return true;
                case "attachment":
                    if (!Guid.TryParse(value, out var id))
                        return false;
                    type = NpgsqlDbType.Uuid;
                    parsed = id;
                    return true;
                default:
                    return false;
            }
        }
    }
}
