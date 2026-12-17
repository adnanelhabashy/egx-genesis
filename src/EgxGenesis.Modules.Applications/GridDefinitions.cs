using System.Text.Json;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Modules.Applications;

/// <summary>One Grid column (#101): the Entity field and the header text the Runtime renders.</summary>
public sealed record GridColumn(string Field, string Header);

/// <summary>One default sort key of a Grid (#101).</summary>
public sealed record GridSort(string Field, bool Descending = false);

/// <summary>A Grid Definition (#101, ADR-0036): the Entity, its columns, default sort,
/// filters and page size. Publish validates every field against the Release's Data Model.</summary>
public sealed record GridDefinition(string Entity, IReadOnlyList<GridColumn> Columns,
    IReadOnlyList<GridSort> Sort, int PageSize,
    IReadOnlyList<RecordFilter>? Filters = null);

public static class GridDefinitions
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>The Entity a Grid Draft targets, or ArgumentException when the content is not
    /// a Grid object with a non-empty entity.</summary>
    public static string EntityOf(string content)
    {
        using var document = ParseDocument(content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Grid is a JSON object.", nameof(content));
        return RequiredString(root, "entity") ?? throw new ArgumentException(
            "Grid entity is required.", nameof(content));
    }

    /// <summary>Parses and validates a Grid Draft. Rejects an unknown or duplicate column /
    /// sort / filter field, a column outside the Entity's fields, an unknown filter op and a
    /// pageSize outside 1-100.</summary>
    public static GridDefinition Parse(string content, IReadOnlyList<string> entityFields)
    {
        using var document = ParseDocument(content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Grid is a JSON object.", nameof(content));
        var entity = RequiredString(root, "entity")
            ?? throw new ArgumentException("Grid entity is required.", nameof(content));
        var known = entityFields.ToHashSet(StringComparer.Ordinal);

        var columns = new List<GridColumn>();
        if (!root.TryGetProperty("columns", out var columnsElement) || columnsElement.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Grid columns must be an array.", nameof(content));
        var seenColumns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in columnsElement.EnumerateArray())
        {
            if (column.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Every Grid column must be an object.", nameof(content));
            var field = RequiredString(column, "field")
                ?? throw new ArgumentException("Every Grid column needs a field.", nameof(content));
            var header = RequiredString(column, "header")
                ?? throw new ArgumentException($"Grid column \"{field}\": header is required.", nameof(content));
            if (!known.Contains(field))
                throw new ArgumentException($"Grid column \"{field}\" is not a field of Entity \"{entity}\".", nameof(content));
            if (!seenColumns.Add(field))
                throw new ArgumentException($"Grid column \"{field}\" is defined twice.", nameof(content));
            columns.Add(new GridColumn(field, header));
        }
        if (columns.Count == 0)
            throw new ArgumentException("Grid needs at least one column.", nameof(content));

        var sorts = new List<GridSort>();
        if (root.TryGetProperty("sort", out var sortElement))
        {
            if (sortElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("Grid sort must be an array.", nameof(content));
            var seenSorts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sort in sortElement.EnumerateArray())
            {
                if (sort.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Every Grid sort must be an object.", nameof(content));
                var field = RequiredString(sort, "field")
                    ?? throw new ArgumentException("Every Grid sort needs a field.", nameof(content));
                if (!known.Contains(field))
                    throw new ArgumentException($"Grid sort field \"{field}\" is not a field of Entity \"{entity}\".", nameof(content));
                if (!seenSorts.Add(field))
                    throw new ArgumentException($"Grid sort field \"{field}\" is defined twice.", nameof(content));
                var descending = false;
                if (sort.TryGetProperty("descending", out var descendingElement))
                {
                    if (descendingElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ArgumentException($"Grid sort field \"{field}\": descending must be a boolean.", nameof(content));
                    descending = descendingElement.GetBoolean();
                }
                sorts.Add(new GridSort(field, descending));
            }
        }

        var filters = new List<RecordFilter>();
        if (root.TryGetProperty("filters", out var filtersElement))
        {
            if (filtersElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("Grid filters must be an array.", nameof(content));
            foreach (var filter in filtersElement.EnumerateArray())
            {
                if (filter.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Every Grid filter must be an object.", nameof(content));
                var field = RequiredString(filter, "field")
                    ?? throw new ArgumentException("Every Grid filter needs a field.", nameof(content));
                var op = RequiredString(filter, "op")
                    ?? throw new ArgumentException($"Grid filter \"{field}\": op is required.", nameof(content));
                if (!filter.TryGetProperty("value", out var valueElement)
                    || valueElement.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"Grid filter \"{field}\": value must be a string.", nameof(content));
                if (!known.Contains(field))
                    throw new ArgumentException($"Grid filter field \"{field}\" is not a field of Entity \"{entity}\".", nameof(content));
                if (!RecordQueryBuilder.FilterOps.Contains(op, StringComparer.Ordinal))
                    throw new ArgumentException($"Grid filter \"{field}\": unknown op \"{op}\".", nameof(content));
                filters.Add(new RecordFilter(field, op, valueElement.GetString()!));
            }
        }

        var pageSize = DefaultPageSize;
        if (root.TryGetProperty("pageSize", out var pageSizeElement))
        {
            if (pageSizeElement.ValueKind != JsonValueKind.Number
                || !pageSizeElement.TryGetInt32(out pageSize)
                || pageSize is < 1 or > MaxPageSize)
                throw new ArgumentException("Grid pageSize must be a whole number from 1 to 100.", nameof(content));
        }

        return new GridDefinition(entity, columns, sorts, pageSize, filters.Count == 0 ? null : filters);
    }

    private static JsonDocument ParseDocument(string content)
    {
        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            throw new ArgumentException("Grid is not valid JSON.", nameof(content));
        }
    }

    private static string? RequiredString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
