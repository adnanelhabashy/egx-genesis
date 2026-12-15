using EgxGenesis.Forms;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EgxGenesis.Modules.Endpoints;

public sealed record RouteEntry(
    Guid ApplicationId, string EndpointKey, HttpMethod Method, string PathTemplate,
    EndpointMode Mode, IReadOnlyDictionary<string, string> Target, bool Async, bool Idempotent = false);

public sealed record RouteMatch(RouteEntry Entry, RouteValueDictionary Values);

public sealed class RouteTable
{
    private static readonly Lazy<IInlineConstraintResolver> FallbackConstraints = new(() =>
        new DefaultInlineConstraintResolver(Options.Create(new RouteOptions()), new ServiceCollection().BuildServiceProvider()));

    private readonly IReadOnlyList<CompiledRoute> routes;

    private RouteTable(Guid applicationId, IReadOnlyList<CompiledRoute> routes)
    {
        ApplicationId = applicationId;
        this.routes = routes;
    }

    public Guid ApplicationId { get; }

    public IReadOnlyList<RouteEntry> Entries => routes.Select(route => route.Entry).ToArray();

    public static RouteTable Build(Guid applicationId, IReadOnlyList<EndpointDefinition> definitions,
        IInlineConstraintResolver? constraints = null)
    {
        var resolver = constraints ?? FallbackConstraints.Value;
        var compiled = new List<CompiledRoute>();
        foreach (var definition in definitions)
        {
            var template = TemplateParser.Parse(definition.PathTemplate);
            var parameterConstraints = template.Parameters
                .Where(part => part.IsParameter)
                .SelectMany(part => part.InlineConstraints.Select(inline => (
                    part.Name!,
                    part.IsOptional,
                    Constraint: resolver.ResolveConstraint(inline.Constraint)
                        ?? throw new EndpointDefinitionException($"Unknown route constraint \"{inline.Constraint}\"."))))
                .ToArray();
            compiled.Add(new CompiledRoute(
                new RouteEntry(applicationId, definition.Key, definition.Method, definition.PathTemplate,
                    definition.Mode, definition.Target, definition.Async, definition.Idempotent),
                new TemplateMatcher(template, new RouteValueDictionary()),
                parameterConstraints));
        }
        return new RouteTable(applicationId, compiled);
    }

    public IEnumerable<HttpMethod> MethodsFor(PathString path)
    {
        foreach (var route in routes)
        {
            var values = new RouteValueDictionary();
            if (route.Matcher.TryMatch(path, values) && ConstraintsPass(route.Constraints, values))
                yield return route.Entry.Method;
        }
    }

    public RouteMatch? Match(HttpMethod method, PathString path)
    {
        foreach (var route in routes)
        {
            var values = new RouteValueDictionary();
            if (route.Matcher.TryMatch(path, values)
                && ConstraintsPass(route.Constraints, values)
                && route.Entry.Method == method)
                return new RouteMatch(route.Entry, values);
        }
        return null;
    }

    public bool MatchesPath(PathString path)
    {
        foreach (var route in routes)
        {
            var values = new RouteValueDictionary();
            if (route.Matcher.TryMatch(path, values) && ConstraintsPass(route.Constraints, values))
                return true;
        }
        return false;
    }

    private static bool ConstraintsPass(
        IReadOnlyList<(string Name, bool Optional, IRouteConstraint Constraint)> constraints,
        RouteValueDictionary values)
    {
        foreach (var (name, optional, constraint) in constraints)
        {
            if (optional && !values.ContainsKey(name))
                continue;
            if (!constraint.Match(null, null, name, values, RouteDirection.IncomingRequest))
                return false;
        }
        return true;
    }

    private sealed record CompiledRoute(RouteEntry Entry, TemplateMatcher Matcher,
        IReadOnlyList<(string Name, bool Optional, IRouteConstraint Constraint)> Constraints);
}
