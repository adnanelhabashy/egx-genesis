using System.Text.Json;

namespace EgxGenesis.Modules.Applications;

/// <summary>
/// Type-ahead settings for a Lookup (#160): <see cref="Input"/> names one declared input of
/// the Lookup's Data Operation that receives the search term, <see cref="MinLength"/> is the
/// minimum normalised query length and <see cref="PageSize"/> bounds the returned page
/// (capped at <see cref="MaxPageSize"/> at Publish and runtime).
/// <para>
/// Resolve and submit validation contract: the Data Operation has no generic get-by-key, so
/// both call it with the exact key (ordinal, never normalised) as <see cref="Input"/> plus the
/// parent inputs and accept only a row whose valueColumn equals that key exactly. The
/// Operation's SQL must therefore match <see cref="Input"/> against the key as well as the
/// label (for example <c>where value = @name or normalized_label like ...</c>). On an empty
/// query the search input is null, so the SQL must return the first page for a null value.
/// A null string reaches PostgreSQL untyped, so cast it in the null test (for example
/// <c>where cast(:name as text) is null or value = :name or normalized_label like ...</c>).
/// Publish cannot verify SQL semantics.
/// </para>
/// </summary>
public sealed record LookupSearchSettings(string Input, int MinLength, int PageSize)
{
    public const int MaxPageSize = 50;
    public const int DefaultMinLength = 2;

    /// <summary>The validated search settings, or null when the Lookup has no <c>search</c>;
    /// <paramref name="error"/> is set when the <c>search</c> property is present and invalid.</summary>
    public static LookupSearchSettings? Parse(JsonElement definition, out string? error)
    {
        error = null;
        if (definition.ValueKind != JsonValueKind.Object
            || !definition.TryGetProperty("search", out var raw))
            return null;
        if (raw.ValueKind != JsonValueKind.Object)
        {
            error = "search must be an object.";
            return null;
        }
        if (!raw.TryGetProperty("input", out var inputValue)
            || inputValue.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(inputValue.GetString()))
        {
            error = "search input is required.";
            return null;
        }
        var input = inputValue.GetString()!.Trim();
        if (input.Equals("q", StringComparison.OrdinalIgnoreCase)
            || input.Equals("lang", StringComparison.OrdinalIgnoreCase))
        {
            error = $"search input \"{input}\" is reserved.";
            return null;
        }
        var minLength = DefaultMinLength;
        if (raw.TryGetProperty("minLength", out var minValue)
            && (minValue.ValueKind != JsonValueKind.Number
                || !minValue.TryGetInt32(out minLength)
                || minLength < 1))
        {
            error = "search minLength must be an integer of at least 1.";
            return null;
        }
        if (!raw.TryGetProperty("pageSize", out var pageValue)
            || pageValue.ValueKind != JsonValueKind.Number
            || !pageValue.TryGetInt32(out var pageSize)
            || pageSize < 1)
        {
            error = "search pageSize must be an integer of at least 1.";
            return null;
        }
        return new LookupSearchSettings(input, minLength, Math.Min(pageSize, MaxPageSize));
    }
}
