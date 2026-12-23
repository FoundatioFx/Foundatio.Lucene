using Foundatio.Lucene.Ast;
using Foundatio.Lucene.Extensions;
using Foundatio.Lucene.Visitors;

namespace Foundatio.Lucene;

/// <summary>
/// The processing engine shared by the query parsers.
/// </summary>
/// <remarks>
/// A query is processed in three phases:
/// <list type="number">
/// <item><b>Parse</b> (synchronous): the text becomes a <see cref="QueryDocument"/>.</item>
/// <item><b>Resolve</b> (asynchronous, optional): lookups that need I/O, such as include text, field names, or
/// provider data like index mappings, are fetched and stored on the context. Only the <c>Async</c> methods run it.</item>
/// <item><b>Process and build</b> (synchronous): the visitor pipeline expands includes, resolves fields, and
/// validates, and the provider builds its output from the processed tree.</item>
/// </list>
/// </remarks>
/// <typeparam name="TContext">The provider's visitor context type.</typeparam>
public abstract class QueryParserBase<TContext> where TContext : QueryVisitorContext
{
    private const string ResolvedFieldsKey = "@ResolvedFields";

    /// <summary>
    /// Creates the engine for the specified configuration.
    /// </summary>
    protected QueryParserBase(QueryParserConfiguration configuration)
    {
        BaseConfiguration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    /// <summary>
    /// The shared configuration.
    /// </summary>
    protected QueryParserConfiguration BaseConfiguration { get; }

    /// <summary>
    /// Applies the configuration, then the registered (per-scope) options, then the per-request options to a context.
    /// Later sources win.
    /// </summary>
    protected void ApplyOptions(TContext context, QueryOptionsBase? registered, QueryOptionsBase? options)
    {
        var config = BaseConfiguration;
        var defaultOperator = options?.DefaultOperator ?? registered?.DefaultOperator;
        context.ParserOptions = defaultOperator is { } op && op != config.ParserOptions.DefaultOperator
            ? config.ParserOptions with { DefaultOperator = op }
            : config.ParserOptions;
        context.DefaultFields = options?.DefaultFields ?? registered?.DefaultFields ?? config.DefaultFields;
        context.FieldMap = options?.FieldMap ?? registered?.FieldMap ?? config.FieldMap;
        context.FieldResolver = options?.FieldResolver ?? registered?.FieldResolver ?? config.FieldResolver;
        context.AsyncFieldResolver = options?.AsyncFieldResolver ?? registered?.AsyncFieldResolver ?? config.AsyncFieldResolver;
        context.Includes = options?.Includes ?? registered?.Includes ?? config.Includes;
        context.IncludeResolver = options?.IncludeResolver ?? registered?.IncludeResolver ?? config.IncludeResolver;
        context.ShouldSkipInclude = config.ShouldSkipInclude;
        context.ValidationOptions = options?.ValidationOptions ?? registered?.ValidationOptions ?? config.ValidationOptions;
        context.TimeProvider = config.TimeProvider;
    }

    /// <summary>
    /// Parses query text. Syntax errors are added to the context's validation result (with their positions and
    /// parse error codes (100-199)) and thrown as a <see cref="QueryValidationException"/>, like
    /// every other problem with the query, so callers handle all invalid input with one exception type.
    /// </summary>
    protected static QueryDocument ParseQuery(string query, TContext context)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parsed = LuceneQuery.Parse(query, context.ParserOptions);
        if (parsed.IsSuccess)
            return parsed.Document;

        var result = BeginExpression(context, QueryType.Query);
        foreach (var error in parsed.Errors)
            result.AddError(error.Message, error.Position, error.Code);

        result.ThrowIfInvalid();
        return parsed.Document;
    }

    /// <summary>
    /// Runs the query visitor pipeline on a document and throws a <see cref="QueryValidationException"/> when the
    /// query is invalid. The caller's document is never modified: it is cloned when <paramref name="clone"/> is true,
    /// which callers pass for documents they did not parse themselves.
    /// </summary>
    protected QueryDocument ProcessQuery(QueryDocument document, TContext context, bool clone)
    {
        ArgumentNullException.ThrowIfNull(document);
        BeginExpression(context, QueryType.Query);
        EnsureResolved(context);

        if (clone)
            document = document.CloneDocument();

        var processed = BaseConfiguration.QueryVisitor.Accept(document, context) as QueryDocument
            ?? throw new InvalidOperationException("A query visitor replaced the query document with a different node type.");

        context.ValidationResult.ThrowIfInvalid();
        return processed;
    }

    /// <summary>
    /// Validates query text using the full pipeline (includes and field resolution included) without building it.
    /// </summary>
    protected QueryValidationResult ValidateQuery(string query, TContext context)
    {
        ArgumentNullException.ThrowIfNull(query);
        BeginExpression(context, QueryType.Query);
        EnsureResolved(context);

        var parsed = LuceneQuery.Parse(query, context.ParserOptions);
        foreach (var error in parsed.Errors)
            context.ValidationResult.AddError(error.Message, error.Position, error.Code);

        if (context.ValidationResult.IsValid)
            BaseConfiguration.QueryVisitor.Accept(parsed.Document, context);

        return FinishValidation(context);
    }

    /// <summary>
    /// Asynchronously validates query text, running the resolution phase first.
    /// </summary>
    protected async ValueTask<QueryValidationResult> ValidateQueryAsync(string query, TContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parsed = LuceneQuery.Parse(query, context.ParserOptions);
        if (parsed.IsSuccess)
        {
            try
            {
                await ResolveQueryAsync(parsed.Document, context, cancellationToken).ConfigureAwait(false);
            }
            catch (QueryValidationException)
            {
                return FinishValidation(context);
            }
        }

        context.IsResolved = true;
        return ValidateQuery(query, context);
    }

    private static QueryValidationResult FinishValidation(TContext context)
    {
        var result = context.ValidationResult;
        if ((context.ValidationOptions?.ShouldThrow ?? false) && !result.IsValid)
            result.ThrowIfInvalid();

        return result;
    }

    /// <summary>
    /// Parses and processes a sort expression, returning the fields to sort by. Throws when the expression is invalid.
    /// </summary>
    protected List<SortField> ProcessSort(string sort, TContext context)
    {
        ArgumentNullException.ThrowIfNull(sort);
        var result = BeginExpression(context, QueryType.Sort);
        EnsureResolved(context);

        var document = ParseExpression(sort, context);
        var fields = SortExpression.FromDocument(document, result);
        QueryValidator.ResolveSortFields(fields, context);
        ValidationVisitor.ApplyRestrictions(context);
        var options = context.ValidationOptions;
        if (options is { AllowedMaxSortFields: > 0 } && fields.Count > options.AllowedMaxSortFields)
            result.AddError($"Sort has {fields.Count} fields which exceeds the allowed maximum of {options.AllowedMaxSortFields}.");

        result.ThrowIfInvalid();
        return fields;
    }

    /// <summary>
    /// Asynchronously parses and processes a sort expression, running the resolution phase first.
    /// </summary>
    protected async ValueTask<List<SortField>> ProcessSortAsync(string sort, TContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sort);
        BeginExpression(context, QueryType.Sort);
        var parsed = LuceneQuery.Parse(sort, context.ParserOptions);
        if (parsed.IsSuccess)
        {
            var document = await ExpandAsync(parsed.Document, QueryType.Sort, context, cancellationToken).ConfigureAwait(false);
            var fields = SortExpression.FromDocument(document, new QueryValidationResult())
                .Where(f => !QueryValidator.IsSpecialField(f))
                .Select(f => f.OriginalField)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            CheckLookups(QueryType.Sort, fields, fields, context);
            await ResolveFieldsAsync(fields, context, cancellationToken).ConfigureAwait(false);
            await OnResolveAsync(QueryType.Sort, document, ResolveFields(fields, context), context, cancellationToken).ConfigureAwait(false);
        }

        context.IsResolved = true;
        return ProcessSort(sort, context);
    }

    /// <summary>
    /// Parses and processes an aggregation expression. Throws when the expression is invalid.
    /// </summary>
    protected List<AggregationExpression> ProcessAggregations(string aggregations, TContext context)
    {
        ArgumentNullException.ThrowIfNull(aggregations);
        var result = BeginExpression(context, QueryType.Aggregation);
        EnsureResolved(context);

        var document = ParseExpression(aggregations, context);
        var expressions = AggregationExpressionParser.FromDocument(document, result);
        QueryValidator.ResolveAggregations(expressions, context);
        ValidationVisitor.ApplyRestrictions(context);

        result.ThrowIfInvalid();
        return expressions;
    }

    /// <summary>
    /// Asynchronously parses and processes an aggregation expression, running the resolution phase first.
    /// </summary>
    protected async ValueTask<List<AggregationExpression>> ProcessAggregationsAsync(string aggregations, TContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregations);
        BeginExpression(context, QueryType.Aggregation);
        var parsed = LuceneQuery.Parse(aggregations, context.ParserOptions);
        if (parsed.IsSuccess)
        {
            var document = await ExpandAsync(parsed.Document, QueryType.Aggregation, context, cancellationToken).ConfigureAwait(false);
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sourceFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool returnsSource = CollectAggregationFields(AggregationExpressionParser.FromDocument(document, new QueryValidationResult()), fields, sourceFields);

            CheckLookups(QueryType.Aggregation, fields, fields.Union(sourceFields, StringComparer.OrdinalIgnoreCase).ToList(), context);
            if (returnsSource && context.ValidationOptions is { } options)
                sourceFields.UnionWith(options.AllowedFields.Concat(options.RestrictedFields).Where(f => !QueryValidator.IsPattern(f)));

            await ResolveFieldsAsync(fields.Concat(sourceFields), context, cancellationToken).ConfigureAwait(false);
            await OnResolveAsync(QueryType.Aggregation, document, ResolveFields(fields, context), context, cancellationToken).ConfigureAwait(false);
        }

        context.IsResolved = true;
        return ProcessAggregations(aggregations, context);
    }

    private static QueryValidationResult BeginExpression(TContext context, QueryType type)
    {
        context.QueryType = type;
        var result = context.ValidationResult;
        result.QueryType = type;
        return result;
    }

    private QueryDocument ParseExpression(string text, TContext context)
    {
        var result = context.ValidationResult;
        var parsed = LuceneQuery.Parse(text, context.ParserOptions);
        foreach (var error in parsed.Errors)
            result.AddError(error.Message, error.Position, error.Code);

        result.ThrowIfInvalid();
        return GetVisitor(context.QueryType).Accept(parsed.Document, context) as QueryDocument
            ?? throw new InvalidOperationException("A visitor replaced the expression document with a different node type.");
    }

    private ChainedQueryVisitor GetVisitor(QueryType type) => type switch
    {
        QueryType.Sort => BaseConfiguration.SortVisitor,
        QueryType.Aggregation => BaseConfiguration.AggregationVisitor,
        _ => BaseConfiguration.QueryVisitor
    };

    /// <summary>
    /// Collects the fields aggregations use and the source fields they name. Returns whether any returns source, which
    /// the provider filters by the field rules, so it needs the storage names of their fields too.
    /// </summary>
    private static bool CollectAggregationFields(List<AggregationExpression> aggregations, HashSet<string> fields, HashSet<string> sourceFields)
    {
        bool returnsSource = false;
        foreach (var aggregation in aggregations)
        {
            if (!QueryValidator.IsSpecialField(aggregation))
                fields.Add(aggregation.OriginalField);

            if (aggregation.Type == AggregationTypes.TopHits)
            {
                returnsSource = true;
                var names = aggregation.GetModifiers("include").Concat(aggregation.GetModifiers("exclude")).Select(m => m.Value);
                sourceFields.UnionWith(names.Where(f => f.Length > 0 && !QueryValidator.IsPattern(f)));
            }

            returnsSource |= CollectAggregationFields(aggregation.Aggregations, fields, sourceFields);
        }

        return returnsSource;
    }

    private static Dictionary<string, string> ResolveFields(IEnumerable<string> fields, TContext context)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string field in fields)
        {
            string? name;
            try
            {
                name = context.FieldResolver?.Invoke(field, context);
            }
            catch (Exception)
            {
                // Resolver failures are reported when the pipeline resolves the field.
                name = null;
            }

            resolved[field] = name ?? context.FieldMap?.ResolveField(field) ?? field;
        }

        return resolved;
    }

    /// <summary>
    /// Runs the asynchronous resolution phase for a query: fetches includes, runs the visitors registered before
    /// field resolution on a copy of the query to find the fields it will use, resolves those fields with the async
    /// field resolver, then calls <see cref="OnResolveAsync"/> with the resolved field names.
    /// </summary>
    /// <exception cref="QueryValidationException">The query uses fields that the validation options don't permit, or
    /// needs more than <see cref="QueryValidationOptions.MaxResolverLookups"/> lookups. No resolver is called for them.</exception>
    protected async ValueTask ResolveQueryAsync(QueryDocument document, TContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        BeginExpression(context, QueryType.Query);

        document = await ExpandAsync(document, QueryType.Query, context, cancellationToken).ConfigureAwait(false);
        var fields = document.GetReferencedFields();
        var writtenFields = GetWrittenFields(document);
        if (context.DefaultFields is { Length: > 0 } defaultFields && UsesDefaultFields(document))
        {
            fields.UnionWith(defaultFields);
            writtenFields.UnionWith(defaultFields.Where(f => !string.IsNullOrEmpty(f)));
        }

        CheckLookups(QueryType.Query, writtenFields, fields, context);
        await ResolveFieldsAsync(fields, context, cancellationToken).ConfigureAwait(false);
        await OnResolveAsync(QueryType.Query, document, ResolveFields(fields, context), context, cancellationToken).ConfigureAwait(false);
        context.IsResolved = true;
    }

    /// <summary>
    /// Provider hook for asynchronous lookups (for example loading index mappings) that run after includes are
    /// fetched and field names are resolved. <see cref="IQueryVisitorContext.Includes"/> holds the fetched includes.
    /// </summary>
    /// <param name="type">The kind of expression being resolved.</param>
    /// <param name="document">The expression after includes are expanded and the visitors registered before field resolution have run. Do not modify it.</param>
    /// <param name="fields">The fields the expression references, including used default fields, as written, mapped to their resolved names.</param>
    /// <param name="context">The context to store resolved data on.</param>
    /// <param name="cancellationToken">A token to cancel the lookups.</param>
    protected virtual ValueTask OnResolveAsync(QueryType type, QueryDocument document, IReadOnlyDictionary<string, string> fields, TContext context, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Whether the synchronous build methods can be used with this context. Providers override this to require the
    /// resolution phase when they have asynchronous dependencies of their own; <see cref="IQueryVisitorContext.QueryType"/>
    /// is set to the kind of expression being built.
    /// </summary>
    protected virtual bool RequiresResolution(TContext context)
    {
        return context.IncludeResolver is not null || context.AsyncFieldResolver is not null;
    }

    private void EnsureResolved(TContext context)
    {
        if (!context.IsResolved && RequiresResolution(context))
            throw new InvalidOperationException("The parser is configured with asynchronous resolvers. Use the Async build methods so they can run before the query is built.");
    }

    /// <summary>
    /// Fetches includes and runs the visitors registered before field resolution on a copy of the document, to find
    /// out what the expression looks like when its fields are resolved. The pipeline runs these visitors again when
    /// the expression is built, so their validation errors and context data from this run are discarded.
    /// </summary>
    private async ValueTask<QueryDocument> ExpandAsync(QueryDocument document, QueryType type, TContext context, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool hasIncludes = await ResolveIncludesAsync(document, type, context, seen, cancellationToken).ConfigureAwait(false);

        var visitors = GetVisitor(type).Visitors.TakeWhile(v => v is not (FieldResolverQueryVisitor or ValidationVisitor)).ToList();
        if (!hasIncludes && visitors.TrueForAll(v => ReferenceEquals(v, IncludeVisitor.Instance)))
            return document;

        QueryNode expanded = document.CloneDocument();
        var state = context.CreateTrialState();
        for (int i = 0; i < visitors.Count; i++)
        {
            // Visitors that run before includes are expanded can add references.
            if (i > 0 && visitors[i] is IncludeVisitor)
                await ResolveIncludesAsync(expanded, type, context, seen, cancellationToken).ConfigureAwait(false);

            var previous = context.SwapState(state);
            try
            {
                expanded = visitors[i].Accept(expanded, context);
            }
            catch (Exception)
            {
                // Reported when the pipeline runs the visitor. It may need data that isn't resolved yet.
            }
            finally
            {
                state = context.SwapState(previous);
            }
        }

        return expanded as QueryDocument ?? document;
    }

    /// <summary>
    /// Fetches the includes a document references, and the includes those reference. Returns whether there are any.
    /// </summary>
    private static async ValueTask<bool> ResolveIncludesAsync(QueryNode document, QueryType type, TContext context, HashSet<string> seen, CancellationToken cancellationToken)
    {
        var resolver = context.IncludeResolver;
        if (resolver is null && context.Includes is null)
            return false;

        var pending = new List<string>();
        CollectIncludeNames(document, type, context, pending);
        if (pending.Count == 0)
            return false;

        var options = context.ValidationOptions ?? QueryValidationOptions.Default;
        var includes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, text) in context.Includes ?? includes)
            includes[name] = text;

        int fetched = 0;
        for (int depth = 0; depth < options.MaxIncludeDepth && pending.Count > 0; depth++)
        {
            var level = pending.Where(seen.Add).ToList();
            pending = [];

            var missing = resolver is null ? [] : level.Where(name => !IncludeVisitor.TryFindInclude(includes, name, out _, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            fetched += missing.Count;
            if (fetched > options.MaxIncludeExpansions)
                break;

            if (resolver is not null && missing.Count > 0)
            {
                var results = await Task.WhenAll(missing.Select(name => ResolveIncludeAsync(resolver, name, context, cancellationToken))).ConfigureAwait(false);
                foreach (var (name, text, error) in results)
                {
                    if (error is not null)
                        context.ValidationResult.ValidationErrors.Add(new QueryValidationError($"Include ({name}) could not be resolved because the include resolver failed.", Code: QueryErrorCode.UnresolvedInclude) { Exception = error });
                    else if (text is not null)
                        includes[name] = text;
                }
            }

            foreach (string name in level)
            {
                if (!IncludeVisitor.TryFindInclude(includes, name, out _, out string? text) || string.IsNullOrWhiteSpace(text))
                    continue;

                // Stored under the name as written too, so later lookups match it exactly.
                includes[name] = text;
                var parsed = LuceneQuery.Parse(text, context.ParserOptions);
                if (!parsed.IsSuccess)
                    continue;

                CollectIncludeNames(parsed.Document, type, context, pending);
            }
        }

        context.Includes = includes;
        return true;
    }

    private static async Task<(string Name, string? Text, Exception? Error)> ResolveIncludeAsync(IncludeResolver resolver, string name, TContext context, CancellationToken cancellationToken)
    {
        try
        {
            return (name, await resolver(name, context, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (name, null, ex);
        }
    }

    private static void CollectIncludeNames(QueryNode root, QueryType type, TContext context, List<string> names)
    {
        var stack = new Stack<QueryNode>();
        stack.Push(root);
        while (stack.TryPop(out var node))
        {
            switch (node)
            {
                case FieldQueryNode field when IncludeVisitor.IsInclude(field):
                    if (context.ShouldSkipInclude?.Invoke(field, context) != true && IncludeVisitor.GetIncludeName(field) is { Length: > 0 } name)
                        names.Add(name);
                    break;
                case FieldQueryNode { Query: { } query } when type != QueryType.Aggregation:
                    stack.Push(query);
                    break;
                case QueryDocument { Query: { } query }:
                    stack.Push(query);
                    break;
                case GroupNode { Query: { } query }:
                    stack.Push(query);
                    break;
                case NotNode { Query: { } query }:
                    stack.Push(query);
                    break;
                case BooleanQueryNode boolean:
                    for (int i = boolean.Clauses.Count - 1; i >= 0; i--)
                    {
                        if (boolean.Clauses[i].Query is { } clauseQuery)
                            stack.Push(clauseQuery);
                    }
                    break;
            }
        }
    }

    private static bool UsesDefaultFields(QueryNode? node) => node switch
    {
        QueryDocument document => UsesDefaultFields(document.Query),
        GroupNode group => UsesDefaultFields(group.Query),
        NotNode not => UsesDefaultFields(not.Query),
        BooleanQueryNode boolean => boolean.Clauses.Any(c => UsesDefaultFields(c.Query)),
        TermNode or PhraseNode or RegexNode or RangeNode => true,
        _ => false
    };

    /// <summary>
    /// Rejects an expression before anything is looked up for it when the field rules don't permit a field as written,
    /// or it has too many fields. The pipeline applies the rules again, to resolved names too.
    /// </summary>
    private void CheckLookups(QueryType type, ICollection<string> writtenFields, ICollection<string> lookups, TContext context)
    {
        if (!RequiresResolution(context))
            return;

        if (context.ValidationOptions is { } options && ValidatesResolvedFields(type))
        {
            var written = new QueryValidationResult { QueryType = type };
            written.ReferencedFields.UnionWith(writtenFields);
            ValidationVisitor.ApplyFieldRules(options, written);
            if (!written.IsValid)
            {
                context.ValidationResult.ReferencedFields.UnionWith(writtenFields);
                context.ValidationResult.ValidationErrors.AddRange(written.ValidationErrors);
                context.ValidationResult.ThrowIfInvalid();
            }
        }

        if (context.AsyncFieldResolver is not null)
            EnsureLookupsAllowed(lookups.Count, "field", context);
    }

    /// <summary>
    /// The field names as the user wrote them, which visitors that rename fields themselves record on the node.
    /// </summary>
    private static HashSet<string> GetWrittenFields(QueryDocument document)
    {
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        document.Walk(node =>
        {
            if (node is IFieldNode { Field: { Length: > 0 } field } && !QueryNodeExtensions.IsSpecialField(node, field))
                fields.Add(node.GetData<string>(QueryNodeExtensions.OriginalFieldKey) ?? field);
        });

        return fields;
    }

    /// <summary>
    /// Whether the fields are validated as soon as they are resolved, so no visitor can remove one before that.
    /// </summary>
    private bool ValidatesResolvedFields(QueryType type)
    {
        return type != QueryType.Query || BaseConfiguration.QueryVisitor.Visitors
            .SkipWhile(v => v is not (FieldResolverQueryVisitor or ValidationVisitor))
            .FirstOrDefault(v => v is not FieldResolverQueryVisitor)?.GetType() == typeof(ValidationVisitor);
    }

    /// <summary>
    /// Throws a <see cref="QueryValidationException"/> when an expression needs more lookups from one asynchronous
    /// resolver than <see cref="QueryValidationOptions.MaxResolverLookups"/> allows. Providers call this before they
    /// start lookups whose number depends on the expression.
    /// </summary>
    /// <param name="count">The number of lookups needed.</param>
    /// <param name="kind">What is looked up, for the error message (for example <c>field</c>).</param>
    /// <param name="context">The context of the expression.</param>
    protected static void EnsureLookupsAllowed(int count, string kind, TContext context)
    {
        int max = (context.ValidationOptions ?? QueryValidationOptions.Default).MaxResolverLookups;
        if (count <= max)
            return;

        var result = context.ValidationResult;
        result.AddError($"{result.QueryType} needs {count} {kind} lookups, which exceeds the allowed maximum of {max}.");
        result.ThrowIfInvalid();
    }

    private static async ValueTask ResolveFieldsAsync(IEnumerable<string> fields, TContext context, CancellationToken cancellationToken)
    {
        var resolver = context.AsyncFieldResolver;
        if (resolver is null)
            return;

        var names = fields.Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var results = await Task.WhenAll(names.Select(async name =>
        {
            try
            {
                return (Name: name, Resolved: await resolver(name, context, cancellationToken).ConfigureAwait(false), Error: (Exception?)null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return (Name: name, Resolved: (string?)null, Error: ex);
            }
        })).ConfigureAwait(false);

        // A reused context keeps one resolver, so the resolvers wrapped around it (such as mapping lookups) still apply.
        var resolved = context.GetValue<Dictionary<string, string?>>(ResolvedFieldsKey);
        if (resolved is null)
        {
            resolved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            context.SetValue(ResolvedFieldsKey, resolved);
            var previous = context.FieldResolver;
            context.FieldResolver = (field, ctx) => resolved.TryGetValue(field, out string? value) && value is not null
                ? value
                : previous?.Invoke(field, ctx);
        }

        foreach (var (name, value, error) in results)
        {
            if (error is not null)
                context.ValidationResult.ValidationErrors.Add(new QueryValidationError($"Field ({name}) could not be resolved because the field resolver failed.", Code: QueryErrorCode.UnresolvedField) { Exception = error });

            resolved[name] = value;
        }
    }
}
