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
        string key, string? query, string lang, CancellationToken cancellationToken = default);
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
        CancellationToken cancellationToken = default)
    {
        var applications = services.GetRequiredService<IApplications>();
        var lookupDefinition = await applications.GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.Lookup, key, cancellationToken);
        if (lookupDefinition is null)
            return new LookupResult(LookupOutcome.NotFound, []);
        LookupDefinition lookup;
        try
        {
            lookup = LookupDefinition.Parse(lookupDefinition.Content);
        }
        catch (InvalidOperationException)
        {
            return new LookupResult(LookupOutcome.Unavailable, []);
        }

        var access = services.GetRequiredService<IAccess>();
        if (!await access.CanAsync(applicationId, actorId, groups, "read", lookup.Entity, cancellationToken))
            return new LookupResult(LookupOutcome.Denied, []);

        // The Release pins both definitions (ADR-0006); a Draft or a newer Version is never read.
        var operationDefinition = await applications.GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.DataOperation, lookup.OperationKey, cancellationToken);
        if (operationDefinition is null
            || !DataOperationDefinition.TryParse(operationDefinition.Content, out var parsed, out _)
            || parsed is null)
            return new LookupResult(LookupOutcome.Unavailable, []);
        var timeoutSeconds = Math.Clamp(parsed.TimeoutSeconds, 1, MaxTimeoutSeconds);
        var maxRows = Math.Clamp(parsed.MaxRows, 1, MaxRowCount);
        var operation = parsed with { TimeoutSeconds = timeoutSeconds, MaxRows = maxRows };

        var cache = services.GetRequiredService<IMemoryCache>();
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var cacheSeconds = CacheSeconds(lookup);
        var cacheKey = CacheKey(applicationId, releaseNo, key, lang);
        if (cache.TryGetValue<LookupCacheEntry>(cacheKey, out var cached)
            && cached is not null
            && timeProvider.GetUtcNow() - cached.FetchedAt < TimeSpan.FromSeconds(cacheSeconds))
            return new LookupResult(LookupOutcome.Ok, Filter(cached.Items, query, maxRows));

        // The fake host registers the connector unkeyed (#234 tests); production registers it by kind.
        var connector = services.GetService<IDataSourceConnector>()
            ?? services.GetRequiredKeyedService<IDataSourceConnector>(operation.Kind);
        OperationResult result;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                result = await connector.ExecuteAsync(applicationId, operation,
                    new Dictionary<string, object?> { ["lang"] = lang }, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = OperationResult.Timeout();
            }
        }

        if (result.Outcome != OperationOutcome.Ok)
            return Outage(cache, timeProvider, applicationId, releaseNo, key, lang, query, maxRows);

        var labelColumn = lang == "ar" ? lookup.LabelAr : lookup.LabelEn;
        var items = new List<LookupItem>(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            if (!row.TryGetValue(lookup.ValueColumn, out var value)
                || !row.TryGetValue(labelColumn, out var label))
                return Outage(cache, timeProvider, applicationId, releaseNo, key, lang, query, maxRows);
            items.Add(new LookupItem(OperationTemplates.Format(value), OperationTemplates.Format(label)));
        }
        items.Sort((left, right) => StringComparer.Ordinal.Compare(left.Value, right.Value));

        var fetchedAt = timeProvider.GetUtcNow();
        cache.Set(cacheKey, new LookupCacheEntry(fetchedAt, items), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(cacheSeconds),
        });
        cache.Set(StaleKey(applicationId, releaseNo, key, lang),
            new LookupCacheEntry(fetchedAt, items), new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(StaleExpirySeconds),
            });
        return new LookupResult(LookupOutcome.Ok, Filter(items, query, maxRows));
    }

    private static LookupResult Outage(IMemoryCache cache, TimeProvider timeProvider, Guid applicationId,
        int releaseNo, string key, string lang, string? query, int maxRows)
    {
        if (cache.TryGetValue<LookupCacheEntry>(StaleKey(applicationId, releaseNo, key, lang), out var stale)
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

    private static string CacheKey(Guid applicationId, int releaseNo, string key, string lang) =>
        $"lookups:{applicationId:N}:{releaseNo}:{key}:{lang}";

    private static string StaleKey(Guid applicationId, int releaseNo, string key, string lang) =>
        $"lookups:stale:{applicationId:N}:{releaseNo}:{key}:{lang}";
}
