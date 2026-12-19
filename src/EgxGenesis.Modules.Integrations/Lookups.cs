using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Integrations;

public enum LookupOutcome { Ok, Denied, NotFound, Unavailable }

public sealed record LookupItem(string Value, string Label);

public sealed record LookupResult(LookupOutcome Outcome, IReadOnlyList<LookupItem> Items);

public interface ILookups
{
    Task<LookupResult> GetAsync(
        Guid applicationId, int releaseNo, Guid actorId, string[] groups,
        string key, string? query, string lang, IReadOnlyDictionary<string, string?> inputs,
        CancellationToken cancellationToken = default);
}

internal sealed class LookupsModule(IServiceProvider services) : ILookups
{
    private const int MinCacheSeconds = 60;
    private const int StaleWindowSeconds = 300;
    private const int StaleExpirySeconds = 600;
    private const int MaxTimeoutSeconds = 30;
    private const int MaxRowCount = 200;

    private sealed record LookupCacheEntry(DateTimeOffset FetchedAt, IReadOnlyList<LookupItem> Items);

    public async Task<LookupResult> GetAsync(Guid applicationId, int releaseNo, Guid actorId,
        string[] groups, string key, string? query, string lang,
        IReadOnlyDictionary<string, string?> inputs,
        CancellationToken cancellationToken = default)
    {
        var applications = services.GetRequiredService<IApplications>();
        var lookupDefinition = await applications.GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.Lookup, key, cancellationToken);
        if (lookupDefinition is null)
            return new LookupResult(LookupOutcome.NotFound, []);
        LookupDefinition lookup;
        IReadOnlyList<LookupInput> lookupInputs;
        try
        {
            lookup = LookupDefinition.Parse(lookupDefinition.Content);
            lookupInputs = DependentLookup.Parse(lookupDefinition.Content);
        }
        catch (InvalidOperationException)
        {
            return new LookupResult(LookupOutcome.Unavailable, []);
        }

        var access = services.GetRequiredService<IAccess>();
        if (!await access.CanAsync(applicationId, actorId, groups, "read", lookup.Entity, cancellationToken))
            return new LookupResult(LookupOutcome.Denied, []);

        // #159: only the Lookup's declared inputs are read; a missing or hidden parent yields
        // an empty list without calling the Data Operation.
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        var missingParent = false;
        foreach (var input in lookupInputs)
        {
            if (input.From == "constant")
            {
                resolved[input.Name] = input.Source;
                continue;
            }
            inputs.TryGetValue(input.Name, out var value);
            if (string.IsNullOrEmpty(value))
                missingParent = true;
            resolved[input.Name] = value;
        }
        if (missingParent)
            return new LookupResult(LookupOutcome.Ok, []);
        var inputsSuffix = InputsSuffix(resolved);

        // The Release pins both definitions (ADR-0006); a Draft or a newer Version is never read.
        var operationDefinition = await applications.GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.DataOperation, lookup.OperationKey, cancellationToken);
        if (operationDefinition is null
            || !DataOperationDefinition.TryParse(operationDefinition.Content, out var parsed, out _)
            || parsed is null)
            return new LookupResult(LookupOutcome.Unavailable, []);
        var timeoutSeconds = Math.Clamp(parsed.TimeoutSeconds, 1, MaxTimeoutSeconds);
        var maxRows = Math.Clamp(parsed.MaxRows, 1, MaxRowCount);

        var cache = services.GetRequiredService<IMemoryCache>();
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var cacheSeconds = CacheSeconds(lookup);
        var cacheKey = CacheKey(applicationId, releaseNo, key, lang, inputsSuffix);
        var staleKey = StaleKey(applicationId, releaseNo, key, lang, inputsSuffix);
        if (cache.TryGetValue<LookupCacheEntry>(cacheKey, out var cached)
            && cached is not null
            && timeProvider.GetUtcNow() - cached.FetchedAt < TimeSpan.FromSeconds(cacheSeconds))
            return new LookupResult(LookupOutcome.Ok, Filter(cached.Items, query, maxRows));

        // RunAsync is the checked path (ADR-0024): it resolves the pinned Data Operation, checks
        // that the Data Source exists and validates the Operation against its current mode.
        var integrations = services.GetRequiredService<IIntegrations>();
        var operationInput = new Dictionary<string, object?>(StringComparer.Ordinal) { ["lang"] = lang };
        foreach (var (name, value) in resolved)
            operationInput[name] = value;
        OperationResult result;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                result = await integrations.RunAsync(applicationId, lookup.OperationKey,
                    operationInput, actorId, groups, timeout.Token, releaseNo: releaseNo);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = OperationResult.Timeout();
            }
        }

        if (result.Outcome != OperationOutcome.Ok)
            return Outage(cache, timeProvider, staleKey, query, maxRows);

        var labelColumn = lang == "ar" ? lookup.LabelAr : lookup.LabelEn;
        var items = new List<LookupItem>(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            if (!row.TryGetValue(lookup.ValueColumn, out var value)
                || !row.TryGetValue(labelColumn, out var label))
                return Outage(cache, timeProvider, staleKey, query, maxRows);
            items.Add(new LookupItem(OperationTemplates.Format(value), OperationTemplates.Format(label)));
        }
        items.Sort((left, right) => StringComparer.Ordinal.Compare(left.Value, right.Value));

        var fetchedAt = timeProvider.GetUtcNow();
        cache.Set(cacheKey, new LookupCacheEntry(fetchedAt, items), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSeconds),
        });
        cache.Set(staleKey, new LookupCacheEntry(fetchedAt, items), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(StaleExpirySeconds),
        });
        return new LookupResult(LookupOutcome.Ok, Filter(items, query, maxRows));
    }

    private static LookupResult Outage(IMemoryCache cache, TimeProvider timeProvider, string staleKey,
        string? query, int maxRows)
    {
        if (cache.TryGetValue<LookupCacheEntry>(staleKey, out var stale)
            && stale is not null
            && timeProvider.GetUtcNow() - stale.FetchedAt <= TimeSpan.FromSeconds(StaleWindowSeconds))
            return new LookupResult(LookupOutcome.Ok, Filter(stale.Items, query, maxRows));
        return new LookupResult(LookupOutcome.Unavailable, []);
    }

    private int CacheSeconds(LookupDefinition lookup)
    {
        var seconds = lookup.CacheSeconds;
        // LookupDefinition.Parse already turns an omitted cacheSeconds into its 60 s default;
        // Lookups:CacheSeconds is the configured fallback for that default.
        if (seconds == LookupDefinition.DefaultCacheSeconds
            && int.TryParse(services.GetService<IConfiguration>()?["Lookups:CacheSeconds"], out var configured))
            seconds = configured;
        return Math.Clamp(seconds, MinCacheSeconds, LookupDefinition.MaxCacheSeconds);
    }

    private static IReadOnlyList<LookupItem> Filter(IReadOnlyList<LookupItem> items, string? query, int maxRows)
    {
        IEnumerable<LookupItem> filtered = items;
        if (!string.IsNullOrWhiteSpace(query))
            filtered = filtered.Where(item =>
                item.Value.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Label.Contains(query, StringComparison.OrdinalIgnoreCase));
        return filtered.Take(maxRows).ToArray();
    }

    private static string InputsSuffix(IReadOnlyDictionary<string, string?> inputs) =>
        JsonSerializer.Serialize(inputs.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new { name = pair.Key, value = pair.Value }));

    private static string CacheKey(Guid applicationId, int releaseNo, string key, string lang, string inputs) =>
        $"lookups:{applicationId:N}:{releaseNo}:{key}:{lang}:{inputs}";

    private static string StaleKey(Guid applicationId, int releaseNo, string key, string lang, string inputs) =>
        $"lookups:stale:{applicationId:N}:{releaseNo}:{key}:{lang}:{inputs}";
}
