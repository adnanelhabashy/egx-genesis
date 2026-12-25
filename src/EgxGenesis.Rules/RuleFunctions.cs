using System.Globalization;
using System.Text.RegularExpressions;

namespace EgxGenesis.Rules;

/// <summary>A trusted Rule function: pure, receives already-evaluated arguments. Arity is
/// the exact argument count, or null for variadic <c>and</c>/<c>or</c>.</summary>
public sealed record RuleFunction(int? Arity, Func<IReadOnlyList<RuleValue>, RuleValue> Invoke);

/// <summary>
/// The operator registry shared by the evaluator, Publish validation and (later) trusted
/// function plugins (#164). The TypeScript evaluator exposes the same names, arities and
/// semantics; conformance cases must run against both (ADR-0007).
/// </summary>
public static class RuleFunctions
{
    // `P[nD][T[nH][nM][n(.n)S]]`; years, months and weeks are rejected (issue #199).
    private static readonly Regex DurationPattern = new(
        @"^P(?:(?<days>\d+)D)?(?:T(?:(?<hours>\d+)H)?(?:(?<minutes>\d+)M)?(?:(?<seconds>\d+(?:\.\d{1,8})?)S)?)?$",
        RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, RuleFunction> Functions = new(StringComparer.Ordinal);

    /// <summary>The built-in function names captured before any plugin registration (#237).</summary>
    public static IReadOnlyList<string> BuiltInNames { get; }

    static RuleFunctions()
    {
        Register("eq", 2, v => new RuleValue.BoolValue(CompareEq(v[0], v[1])));
        Register("ne", 2, v => new RuleValue.BoolValue(!CompareEq(v[0], v[1])));
        Register("lt", 2, v => new RuleValue.BoolValue(CompareOrder("lt", v[0], v[1])));
        Register("lte", 2, v => new RuleValue.BoolValue(CompareOrder("lte", v[0], v[1])));
        Register("gt", 2, v => new RuleValue.BoolValue(CompareOrder("gt", v[0], v[1])));
        Register("gte", 2, v => new RuleValue.BoolValue(CompareOrder("gte", v[0], v[1])));
        Register("and", null, v => new RuleValue.BoolValue(v.Select(AsBool).All(x => x)));
        Register("or", null, v => new RuleValue.BoolValue(v.Select(AsBool).Any(x => x)));
        Register("not", 1, v => new RuleValue.BoolValue(!AsBool(v[0])));
        Register("is_null", 1, v => new RuleValue.BoolValue(v[0] is RuleValue.NullValue));
        Register("empty", 1, v => new RuleValue.BoolValue(v[0] switch
        {
            RuleValue.NullValue => true,
            RuleValue.StringValue s => s.V.Length == 0,
            RuleValue.ListValue l => l.V.Count == 0,
            _ => false,
        }));
        Register("in", 2, v =>
        {
            if (v[0] is RuleValue.ListValue || v[1] is not RuleValue.ListValue list)
                throw new RuleException(RuleErrorCodes.Type, "op \"in\" requires a scalar item and a list");
            return new RuleValue.BoolValue(list.V.Any(element => CompareEq(v[0], element)));
        });
        Register("add", 2, v => new RuleValue.DecimalValue(AsDecimal(v[0]) + AsDecimal(v[1])));
        Register("sub", 2, v => new RuleValue.DecimalValue(AsDecimal(v[0]) - AsDecimal(v[1])));
        Register("mul", 2, v => new RuleValue.DecimalValue(AsDecimal(v[0]) * AsDecimal(v[1])));
        Register("div", 2, v =>
        {
            var divisor = AsDecimal(v[1]);
            if (divisor == 0) throw new RuleException(RuleErrorCodes.DivideByZero, "division by zero");
            // Result quantized to 8 dp, half-even (matches the TypeScript evaluator).
            return new RuleValue.DecimalValue(decimal.Round(AsDecimal(v[0]) / divisor, 8, MidpointRounding.ToEven));
        });
        Register("duration", 1, v => new RuleValue.DecimalValue(DurationSeconds(AsString(v[0]))));
        Register("date_add", 2, v =>
        {
            var seconds = AsDecimal(v[1]);
            if (seconds % 86400 != 0)
                throw new RuleException(RuleErrorCodes.Type, "date_add requires a whole number of days");
            try
            {
                return new RuleValue.DateValue(AsDate(v[0]).AddDays((int)(seconds / 86400)));
            }
            catch (Exception exception) when (exception is ArgumentOutOfRangeException or OverflowException)
            {
                throw new RuleException(RuleErrorCodes.Type, "date arithmetic is outside years 0001-9999");
            }
        });
        Register("date_diff", 2, v => new RuleValue.DecimalValue(
            (AsDate(v[1]).DayNumber - AsDate(v[0]).DayNumber) * 86400m));
        Register("sum", 1, v =>
        {
            var total = 0m;
            foreach (var item in AsList(v[0]).V)
                if (item is not RuleValue.NullValue)
                    total += AsDecimal(item);
            return new RuleValue.DecimalValue(total);
        });
        Register("count", 1, v => new RuleValue.DecimalValue(
            AsList(v[0]).V.Count(item => item is not RuleValue.NullValue)));
        Register("min", 1, v => Extreme(AsList(v[0]), "lt"));
        Register("max", 1, v => Extreme(AsList(v[0]), "gt"));
        Register("any", 2, v => Predicate(v, all: false));
        Register("all", 2, v => Predicate(v, all: true));
        BuiltInNames = [.. Functions.Keys.Order(StringComparer.Ordinal)];
    }

    /// <summary>Registers a trusted function; built-ins cannot be replaced.</summary>
    public static void Register(string name, int? arity, Func<IReadOnlyList<RuleValue>, RuleValue> invoke)
    {
        if (string.IsNullOrEmpty(name) || !char.IsAsciiLetterLower(name[0])
            || !name.Skip(1).All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))
            throw new ArgumentException($"invalid rule function name: {name}", nameof(name));
        if (!Functions.TryAdd(name, new RuleFunction(arity, invoke)))
            throw new ArgumentException($"rule function already registered: {name}", nameof(name));
    }

    public static bool TryGet(string name, out RuleFunction function) => Functions.TryGetValue(name, out function!);

    public static IReadOnlyList<string> Names => [.. Functions.Keys.Order(StringComparer.Ordinal)];

    internal static bool CompareEq(RuleValue a, RuleValue b) => (a, b) switch
    {
        (RuleValue.ListValue or RuleValue.RowValue, _) or (_, RuleValue.ListValue or RuleValue.RowValue) =>
            throw new RuleException(RuleErrorCodes.Type, "eq/ne are not defined on lists or rows"),
        (RuleValue.NullValue, RuleValue.NullValue) => true,
        (RuleValue.NullValue, _) or (_, RuleValue.NullValue) => false,
        (RuleValue.BoolValue x, RuleValue.BoolValue y) => x.V == y.V,
        (RuleValue.DecimalValue x, RuleValue.DecimalValue y) => x.V == y.V,
        (RuleValue.StringValue x, RuleValue.StringValue y) => x.V == y.V,
        (RuleValue.DateValue x, RuleValue.DateValue y) => x.V == y.V,
        (RuleValue.DateTimeValue x, RuleValue.DateTimeValue y) => x.V.UtcDateTime == y.V.UtcDateTime,
        _ => false,
    };

    internal static bool CompareOrder(string op, RuleValue a, RuleValue b)
    {
        var comparison = (a, b) switch
        {
            (RuleValue.NullValue, _) or (_, RuleValue.NullValue) =>
                throw new RuleException(RuleErrorCodes.Type, "ordered comparison with null"),
            (RuleValue.BoolValue, _) or (_, RuleValue.BoolValue) =>
                throw new RuleException(RuleErrorCodes.Type, "ordered comparison is not defined on bool"),
            (RuleValue.ListValue or RuleValue.RowValue, _) or (_, RuleValue.ListValue or RuleValue.RowValue) =>
                throw new RuleException(RuleErrorCodes.Type, "ordered comparison is not defined on list or row"),
            (RuleValue.DecimalValue x, RuleValue.DecimalValue y) => x.V.CompareTo(y.V),
            (RuleValue.StringValue x, RuleValue.StringValue y) => string.CompareOrdinal(x.V, y.V),
            (RuleValue.DateValue x, RuleValue.DateValue y) => x.V.CompareTo(y.V),
            (RuleValue.DateTimeValue x, RuleValue.DateTimeValue y) => x.V.UtcDateTime.CompareTo(y.V.UtcDateTime),
            _ => throw new RuleException(RuleErrorCodes.Type, "ordered comparison across different types"),
        };
        return op switch
        {
            "lt" => comparison < 0,
            "lte" => comparison <= 0,
            "gt" => comparison > 0,
            _ => comparison >= 0,
        };
    }

    internal static bool AsBool(RuleValue v) =>
        v is RuleValue.BoolValue boolean
            ? boolean.V
            : throw new RuleException(RuleErrorCodes.Type, $"expected bool, got {v.GetType().Name}");

    internal static decimal AsDecimal(RuleValue v) =>
        v is RuleValue.DecimalValue d
            ? d.V
            : throw new RuleException(RuleErrorCodes.Type, $"expected decimal, got {v.GetType().Name}");

    private static string AsString(RuleValue v) =>
        v is RuleValue.StringValue s
            ? s.V
            : throw new RuleException(RuleErrorCodes.Type, $"expected string, got {v.GetType().Name}");

    private static RuleValue.ListValue AsList(RuleValue v) =>
        v as RuleValue.ListValue
        ?? throw new RuleException(RuleErrorCodes.Type, $"expected list, got {v.GetType().Name}");

    private static RuleValue Extreme(RuleValue.ListValue list, string op)
    {
        RuleValue? best = null;
        foreach (var item in list.V)
        {
            if (item is RuleValue.NullValue) continue;
            if (best is null || CompareOrder(op, item, best)) best = item;
        }
        return best ?? new RuleValue.NullValue();
    }

    private static RuleValue Predicate(IReadOnlyList<RuleValue> args, bool all)
    {
        var list = AsList(args[0]);
        var field = AsString(args[1]);
        var result = all;
        foreach (var item in list.V)
        {
            if (item is RuleValue.NullValue) continue;
            var row = item as RuleValue.RowValue
                ?? throw new RuleException(RuleErrorCodes.Type, $"expected row, got {item.GetType().Name}");
            if (!row.V.TryGetValue(field, out var cell) || cell is RuleValue.NullValue) continue;
            var value = AsBool(cell);
            result = all ? result && value : result || value;
        }
        return new RuleValue.BoolValue(result);
    }

    private static DateOnly AsDate(RuleValue v) =>
        v is RuleValue.DateValue date
            ? date.V
            : throw new RuleException(RuleErrorCodes.Type, $"expected date, got {v.GetType().Name}");

    private static decimal DurationSeconds(string text)
    {
        var match = DurationPattern.Match(text);
        if (!match.Success || match.Groups.Values.Skip(1).All(group => !group.Success))
            throw new RuleException(RuleErrorCodes.Type, $"cannot parse duration \"{text}\"");
        decimal Part(string group, decimal perUnit) => match.Groups[group].Success
            ? decimal.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) * perUnit
            : 0;
        return Part("days", 86400) + Part("hours", 3600) + Part("minutes", 60) + Part("seconds", 1);
    }
}
