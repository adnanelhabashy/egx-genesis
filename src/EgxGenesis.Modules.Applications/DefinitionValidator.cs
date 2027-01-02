using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Records;
using EgxGenesis.Pages;
using EgxGenesis.Plugins;
using EgxGenesis.Rules;
using EgxGenesis.Themes;

namespace EgxGenesis.Modules.Applications;

/// <summary>One validation failure, tied to the Definition whose Draft caused it (#216), so
/// Publish can return the failing kind and key beside the messages.</summary>
public sealed record DefinitionError(DefinitionKind Kind, string Key, string Message);

/// <summary>A changed Definition cannot be published (#216); the first failing Definition is
/// named so the Review screen can show its errors in that row, and nothing was released.</summary>
public sealed class DefinitionValidationException(DefinitionKind kind, string key, IReadOnlyList<string> errors)
    : Exception(errors.FirstOrDefault() ?? "Invalid Definition")
{
    public DefinitionKind Kind { get; } = kind;
    public string Key { get; } = key;
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>A RolePermissions Definition names an Entity or field its Release does not
/// contain (issue #174); <see cref="Detail"/> is <c>entity:Key</c> or <c>field:Entity.Field</c>.</summary>
public sealed class InvalidPermissionException(string detail)
    : Exception($"The RolePermissions Definition names an unknown permission target: {detail}")
{
    public string Detail { get; } = detail;
}

// Publish validation (ADR-0006, #210): every changed Draft is checked before the Elsa call
// and before any row is written, so one invalid Definition activates nothing.
public static class DefinitionValidator
{
    public static async Task<IReadOnlyList<DefinitionError>> ValidateAsync(Guid applicationId,
        IReadOnlyList<DraftDefinition> drafts, IRecords records, IApplications applications,
        ComponentRegistry? pageComponents = null, CancellationToken cancellationToken = default,
        IDataOperationValidator? dataOperations = null, RuleFunctionAdapter? ruleFunctions = null,
        IReadOnlySet<string>? enabledPluginTypes = null, IReadOnlySet<string>? knownPluginTypes = null)
    {
        // A Page is checked before the Elsa call and before any row: an unknown Component, a
        // forbidden prop or a role the Release does not define activates nothing (#203).
        if (drafts.Any(draft => draft.Kind == DefinitionKind.Page))
        {
            var pageErrors = ValidatePages(drafts,
                await applications.GetRoleKeysAsync(applicationId, cancellationToken), pageComponents);
            if (pageErrors.Count > 0)
                throw new InvalidPageSchemaException(pageErrors);
        }

        var lookups = new Dictionary<string, string>(StringComparer.Ordinal);
        var operations = new Dictionary<string, string>(StringComparer.Ordinal);
        var forms = new Dictionary<string, string>(StringComparer.Ordinal);
        if (drafts.Any(draft => draft.Kind is DefinitionKind.Lookup or DefinitionKind.Form or DefinitionKind.DataOperation))
        {
            foreach (var draft in await applications.GetDraftsAsync(applicationId, DefinitionKind.Lookup, cancellationToken))
                lookups[draft.Key] = draft.Content;
            foreach (var draft in drafts.Where(draft => draft.Kind == DefinitionKind.Lookup))
                lookups[draft.Key] = draft.Content;
            foreach (var draft in await applications.GetDraftsAsync(applicationId, DefinitionKind.Form, cancellationToken))
                forms[draft.Key] = draft.Content;
            foreach (var draft in drafts.Where(draft => draft.Kind == DefinitionKind.Form))
                forms[draft.Key] = draft.Content;
            if (lookups.Count > 0)
            {
                foreach (var draft in await applications.GetDraftsAsync(applicationId, DefinitionKind.DataOperation, cancellationToken))
                    operations[draft.Key] = draft.Content;
                foreach (var draft in drafts.Where(draft => draft.Kind == DefinitionKind.DataOperation))
                    operations[draft.Key] = draft.Content;
            }
        }

        var errors = new List<DefinitionError>();
        var changes = new List<DataModelChangeError>();
        // A Release's RolePermissions may name only Entities and fields that Release carries;
        // changed DataModel Drafts count, unchanged ones keep their published Version (#174).
        // A Form bound to a Data Model of the same Release validates against that Draft too,
        // so a Creator can introduce an Entity and its Form in one Publish.
        var changedModels = new Dictionary<string, IReadOnlyList<DataModelField>>(StringComparer.Ordinal);
        foreach (var draft in drafts.Where(draft => draft.Kind == DefinitionKind.DataModel))
        {
            try
            {
                changedModels[draft.Key] = DataModelDefinition.Parse(draft.Content);
            }
            catch (ArgumentException)
            {
                // Reported by the DataModel case below.
            }
        }
        var models = changedModels.ToDictionary(model => model.Key,
            model => model.Value.Select(field => field.Name).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var fieldDefinitions = new Dictionary<string, IReadOnlyList<DataModelField>>(changedModels, StringComparer.Ordinal);
        var endpointKeys = new HashSet<string>(StringComparer.Ordinal);
        if (drafts.Any(draft => draft.Kind == DefinitionKind.RolePermissions))
        {
            foreach (var endpoint in await applications.GetActiveDefinitionsAsync(
                         applicationId, DefinitionKind.Endpoint, cancellationToken))
                endpointKeys.Add(endpoint.Key);
        }
        if (drafts.Any(draft => draft.Kind == DefinitionKind.ReportingView))
        {
            var viewsByKey = (await applications.GetActiveDefinitionsAsync(
                    applicationId, DefinitionKind.ReportingView, cancellationToken))
                .ToDictionary(view => view.Key, view => view.Content, StringComparer.Ordinal);
            foreach (var draft in drafts.Where(draft => draft.Kind == DefinitionKind.ReportingView))
            {
                if (ReportingViewDefinition.Validate(draft.Content, out var candidate) is { } invalid)
                    throw new ReportingViewValidationException(invalid.Code, invalid.Message);
                if (!models.ContainsKey(candidate!.Entity)
                    && await records.GetFieldDefinitionsAsync(applicationId, candidate.Entity,
                        cancellationToken) is null)
                    throw new ReportingViewValidationException("reporting_view_invalid_field",
                        $"""entity "{candidate.Entity}" is not a Data Model in this Release.""");
                viewsByKey[draft.Key] = draft.Content;
            }
            var byTarget = new Dictionary<(string Entity, string Role), string>();
            foreach (var (key, content) in viewsByKey)
            {
                ReportingViewDefinition.Validate(content, out var view);
                if (!byTarget.TryAdd((view!.Entity, view.Role), key))
                    throw new ReportingViewValidationException("reporting_view_duplicate",
                        $"""Reporting Views "{byTarget[(view.Entity, view.Role)]}" and "{key}" both target {view.Entity} for role "{view.Role}".""");
            }
        }
        foreach (var endpoint in drafts.Where(draft => draft.Kind == DefinitionKind.Endpoint))
            endpointKeys.Add(endpoint.Key);
        foreach (var workflow in drafts.Where(draft => draft.Kind == DefinitionKind.Workflow))
            foreach (var step in ExtractStepEndpoints(workflow.Key, workflow.Content))
                endpointKeys.Add(step.EndpointKey);

        // #237: a Rule may call only the built-in functions and the Application's enabled plugins.
        HashSet<string>? allowedFunctions = null;
        if (ruleFunctions is not null && drafts.Any(draft => draft.Kind == DefinitionKind.Form))
        {
            allowedFunctions = RuleFunctions.BuiltInNames.ToHashSet(StringComparer.Ordinal);
            allowedFunctions.UnionWith(await ruleFunctions.EnabledFunctionsAsync(applicationId, cancellationToken));
        }

        foreach (var draft in drafts.OrderBy(draft => draft.Kind).ThenBy(draft => draft.Key, StringComparer.Ordinal))
        {
            switch (draft.Kind)
            {
                case DefinitionKind.Form:
                    foreach (var error in await ValidateFormAsync(applicationId, draft.Content, changedModels,
                                 records, allowedFunctions, enabledPluginTypes, knownPluginTypes, cancellationToken))
                        errors.Add(new DefinitionError(DefinitionKind.Form, draft.Key, error));
                    foreach (var lookupKey in FormioSchema.Lookups(draft.Content).Values
                                 .Distinct(StringComparer.Ordinal))
                        if (!lookups.ContainsKey(lookupKey))
                            errors.Add(new DefinitionError(DefinitionKind.Form, draft.Key,
                                $"lookup \"{lookupKey}\": no Lookup Definition in the Release"));
                    break;
                case DefinitionKind.DataModel:
                {
                    // #98: an invalid or unsafe Data Model rejects Publish with ArgumentException
                    // (mapped to 400 invalid_data_model) before any Version, DDL or Release row.
                    var parsed = DataModelDefinition.Parse(draft.Content);
                    ManagedTables.ValidateIdentifiers(draft.Key, parsed);
                    var storage = DataModelDefinition.StorageMode(draft.Content);
                    if (storage == ManagedTables.ManagedStorage)
                        ManagedTables.ValidateManagedTypes(parsed);
                    await records.RefuseStartedSwitchAsync(applicationId, draft.Key, draft.Content, cancellationToken);
                    if (await records.GetLatestDefinitionAsync(applicationId, draft.Key, cancellationToken) is { } previous)
                    {
                        if (DataModelDefinition.StorageMode(previous) != storage)
                            throw new ArgumentException(
                                $"Storage Mode cannot change for Entity \"{draft.Key}\" (only #100).");
                        changes.AddRange(DataModelChanges.Validate(previous, draft.Content));
                    }
                    // #539: a live Form this Publish does not change would go on filling the hidden field.
                    if (parsed.Any(field => field.Retired))
                        foreach (var form in await applications.GetActiveDefinitionsAsync(
                                     applicationId, DefinitionKind.Form, cancellationToken))
                        {
                            if (drafts.Any(other => other.Kind == DefinitionKind.Form && other.Key == form.Key))
                                continue;
                            var bound = FormioSchema.Binding(form.Content);
                            if (string.Equals(bound.Entity, draft.Key, StringComparison.Ordinal))
                                errors.AddRange(RetiredFormKeys(bound.Keys, draft.Key, parsed)
                                    .Select(error => new DefinitionError(DefinitionKind.Form, form.Key, error)));
                        }
                    break;
                }
                case DefinitionKind.RolePermissions:
                {
                    var structural = ValidateRolePermissions(draft.Content).ToArray();
                    if (structural.Length == 0)
                        await ValidateRoleReferencesAsync(draft.Content, models, fieldDefinitions, endpointKeys,
                            applicationId, records, cancellationToken);
                    foreach (var error in structural)
                        errors.Add(new DefinitionError(DefinitionKind.RolePermissions, draft.Key, error));
                    break;
                }
                case DefinitionKind.Endpoint:
                    try
                    {
                        using var endpointDocument = JsonDocument.Parse(draft.Content);
                        EndpointDefinition.Parse(draft.Key, endpointDocument.RootElement);
                    }
                    catch (EndpointDefinitionException exception)
                    {
                        errors.Add(new DefinitionError(DefinitionKind.Endpoint, draft.Key, exception.Message));
                    }
                    catch (JsonException exception)
                    {
                        errors.Add(new DefinitionError(DefinitionKind.Endpoint, draft.Key, exception.Message));
                    }
                    break;
                case DefinitionKind.EntryPoint:
                    // #178: the Form, Workflow and record Entity an EntryPoint starts with; the
                    // Entity must be part of this Release (a changed model or a published one).
                    if (EntryPointDefinition.Validate(draft.Content) is { } message)
                    {
                        errors.Add(new DefinitionError(DefinitionKind.EntryPoint, draft.Key, message));
                        break;
                    }
                    var entryPoint = EntryPointDefinition.Parse(draft.Content);
                    if (!models.ContainsKey(entryPoint.RecordEntity)
                        && await records.GetFieldDefinitionsAsync(applicationId, entryPoint.RecordEntity,
                            cancellationToken) is null)
                        errors.Add(new DefinitionError(DefinitionKind.EntryPoint, draft.Key,
                            $"""recordEntity "{entryPoint.RecordEntity}" is not an Entity in this Release."""));
                    break;
                case DefinitionKind.Theme:
                    foreach (var error in ThemeTokens.ValidateJson(draft.Content))
                        errors.Add(new DefinitionError(DefinitionKind.Theme, draft.Key, error));
                    break;
                case DefinitionKind.Report:
                {
                    if (!TryReadReportView(draft.Content, out var reportView))
                        throw new ReportingViewValidationException("report_invalid_definition",
                            $"Report \"{draft.Key}\" needs a title, view, parameters and layout.");
                    var changedView = drafts.Any(d => d.Kind == DefinitionKind.ReportingView && d.Key == reportView);
                    if (!changedView && await applications.GetActiveDefinitionAsync(applicationId,
                            DefinitionKind.ReportingView, reportView, cancellationToken) is null)
                        throw new ReportingViewValidationException("reporting_view_required",
                            $"Report \"{draft.Key}\" must reference a Reporting View Definition of the same Application.");
                    break;
                }
                case DefinitionKind.Menu:
                    if (MenuDefinition.Validate(draft.Content) is { } menuError)
                        errors.Add(new DefinitionError(DefinitionKind.Menu, draft.Key, menuError));
                    break;
                case DefinitionKind.Grid:
                    // #101: a Grid names only fields in the Release's Data Model; the Entity
                    // is checked against the changed DataModel Drafts and the published one.
                    try
                    {
                        var entity = GridDefinitions.EntityOf(draft.Content);
                        IReadOnlyList<string>? fieldNames;
                        if (changedModels.TryGetValue(entity, out var changed))
                            fieldNames = changed.Select(field => field.Name).ToArray();
                        else
                            fieldNames = (await records.GetFieldDefinitionsAsync(applicationId, entity,
                                cancellationToken))?.Select(field => field.Name).ToArray();
                        if (fieldNames is null)
                            errors.Add(new DefinitionError(DefinitionKind.Grid, draft.Key,
                                $"""entity "{entity}" is not a Data Model in this Release."""));
                        else
                            GridDefinitions.Parse(draft.Content, fieldNames);
                    }
                    catch (ArgumentException exception)
                    {
                        errors.Add(new DefinitionError(DefinitionKind.Grid, draft.Key, exception.Message));
                    }
                    break;
                case DefinitionKind.DataOperation:
                    if (dataOperations is null)
                    {
                        errors.Add(new DefinitionError(DefinitionKind.DataOperation, draft.Key,
                            "Data Operation validation is not configured."));
                        break;
                    }
                    foreach (var error in await dataOperations.ValidateAsync(applicationId, draft.Content,
                                 cancellationToken))
                        errors.Add(new DefinitionError(DefinitionKind.DataOperation, draft.Key, error));
                    break;
                case DefinitionKind.Workflow:
                    if (HasScheduledStart(draft.Content))
                        errors.Add(new DefinitionError(DefinitionKind.Workflow, draft.Key,
                            "scheduled starts come from an EntryPoint cron (#178)"));
                    foreach (var error in await ValidateEvaluateRuleAsync(
                                 applicationId, draft.Content, drafts, applications, cancellationToken))
                        errors.Add(new DefinitionError(DefinitionKind.Workflow, draft.Key, error));
                    foreach (var error in await ValidateHumanTasksAsync(
                                 applicationId, draft.Content, drafts, applications, cancellationToken))
                        errors.Add(new DefinitionError(DefinitionKind.Workflow, draft.Key, error));
                    foreach (var error in await ValidateRecordActivitiesAsync(
                                 applicationId, draft.Content, models, records, cancellationToken))
                        errors.Add(new DefinitionError(DefinitionKind.Workflow, draft.Key, error));
                    break;
            }
        }
        foreach (var (lookupKey, content) in lookups.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var lookupErrors = ValidateLookup(lookupKey, content, operations).ToList();
            errors.AddRange(lookupErrors);
            if (lookupErrors.Count > 0)
                continue;
            // #159: field/type/cycle/depth rules are checked against every Form Draft in the
            // Release that binds this Lookup, with all Lookup Drafts visible to the graph.
            var formErrors = new HashSet<string>(StringComparer.Ordinal);
            foreach (var formContent in forms.Values)
            {
                if (!FormioSchema.Lookups(formContent).Values.Contains(lookupKey, StringComparer.Ordinal))
                    continue;
                foreach (var error in DependentLookup.Validate(content, formContent, lookups))
                    formErrors.Add($"lookup \"{lookupKey}\": {error}");
            }
            foreach (var message in formErrors)
                errors.Add(new DefinitionError(DefinitionKind.Lookup, lookupKey, message));
        }
        // One pass, before Elsa and before any row: a non-additive model activates nothing.
        if (changes.Count > 0)
            throw new InvalidDataModelChangeException(changes);
        return errors;
    }

    /// <summary>Every invalid Page Draft's errors, ordered by key (#203).</summary>
    internal static IReadOnlyList<string> ValidatePages(IReadOnlyList<DraftDefinition> drafts,
        IReadOnlyCollection<string> knownRoles, ComponentRegistry? registry)
    {
        var errors = new List<string>();
        foreach (var draft in drafts.Where(draft => draft.Kind == DefinitionKind.Page)
                     .OrderBy(draft => draft.Key, StringComparer.Ordinal))
            errors.AddRange(PageSchema.ValidatePublish(draft.Content, knownRoles, registry));
        return errors;
    }

    public static void ThrowIfInvalid(IReadOnlyList<DefinitionError> errors)
    {
        if (errors.Count == 0)
            return;
        // Errors are ordered by kind then key, so this is the first failing Definition.
        var first = errors[0];
        throw new DefinitionValidationException(first.Kind, first.Key,
            errors.Where(error => error.Kind == first.Kind && error.Key == first.Key)
                .Select(error => error.Message).ToArray());
    }

    private static bool TryReadReportView(string content, out string view)
    {
        view = "";
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("view", out var viewElement) || viewElement.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.String)
                return false;
            view = viewElement.GetString()!;
            return view.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<IReadOnlyList<string>> ValidateFormAsync(Guid applicationId,
        string content, IReadOnlyDictionary<string, IReadOnlyList<DataModelField>> changedModels,
        IRecords records, IReadOnlyCollection<string>? allowedFunctions,
        IReadOnlySet<string>? enabledPluginTypes, IReadOnlySet<string>? knownPluginTypes,
        CancellationToken cancellationToken)
    {
        var errors = FormioSchema.UnsupportedFeatures(content, enabledPluginTypes, knownPluginTypes);
        if (errors.Count > 0)
            return errors;

        var binding = FormioSchema.Binding(content);
        if (binding.Entity is not null)
        {
            // A changed Data Model Draft is part of this Release; an unchanged Entity keeps the
            // Version the active Release carries.
            if (!changedModels.TryGetValue(binding.Entity, out var fields))
            {
                fields = await records.GetFieldDefinitionsAsync(applicationId, binding.Entity, cancellationToken);
                if (fields is null)
                    return [$"""entity: no published Data Model Version for "{binding.Entity}" """];
            }
            var retired = RetiredFormKeys(binding.Keys, binding.Entity, fields);
            if (retired.Length > 0)
                return retired;
            var known = fields.ToDictionary(
                field => field.Name,
                ToFormModelField,
                StringComparer.Ordinal);
            var unknown = binding.Keys.Where(key => !known.ContainsKey(key)).Distinct().ToArray();
            if (unknown.Length > 0)
                return unknown.Select(key =>
                    $"""component key "{key}" is not a field of Entity "{binding.Entity}" """).ToArray();
            var looser = FormioSchema.LooserThanModel(content, known);
            if (looser.Count > 0)
                return looser;
        }

        return FormRules.Validate(content, allowedFunctions).Select(error => $"rules: {error}").ToArray();
    }

    private static string[] RetiredFormKeys(IEnumerable<string> keys, string entity,
        IReadOnlyList<DataModelField> fields) =>
        keys.Distinct(StringComparer.Ordinal)
            .Where(key => fields.Any(field => field.Retired && field.Name == key))
            .Select(key => $"""component key "{key}" is a Retired Field of Entity "{entity}"; use the field that replaces it, or remove the component""")
            .ToArray();

    // #233: every Lookup in the Release binds a read-only Data Operation whose typed output
    // Names include the value and both label columns.
    private static IEnumerable<DefinitionError> ValidateLookup(string lookupKey, string content,
        IReadOnlyDictionary<string, string> operations)
    {
        var errors = LookupDefinition.Validate(content);
        if (errors.Count > 0)
        {
            foreach (var error in errors)
                yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                    $"lookup \"{lookupKey}\": {error}");
            yield break;
        }

        var definition = LookupDefinition.Parse(content);
        IReadOnlyList<LookupInput> inputs = [];
        string? inputError = null;
        try
        {
            inputs = DependentLookup.Parse(content);
        }
        catch (InvalidOperationException exception)
        {
            inputError = exception.Message;
        }
        if (inputError is not null)
        {
            yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                $"lookup \"{lookupKey}\": {inputError}");
            yield break;
        }
        if (!operations.TryGetValue(definition.OperationKey, out var operationContent))
        {
            yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                $"lookup \"{lookupKey}\": Data Operation \"{definition.OperationKey}\" is not in the Release");
            yield break;
        }

        var (readOnly, outputs, inputNames) = DataOperationShape(operationContent);
        if (!readOnly)
            yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                $"lookup \"{lookupKey}\": Data Operation \"{definition.OperationKey}\" is not read-only");
        foreach (var column in new[] { definition.ValueColumn, definition.LabelAr, definition.LabelEn }
                     .Distinct(StringComparer.Ordinal))
            if (!outputs.Contains(column))
                yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                    $"lookup \"{lookupKey}\": Data Operation \"{definition.OperationKey}\" has no output \"{column}\"");
        foreach (var input in inputs)
            if (!inputNames.Contains(input.Name))
                yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                    $"lookup \"{lookupKey}\": input \"{input.Name}\" is not an input of Data Operation \"{definition.OperationKey}\"");
        if (definition.Search is { } search)
        {
            if (inputs.Any(input => string.Equals(input.Name, search.Input, StringComparison.OrdinalIgnoreCase)))
                yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                    $"lookup \"{lookupKey}\": search input \"{search.Input}\" collides with an input");
            if (!inputNames.Contains(search.Input))
                yield return new DefinitionError(DefinitionKind.Lookup, lookupKey,
                    $"lookup \"{lookupKey}\": search input \"{search.Input}\" is not an input of Data Operation \"{definition.OperationKey}\"");
        }
    }

    // Reads only the Data Operation fields a Lookup checks; Integrations validates the rest (#93).
    private static (bool ReadOnly, HashSet<string> Outputs, HashSet<string> Inputs) DataOperationShape(string content)
    {
        var empty = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, empty, empty);
            var readOnly = !root.TryGetProperty("readOnly", out var flag) || flag.ValueKind == JsonValueKind.True;
            var outputs = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("outputs", out var array) && array.ValueKind == JsonValueKind.Array)
                foreach (var item in array.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("name", out var name)
                        && name.ValueKind == JsonValueKind.String
                        && name.GetString() is { Length: > 0 } output)
                        outputs.Add(output);
            var inputs = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("inputs", out var inputArray) && inputArray.ValueKind == JsonValueKind.Array)
                foreach (var item in inputArray.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("name", out var name)
                        && name.ValueKind == JsonValueKind.String
                        && name.GetString() is { Length: > 0 } input)
                        inputs.Add(input);
            return (readOnly, outputs, inputs);
        }
        catch (JsonException)
        {
            return (false, empty, empty);
        }
    }

    private static IEnumerable<string> ValidateRolePermissions(string content)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ["content is not valid JSON"];
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("permissions", out var permissions)
            || permissions.ValueKind != JsonValueKind.Array)
            return ["""RolePermissions is an object with a "permissions" array."""];

        var errors = new List<string>();
        if (root.TryGetProperty("partnerRole", out var partnerRole)
            && partnerRole.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            errors.Add("\"partnerRole\" must be true or false.");
        foreach (var permission in permissions.EnumerateArray())
        {
            if (permission.ValueKind != JsonValueKind.Object
                || !NonEmptyString(permission, "action")
                || !NonEmptyString(permission, "entity")
                || permission.TryGetProperty("field", out var field) && field.ValueKind != JsonValueKind.String)
            {
                errors.Add("""Every permission needs a non-empty "action" and "entity" and an optional string "field".""");
                break;
            }
        }
        return errors;
    }

    // #72: an Evaluate Rule step reads a Rule from the Release being published, so Publish
    // rejects a missing Rule, a data key the Rule does not read, or a blank result variable.
    private static async Task<IReadOnlyList<string>> ValidateEvaluateRuleAsync(Guid applicationId,
        string content, IReadOnlyList<DraftDefinition> drafts, IApplications applications,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return [];
        }
        using (document)
        {
            var activities = new List<JsonElement>();
            FindEvaluateRuleActivities(document.RootElement, activities);
            if (activities.Count == 0)
                return [];

            // The Rule may be a changed Draft of this Publish or a Version the Release carries.
            var rules = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rule in await applications.GetActiveDefinitionsAsync(
                         applicationId, DefinitionKind.Rule, cancellationToken))
                rules[rule.Key] = rule.Content;
            foreach (var rule in drafts.Where(draft => draft.Kind == DefinitionKind.Rule))
                rules[rule.Key] = rule.Content;

            var errors = new List<string>();
            foreach (var activity in activities)
            {
                var ruleKey = InputValue(activity, "ruleKey");
                var resultVariable = InputValue(activity, "resultVariable");
                if (string.IsNullOrWhiteSpace(resultVariable))
                    errors.Add("ResultVariable is required.");
                if (string.IsNullOrWhiteSpace(ruleKey))
                {
                    errors.Add("RuleKey is required.");
                    continue;
                }
                if (!rules.TryGetValue(ruleKey, out var ruleContent))
                {
                    errors.Add($"""RuleKey "{ruleKey}" is not a Rule Definition in this Release.""");
                    continue;
                }
                var dataJson = InputValue(activity, "dataJson");
                if (string.IsNullOrWhiteSpace(dataJson))
                    continue;
                JsonDocument data;
                try
                {
                    data = JsonDocument.Parse(dataJson);
                }
                catch (JsonException)
                {
                    continue;
                }
                using (data)
                {
                    if (data.RootElement.ValueKind != JsonValueKind.Object)
                        continue;
                    var fields = RuleFields(ruleContent);
                    foreach (var key in data.RootElement.EnumerateObject().Select(property => property.Name))
                        if (!fields.Contains(key))
                            errors.Add($"""Data key "{key}" is not a field Rule "{ruleKey}" reads.""");
                }
            }
            return errors;
        }
    }

    // #176: every Human Task pins a Form and an Assignment from this Release, offers at
    // least one outcome and wires each one; every step it names exists in the same Workflow.
    private static async Task<IReadOnlyList<string>> ValidateHumanTasksAsync(Guid applicationId,
        string content, IReadOnlyList<DraftDefinition> drafts, IApplications applications,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return [];
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("root", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                root = wrapped;

            var humanTasks = new List<JsonElement>();
            FindHumanTaskActivities(root, humanTasks);
            if (humanTasks.Count == 0)
                return [];

            // A referenced key may be a changed Draft of this Publish or the Version the
            // Release already carries.
            var forms = new HashSet<string>(StringComparer.Ordinal);
            var formContents = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var form in await applications.GetActiveDefinitionsAsync(applicationId,
                         DefinitionKind.Form, cancellationToken))
            {
                forms.Add(form.Key);
                formContents[form.Key] = form.Content;
            }
            foreach (var form in drafts.Where(draft => draft.Kind == DefinitionKind.Form))
            {
                forms.Add(form.Key);
                formContents[form.Key] = form.Content;
            }
            var roles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var role in await applications.GetActiveDefinitionsAsync(applicationId,
                         DefinitionKind.RolePermissions, cancellationToken))
                roles.Add(role.Key);
            foreach (var role in drafts.Where(draft => draft.Kind == DefinitionKind.RolePermissions))
                roles.Add(role.Key);

            var humanTaskIds = humanTasks
                .Select(task => StringValue(task, "id"))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToHashSet(StringComparer.Ordinal);
            var connections = new List<(string ActivityId, string Port)>();
            CollectConnections(root, connections);

            var errors = new List<string>();
            foreach (var task in humanTasks)
            {
                var id = StringValue(task, "id") ?? "(unnamed)";
                var outcomes = ArrayValue(task, "allowedOutcomes");
                if (outcomes.Length == 0)
                    errors.Add($"Human Task \"{id}\": AllowedOutcomes needs at least one outcome.");
                foreach (var outcome in outcomes.Where(outcome =>
                             !connections.Contains((id, outcome))))
                    errors.Add($"Human Task \"{id}\": Outcome \"{outcome}\" has no connection.");

                var formKey = InputLiteral(task, "formKey");
                if (string.IsNullOrWhiteSpace(formKey))
                    errors.Add($"Human Task \"{id}\": FormKey is required.");
                else if (!forms.Contains(formKey))
                    errors.Add($"Human Task \"{id}\": Form \"{formKey}\" is not a Form Definition in this Release.");
                else
                {
                    ValidateStepFieldAccess(task, id, formKey, formContents[formKey], errors);
                    ValidateSignatureStep(task, id, formKey, formContents[formKey], outcomes, errors);
                }

                var assignee = InputLiteral(task, "assigneeId");
                var assignmentRole = InputLiteral(task, "assignmentRole");
                var rule = InputLiteral(task, "assignmentRule");
                var resolvesAssignment = rule is "requesters-manager" or "requester"
                    || (rule?.StartsWith("actor-of-step:", StringComparison.Ordinal) ?? false);
                if (!resolvesAssignment && string.IsNullOrWhiteSpace(assignee)
                    && string.IsNullOrWhiteSpace(assignmentRole))
                    errors.Add($"Human Task \"{id}\": an Assignment is required.");
                if (!string.IsNullOrWhiteSpace(assignmentRole) && !roles.Contains(assignmentRole))
                    errors.Add($"Human Task \"{id}\": Application Role \"{assignmentRole}\" is not a Role in this Release.");
                var escalationRole = InputLiteral(task, "escalationRole");
                if (!string.IsNullOrWhiteSpace(escalationRole) && !roles.Contains(escalationRole))
                    errors.Add($"Human Task \"{id}\": Escalation Role \"{escalationRole}\" is not a Role in this Release.");
                ValidateEmailApproval(task, id, assignee, assignmentRole, rule, outcomes, errors);

                if (rule?.StartsWith("actor-of-step:", StringComparison.Ordinal) == true)
                {
                    var stepId = rule["actor-of-step:".Length..].Trim();
                    if (!humanTaskIds.Contains(stepId))
                        errors.Add(
                            $"Human Task \"{id}\": actor-of-step \"{stepId}\" is not a Human Task step in this Workflow.");
                }
                foreach (var stepId in SplitIds(InputLiteral(task, "distinctFrom")))
                    if (!humanTaskIds.Contains(stepId))
                        errors.Add(
                            $"Human Task \"{id}\": DistinctFrom step \"{stepId}\" is not a Human Task step in this Workflow.");
            }
            return errors;
        }
    }

    // #400: a step's Field access narrows the role's grants. Every key must be a field of the
    // step's Form, every value read/write/hidden, and a required field the Form does not
    // prefill cannot be hidden (otherwise the step could never be completed).
    private static void ValidateStepFieldAccess(JsonElement task, string id, string formKey,
        string formContent, List<string> errors)
    {
        if (InputJson(task, "fieldAccess") is not { } raw)
            return;
        JsonDocument? parsed = null;
        JsonElement map = raw;
        if (raw.ValueKind == JsonValueKind.String)
        {
            try
            {
                parsed = JsonDocument.Parse(raw.GetString() ?? "");
                map = parsed.RootElement;
            }
            catch (JsonException)
            {
                map = default;
            }
        }
        using (parsed)
        {
            if (map.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"Human Task \"{id}\": field_access_invalid_value — FieldAccess must be a JSON object of field key to read, write or hidden. / مهمة \"{id}\": يجب أن تكون صلاحية الحقول كائناً JSON يربط مفاتيح الحقول بقيم read أو write أو hidden.");
                return;
            }
            var requirements = new Dictionary<string, (bool Required, bool Prefilled)>(StringComparer.Ordinal);
            foreach (var field in FormioSchema.FieldPaths(formContent))
                requirements.TryAdd(field.Path, (field.Required, field.Prefilled));
            foreach (var entry in map.EnumerateObject())
            {
                if (!requirements.TryGetValue(entry.Name, out var requirement))
                {
                    errors.Add($"Human Task \"{id}\": field_access_unknown_field — \"{entry.Name}\" is not a field on Form \"{formKey}\". / مهمة \"{id}\": الحقل \"{entry.Name}\" غير موجود في النموذج \"{formKey}\".");
                    continue;
                }
                if (entry.Value.ValueKind != JsonValueKind.String
                    || entry.Value.GetString() is not ("read" or "write" or "hidden"))
                {
                    errors.Add($"Human Task \"{id}\": field_access_invalid_value — \"{entry.Name}\" must be read, write or hidden. / مهمة \"{id}\": قيمة الحقل \"{entry.Name}\" يجب أن تكون read أو write أو hidden.");
                    continue;
                }
                if (entry.Value.GetString() == "hidden" && requirement.Required && !requirement.Prefilled)
                    errors.Add($"Human Task \"{id}\": field_access_hidden_required — required field \"{entry.Name}\" is hidden and Form \"{formKey}\" does not prefill it. / مهمة \"{id}\": الحقل المطلوب \"{entry.Name}\" مخفي ولا يملؤه النموذج \"{formKey}\" مسبقاً.");
            }
        }
    }

    // T8 (ADR-0060): a Signature Step needs an Attachment field on its Form, at least one
    // allowed method (draw/saved-image) and a valid placement (tap default, fixed page + X/Y
    // fractions, or last-page). A hidden signature field or a non-attachment field is refused.
    // T9 (ADR-0061): Email Approval is a named Assignment only, needs the Signature Step for
    // Approve, a Reject outcome, and a token lifetime between 1 and 72 hours (default 24).
    private static void ValidateEmailApproval(JsonElement task, string id, string? assignee,
        string? assignmentRole, string? rule, string[] outcomes, List<string> errors)
    {
        if (!BoolValue(task, "emailApproval"))
            return;
        var resolvesPerson = rule is "requester" or "requesters-manager"
            || (rule?.StartsWith("actor-of-step:", StringComparison.Ordinal) ?? false);
        if (!string.IsNullOrWhiteSpace(assignmentRole)
            || (string.IsNullOrWhiteSpace(assignee) && !resolvesPerson))
            errors.Add($"Human Task \"{id}\": email_approval_named_assignee_required — Email Approval needs a named Assignment, not a Task Queue. / مهمة \"{id}\": موافقة البريد تحتاج مُكلَّفاً محدداً بالاسم وليس قائمة انتظار.");
        if (!BoolValue(task, "requireSignature"))
            errors.Add($"Human Task \"{id}\": email_approval_signature_required — Email Approval requires the Signature Step for Approve. / مهمة \"{id}\": موافقة البريد تتطلب خطوة التوقيع للموافقة.");
        if (!outcomes.Contains("Reject", StringComparer.Ordinal))
            errors.Add($"Human Task \"{id}\": email_approval_reject_required — Email Approval needs a Reject outcome. / مهمة \"{id}\": موافقة البريد تحتاج نتيجة رفض.");
        if (InputJson(task, "emailApprovalTokenHours") is not null)
        {
            var hours = NumberValue(task, "emailApprovalTokenHours");
            if (hours is not { } parsed || parsed < 1 || parsed > 72
                || Math.Abs(parsed - Math.Round(parsed)) > 0.0001)
                errors.Add($"Human Task \"{id}\": email_approval_token_lifetime_invalid — token lifetime must be 1 to 72 whole hours. / مهمة \"{id}\": مدة صلاحية الرابط يجب أن تكون بين 1 و 72 ساعة.");
        }
    }

    private static void ValidateSignatureStep(JsonElement task, string id, string formKey,
        string formContent, string[] outcomes, List<string> errors)
    {
        if (!BoolValue(task, "requireSignature"))
            return;
        var field = InputLiteral(task, "signatureField")?.Trim();
        if (string.IsNullOrWhiteSpace(field))
        {
            errors.Add($"Human Task \"{id}\": signature_field_required — a Signature Step needs a Signature field. / مهمة \"{id}\": خطوة التوقيع تحتاج حقلاً للتوقيع.");
            return;
        }
        var formFields = FormioSchema.FieldPaths(formContent);
        var formField = formFields.FirstOrDefault(candidate =>
            string.Equals(candidate.Path, field, StringComparison.Ordinal));
        if (formField is null)
            errors.Add($"Human Task \"{id}\": signature_field_unknown — \"{field}\" is not a field on Form \"{formKey}\". / مهمة \"{id}\": الحقل \"{field}\" غير موجود في النموذج \"{formKey}\".");
        else if (formField.Type != "attachment")
            errors.Add($"Human Task \"{id}\": signature_field_not_attachment — \"{field}\" is not an Attachment field; only a PDF Attachment can be signed. / مهمة \"{id}\": الحقل \"{field}\" ليس حقل مرفق؛ لا يمكن توقيع إلا مرفق PDF.");
        if (IsHiddenField(task, field))
            errors.Add($"Human Task \"{id}\": signature_field_hidden — the Signature field \"{field}\" cannot be hidden on the step. / مهمة \"{id}\": لا يمكن إخفاء حقل التوقيع \"{field}\" في الخطوة.");

        var methods = ArrayValue(task, "signatureMethods");
        if (methods.Length > 0 && methods.Any(method => method is not ("draw" or "saved-image")))
            errors.Add($"Human Task \"{id}\": signature_method_unknown — allowed methods are draw and saved-image. / مهمة \"{id}\": الطرق المسموحة هي draw و saved-image.");

        var placement = InputLiteral(task, "signaturePlacement")?.Trim();
        if (string.IsNullOrWhiteSpace(placement)) placement = "tap";
        if (placement is not ("tap" or "fixed" or "last-page"))
            errors.Add($"Human Task \"{id}\": signature_placement_invalid — placement is tap, fixed or last-page. / مهمة \"{id}\": موضع التوقيع يجب أن يكون tap أو fixed أو last-page.");
        else if (placement == "fixed")
        {
            var page = NumberValue(task, "signaturePage");
            var x = NumberValue(task, "signatureX");
            var y = NumberValue(task, "signatureY");
            if (page is not { } fixedPage || fixedPage < 1 || Math.Abs(fixedPage - Math.Round(fixedPage)) > 0.0001)
                errors.Add($"Human Task \"{id}\": signature_placement_invalid — fixed placement needs a Signature page of 1 or more. / مهمة \"{id}\": الموضع الثابت يحتاج رقم صفحة 1 أو أكثر.");
            if (x is not { } fixedX || fixedX is < 0 or > 1 || y is not { } fixedY || fixedY is < 0 or > 1)
                errors.Add($"Human Task \"{id}\": signature_placement_invalid — fixed placement needs Signature X and Y fractions between 0 and 1. / مهمة \"{id}\": الموضع الثابت يحتاج قيمتي X و Y بين 0 و 1.");
        }
        if (outcomes.Length > 0 && outcomes.All(outcome =>
                outcome.Equals("Reject", StringComparison.OrdinalIgnoreCase)
                || outcome.Equals("Return", StringComparison.OrdinalIgnoreCase)))
            errors.Add($"Human Task \"{id}\": signature_outcome_required — a Signature Step needs an approval outcome that signs. / مهمة \"{id}\": خطوة التوقيع تحتاج نتيجة موافقة تُوقّع.");
    }

    private static bool IsHiddenField(JsonElement task, string field)
    {
        if (InputJson(task, "fieldAccess") is not { } raw)
            return false;
        JsonDocument? parsed = null;
        JsonElement map = raw;
        if (raw.ValueKind == JsonValueKind.String)
        {
            try
            {
                parsed = JsonDocument.Parse(raw.GetString() ?? "");
                map = parsed.RootElement;
            }
            catch (JsonException)
            {
                map = default;
            }
        }
        using (parsed)
        {
            return map.ValueKind == JsonValueKind.Object
                && map.TryGetProperty(field, out var access)
                && access.ValueKind == JsonValueKind.String
                && access.GetString() == "hidden";
        }
    }

    private static double? NumberValue(JsonElement activity, string name) =>
        InputJson(activity, name) switch
        {
            { ValueKind: JsonValueKind.Number } number when number.TryGetDouble(out var value) => value,
            { ValueKind: JsonValueKind.String } text
                when double.TryParse(text.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };

    private static FormModelField ToFormModelField(DataModelField field) =>
        new(field.Name, field.Type, field.Required, field.Min, field.Max, field.MinLength, field.MaxLength,
            field.Format, field.MinRows, field.MaxRows,
            field.Fields?.Select(ToFormModelField).ToArray());

    // #249: a Record Activity names an Entity and fields; every field must belong to the
    // Entity's Data Model Version, which is the changed Draft or the published Version.
    private static async Task<IReadOnlyList<string>> ValidateRecordActivitiesAsync(Guid applicationId,
        string content, IReadOnlyDictionary<string, HashSet<string>> models, IRecords records,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return [];
        }
        using (document)
        {
            var activities = new List<JsonElement>();
            FindRecordActivities(document.RootElement, activities);
            if (activities.Count == 0)
                return [];

            var errors = new List<string>();
            foreach (var activity in activities)
            {
                var update = StringValue(activity, "type")?.EndsWith("UpdateRecordActivity",
                    StringComparison.Ordinal) == true;
                var name = update ? "Update Record" : "Get Record";
                var id = StringValue(activity, "id") ?? "(unnamed)";
                var entity = InputLiteral(activity, "entity");
                if (string.IsNullOrWhiteSpace(entity))
                {
                    errors.Add($"{name} \"{id}\": Entity is required.");
                    continue;
                }
                var fields = models.TryGetValue(entity, out var changed)
                    ? changed
                    : (await records.GetFieldDefinitionsAsync(applicationId, entity, cancellationToken))
                        ?.Select(field => field.Name)
                        .ToHashSet(StringComparer.Ordinal);
                if (fields is null)
                {
                    errors.Add($"{name} \"{id}\": Entity \"{entity}\" is not a Data Model in this Release.");
                    continue;
                }
                var named = update
                    ? InputJson(activity, "data") is { ValueKind: JsonValueKind.Object } data
                        ? data.EnumerateObject().Select(property => property.Name).ToArray()
                        : []
                    : ArrayValue(activity, "fields");
                foreach (var field in named.Where(field => !fields.Contains(field)))
                    errors.Add($"{name} \"{id}\": \"{field}\" is not a field of Entity \"{entity}\".");
            }
            return errors;
        }
    }

    private static void FindRecordActivities(JsonElement node, List<JsonElement> activities)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    && type.GetString() is { } typeName
                    && ((typeName == "GetRecordActivity" || typeName.EndsWith(".GetRecordActivity", StringComparison.Ordinal))
                        || (typeName == "UpdateRecordActivity" || typeName.EndsWith(".UpdateRecordActivity", StringComparison.Ordinal))))
                {
                    activities.Add(node);
                    return;
                }
                foreach (var property in node.EnumerateObject())
                    FindRecordActivities(property.Value, activities);
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    FindRecordActivities(item, activities);
                break;
        }
    }

    private static void FindHumanTaskActivities(JsonElement node, List<JsonElement> activities)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    && type.GetString() is { } typeName
                    && (typeName == "HumanTaskActivity"
                        || typeName.EndsWith(".HumanTaskActivity", StringComparison.Ordinal)))
                {
                    activities.Add(node);
                    return;
                }
                foreach (var property in node.EnumerateObject())
                    FindHumanTaskActivities(property.Value, activities);
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    FindHumanTaskActivities(item, activities);
                break;
        }
    }

    // Flowchart connections serialize as {"source":{"activity":"<id>","port":"Accept"}}.
    private static void CollectConnections(JsonElement node, List<(string ActivityId, string Port)> connections)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object
                    && source.TryGetProperty("activity", out var activity)
                    && activity.ValueKind == JsonValueKind.String
                    && activity.GetString() is { } activityId
                    && source.TryGetProperty("port", out var port) && port.ValueKind == JsonValueKind.String
                    && port.GetString() is { } portName)
                    connections.Add((activityId, portName));
                foreach (var property in node.EnumerateObject())
                    CollectConnections(property.Value, connections);
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    CollectConnections(item, connections);
                break;
        }
    }

    // An Input is either the literal itself or {"expression":{"value": ...}}.
    private static JsonElement? InputJson(JsonElement activity, string name)
    {
        if (!activity.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("expression", out var expression)
            && expression.ValueKind == JsonValueKind.Object
            && expression.TryGetProperty("value", out var literal))
            return literal.Clone();
        return value.Clone();
    }

    private static string? InputLiteral(JsonElement activity, string name) =>
        InputJson(activity, name) is { ValueKind: JsonValueKind.String } literal ? literal.GetString() : null;

    private static string[] ArrayValue(JsonElement activity, string name) =>
        InputJson(activity, name) is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item!)
                .ToArray()
            : [];

    private static string? StringValue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string[] SplitIds(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void FindEvaluateRuleActivities(JsonElement node, List<JsonElement> activities)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && type.GetString() is { } typeName
                    && (typeName == "EvaluateRuleActivity"
                        || typeName.EndsWith(".EvaluateRuleActivity", StringComparison.Ordinal)))
                {
                    activities.Add(node);
                    return;
                }
                foreach (var property in node.EnumerateObject())
                    FindEvaluateRuleActivities(property.Value, activities);
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    FindEvaluateRuleActivities(item, activities);
                break;
        }
    }

    // The Studio stores an Input as {expression:{value:...}}; a hand-written Draft may use
    // the literal itself. A non-literal expression is checked at run time, not here.
    private static string? InputValue(JsonElement activity, string name)
    {
        if (!activity.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString();
        return value.ValueKind == JsonValueKind.Object
               && value.TryGetProperty("expression", out var expression)
               && expression.ValueKind == JsonValueKind.Object
               && expression.TryGetProperty("value", out var literal)
               && literal.ValueKind == JsonValueKind.String
            ? literal.GetString()
            : null;
    }

    private static HashSet<string> RuleFields(string ruleJson)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(ruleJson);
            CollectFields(document.RootElement, fields);
        }
        catch (JsonException)
        {
            // An unparseable Rule is the Rules module's error to report, not this check's.
        }
        return fields;
    }

    private static void CollectFields(JsonElement node, HashSet<string> fields)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if (property.Name == "field" && property.Value.ValueKind == JsonValueKind.String
                        && property.Value.GetString() is { Length: > 0 } field)
                        fields.Add(field.Split('.')[0]);
                    else
                        CollectFields(property.Value, fields);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    CollectFields(item, fields);
                break;
        }
    }

    // Reserved runtime Resources do not come from a Data Model (issue #174). A start
    // permission names the Workflow key as its field (#178), so "Workflow" itself is
    // reserved exactly as Form and HumanTask are; PersonalToken is managed by Admins (#244).
    private static bool IsReservedResource(string entity) =>
        entity is "Form" or "HumanTask" or "Workflow" or "PersonalToken" or "incident"
        || entity.StartsWith("Workflow.", StringComparison.Ordinal);

    private static async Task ValidateRoleReferencesAsync(string content,
        Dictionary<string, HashSet<string>> models,
        Dictionary<string, IReadOnlyList<DataModelField>> fieldDefinitions,
        HashSet<string> endpointKeys, Guid applicationId, IRecords records, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(content);
        if (!document.RootElement.TryGetProperty("permissions", out var permissions)
            || permissions.ValueKind != JsonValueKind.Array)
            return;

        foreach (var permission in permissions.EnumerateArray())
        {
            if (permission.ValueKind != JsonValueKind.Object
                || !permission.TryGetProperty("entity", out var entity)
                || entity.ValueKind != JsonValueKind.String
                || entity.GetString() is not { } entityName
                || IsReservedResource(entityName))
                continue;

            if (permission.TryGetProperty("action", out var action)
                && action.ValueKind == JsonValueKind.String
                && action.GetString() == "invoke"
                && endpointKeys.Contains(entityName)
                && (!permission.TryGetProperty("field", out var endpointField)
                    || endpointField.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(endpointField.GetString())))
                continue;

            if (!fieldDefinitions.TryGetValue(entityName, out var definitions))
            {
                var published = await records.GetFieldDefinitionsAsync(applicationId, entityName,
                    cancellationToken);
                if (published is null)
                    throw new InvalidPermissionException($"entity:{entityName}");
                definitions = published;
                fieldDefinitions[entityName] = definitions;
            }
            models[entityName] = definitions.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);

            if (permission.TryGetProperty("field", out var field)
                && field.ValueKind == JsonValueKind.String
                && field.GetString() is { Length: > 0 } fieldName
                && !HasPermissionField(definitions, fieldName))
                throw new InvalidPermissionException($"field:{entityName}.{fieldName}");
        }
    }

    // A permission field names a top-level field or one sub-field of a Detail List (ADR-0057):
    // "lines" or "lines.amount", the same dotted form Records enforces.
    private static bool HasPermissionField(IReadOnlyList<DataModelField> fields, string name)
    {
        foreach (var field in fields)
        {
            if (field.Name == name)
                return true;
            if (field.Type == "list" && field.Fields is not null && name.StartsWith(field.Name + ".", StringComparison.Ordinal)
                && field.Fields.Any(sub => string.Equals(sub.Name, name[(field.Name.Length + 1)..], StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static bool NonEmptyString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());

    /// <summary>Extracts Step Endpoint specs for every <c>HumanTaskActivity</c> with
    /// <c>Endpoint = true</c> in a Workflow Definition JSON (#90).</summary>
    public static IReadOnlyList<WorkflowStepEndpointSpec> ExtractStepEndpoints(string workflowKey, string? content)
    {
        if (string.IsNullOrWhiteSpace(workflowKey) || string.IsNullOrWhiteSpace(content))
            return [];
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("root", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                root = wrapped;

            var tasks = new List<JsonElement>();
            FindHumanTaskActivities(root, tasks);
            var specs = new List<WorkflowStepEndpointSpec>();
            foreach (var task in tasks)
            {
                if (!BoolValue(task, "endpoint"))
                    continue;
                var activityId = StringValue(task, "id");
                var formKey = InputLiteral(task, "formKey");
                if (string.IsNullOrWhiteSpace(activityId) || string.IsNullOrWhiteSpace(formKey))
                    continue;
                foreach (var outcome in ArrayValue(task, "allowedOutcomes").Distinct(StringComparer.OrdinalIgnoreCase))
                    specs.Add(new WorkflowStepEndpointSpec(workflowKey, activityId, outcome.Trim(), formKey));
            }
            return specs;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool BoolValue(JsonElement activity, string name) =>
        InputJson(activity, name) switch
        {
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.String } value => bool.TryParse(value.GetString(), out var flag) && flag,
            _ => false,
        };

    public static bool HasScheduledStart(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var root = document.RootElement.TryGetProperty("root", out var wrapped)
                && wrapped.ValueKind == JsonValueKind.Object ? wrapped : document.RootElement;
            return (root.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String && IsScheduledType(type.GetString()))
                || (root.TryGetProperty("missingTypeName", out var missing)
                    && missing.ValueKind == JsonValueKind.String && IsScheduledType(missing.GetString()));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsScheduledType(string? type) =>
        type is "Timer" or "Cron" or "Elsa.Timer" or "Elsa.Cron";
}
