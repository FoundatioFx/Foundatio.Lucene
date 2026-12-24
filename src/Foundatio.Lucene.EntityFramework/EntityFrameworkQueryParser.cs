using System.Collections.Concurrent;
using System.Linq.Expressions;
using Foundatio.Lucene.Ast;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Foundatio.Lucene.EntityFramework;

/// <summary>
/// Converts Lucene query strings to Entity Framework Core filter expressions and sort expressions to orderings.
/// </summary>
/// <remarks>
/// <para>Only fields discovered from the EF Core model (after the configured filters) and registered custom fields can
/// be queried; any other field makes the query invalid. Values are converted with the invariant culture and
/// supplied as SQL parameters.</para>
/// <para>A parser is thread-safe and meant to be shared: field metadata is cached per parser, and per-request state
/// lives in a new <see cref="EntityFrameworkQueryVisitorContext"/> created for every call.</para>
/// </remarks>
public class EntityFrameworkQueryParser : QueryParserBase<EntityFrameworkQueryVisitorContext>
{
    private readonly ConcurrentDictionary<Type, EntityFrameworkQueryOptions> _entityOptions = new();
    private readonly EntityFieldResolver _fields;

    /// <summary>
    /// Creates a parser, optionally configuring it.
    /// </summary>
    public EntityFrameworkQueryParser(Action<EntityFrameworkQueryParserConfiguration>? configure = null)
        : this(CreateConfiguration(configure))
    {
    }

    /// <summary>
    /// Creates a parser with the specified configuration.
    /// </summary>
    public EntityFrameworkQueryParser(EntityFrameworkQueryParserConfiguration configuration)
        : base(configuration)
    {
        Configuration = configuration;
        _fields = new EntityFieldResolver(configuration);
    }

    /// <summary>
    /// The parser configuration.
    /// </summary>
    public EntityFrameworkQueryParserConfiguration Configuration { get; }

    /// <summary>
    /// The entity types that have registered options.
    /// </summary>
    public IEnumerable<Type> RegisteredEntityTypes => _entityOptions.Keys;

    private static EntityFrameworkQueryParserConfiguration CreateConfiguration(Action<EntityFrameworkQueryParserConfiguration>? configure)
    {
        var configuration = new EntityFrameworkQueryParserConfiguration();
        configure?.Invoke(configuration);
        return configuration;
    }

    /// <summary>
    /// Registers options used for every query on <typeparamref name="TEntity"/>. Per-request options override them.
    /// </summary>
    public EntityFrameworkQueryParser SetOptions<TEntity>(EntityFrameworkQueryOptions options) where TEntity : class
    {
        return SetOptions(typeof(TEntity), options);
    }

    /// <summary>
    /// Registers options used for every query on <typeparamref name="TEntity"/>, configured with a builder.
    /// </summary>
    public EntityFrameworkQueryParser SetOptions<TEntity>(Action<EntityFrameworkQueryOptionsBuilder> configure) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new EntityFrameworkQueryOptionsBuilder();
        configure(builder);
        return SetOptions<TEntity>(builder.Build());
    }

    /// <summary>
    /// Registers options used for every query on <paramref name="entityType"/>.
    /// </summary>
    public EntityFrameworkQueryParser SetOptions(Type entityType, EntityFrameworkQueryOptions options)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentNullException.ThrowIfNull(options);
        _entityOptions[entityType] = options;
        return this;
    }

    /// <summary>
    /// Gets the options registered for <typeparamref name="TEntity"/>, or null.
    /// </summary>
    public EntityFrameworkQueryOptions? GetOptions<TEntity>() where TEntity : class => GetOptions(typeof(TEntity));

    /// <summary>
    /// Gets the options registered for <paramref name="entityType"/>, or null.
    /// </summary>
    public EntityFrameworkQueryOptions? GetOptions(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        return _entityOptions.TryGetValue(entityType, out var options) ? options : null;
    }

    /// <summary>
    /// Removes the options registered for <typeparamref name="TEntity"/>.
    /// </summary>
    public bool RemoveOptions<TEntity>() where TEntity : class => RemoveOptions(typeof(TEntity));

    /// <summary>
    /// Removes the options registered for <paramref name="entityType"/>.
    /// </summary>
    public bool RemoveOptions(Type entityType)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        return _entityOptions.TryRemove(entityType, out _);
    }

    /// <summary>
    /// Removes all registered options.
    /// </summary>
    public void ClearOptions() => _entityOptions.Clear();

    /// <summary>
    /// Parses and processes a query for <typeparamref name="T"/> without building it: includes are expanded, field
    /// names are resolved (the name as written is kept with <c>GetOriginalField()</c>), and the query is validated
    /// against the validation options. Use it to inspect what a query references after resolution.
    /// </summary>
    /// <exception cref="QueryValidationException">The query has syntax errors or is invalid.</exception>
    /// <exception cref="InvalidOperationException">Asynchronous resolvers are configured; use <see cref="ParseAsync{T}"/>.</exception>
    public QueryDocument Parse<T>(string query, EntityFrameworkQueryOptions? options = null) where T : class
    {
        var context = CreateContext(GetEntityType(typeof(T), options), options);
        return ProcessFilter(ParseQuery(query, context), context);
    }

    /// <summary>
    /// Runs the asynchronous resolution phase, then parses and processes a query for <typeparamref name="T"/> without
    /// building it.
    /// </summary>
    /// <inheritdoc cref="Parse{T}"/>
    public async ValueTask<QueryDocument> ParseAsync<T>(string query, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        var context = CreateContext(GetEntityType(typeof(T), options), options);
        var document = ParseQuery(query, context);
        await ResolveQueryAsync(document, context, cancellationToken).ConfigureAwait(false);
        return ProcessFilter(document, context);
    }

    /// <summary>
    /// Builds a filter expression for <typeparamref name="T"/> from a Lucene query. An empty query matches everything.
    /// </summary>
    /// <exception cref="QueryValidationException">The query has syntax errors or is invalid, for example it uses an unknown field or a value
    /// that cannot be converted to the field's type.</exception>
    public Expression<Func<T, bool>> BuildFilter<T>(string query, EntityFrameworkQueryOptions? options = null) where T : class
    {
        return (Expression<Func<T, bool>>)BuildFilter(GetEntityType(typeof(T), options), query, options);
    }

    /// <summary>
    /// Builds a filter expression for <typeparamref name="T"/> from a parsed document, such as one returned by
    /// <see cref="Parse{T}"/> or changed by a visitor. The document is not modified, so it can be cached and reused.
    /// </summary>
    /// <inheritdoc cref="BuildFilter{T}(string, EntityFrameworkQueryOptions?)"/>
    public Expression<Func<T, bool>> BuildFilter<T>(QueryDocument document, EntityFrameworkQueryOptions? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(document);
        var context = CreateContext(GetEntityType(typeof(T), options), options);
        return (Expression<Func<T, bool>>)Build(ProcessFilter(document, context, clone: true), context);
    }

    /// <summary>
    /// Builds a filter expression (a <c>Func&lt;TEntity, bool&gt;</c> lambda) for <paramref name="entityType"/>.
    /// </summary>
    /// <inheritdoc cref="BuildFilter{T}(string, EntityFrameworkQueryOptions?)"/>
    public LambdaExpression BuildFilter(Type entityType, string query, EntityFrameworkQueryOptions? options = null)
    {
        return BuildFilter(GetEntityType(entityType, options), query, options);
    }

    internal LambdaExpression BuildFilter(IEntityType entityType, string query, EntityFrameworkQueryOptions? options)
    {
        var context = CreateContext(entityType, options);
        var document = ParseQuery(query, context);
        return Build(ProcessFilter(document, context), context);
    }

    /// <summary>
    /// Builds a filter expression, first running the asynchronous resolution phase (include and field resolvers).
    /// </summary>
    /// <inheritdoc cref="BuildFilter{T}(string, EntityFrameworkQueryOptions?)"/>
    public async ValueTask<Expression<Func<T, bool>>> BuildFilterAsync<T>(string query, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        return (Expression<Func<T, bool>>)await BuildFilterAsync(GetEntityType(typeof(T), options), query, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a filter expression from a parsed document, first running the asynchronous resolution phase. The document
    /// is not modified, so it can be cached and reused.
    /// </summary>
    /// <inheritdoc cref="BuildFilter{T}(string, EntityFrameworkQueryOptions?)"/>
    public async ValueTask<Expression<Func<T, bool>>> BuildFilterAsync<T>(QueryDocument document, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(document);
        var context = CreateContext(GetEntityType(typeof(T), options), options);
        await ResolveQueryAsync(document, context, cancellationToken).ConfigureAwait(false);
        return (Expression<Func<T, bool>>)Build(ProcessFilter(document, context, clone: true), context);
    }

    /// <summary>
    /// Builds a filter expression for <paramref name="entityType"/>, first running the asynchronous resolution phase.
    /// </summary>
    /// <inheritdoc cref="BuildFilter{T}(string, EntityFrameworkQueryOptions?)"/>
    public ValueTask<LambdaExpression> BuildFilterAsync(Type entityType, string query, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default)
    {
        return BuildFilterAsync(GetEntityType(entityType, options), query, options, cancellationToken);
    }

    internal async ValueTask<LambdaExpression> BuildFilterAsync(IEntityType entityType, string query, EntityFrameworkQueryOptions? options, CancellationToken cancellationToken)
    {
        var context = CreateContext(entityType, options);
        var document = ParseQuery(query, context);
        await ResolveQueryAsync(document, context, cancellationToken).ConfigureAwait(false);
        return Build(ProcessFilter(document, context), context);
    }

    /// <summary>
    /// Builds a filter expression, returning a failed result instead of throwing when the query is invalid.
    /// </summary>
    public QueryResult<Expression<Func<T, bool>>> TryBuildFilter<T>(string query, EntityFrameworkQueryOptions? options = null) where T : class
    {
        try
        {
            return QueryResult<Expression<Func<T, bool>>>.Success(BuildFilter<T>(query, options));
        }
        catch (QueryException ex)
        {
            return QueryResult<Expression<Func<T, bool>>>.Failure(ex);
        }
    }

    /// <summary>
    /// Builds a filter expression, first running the asynchronous resolution phase, returning a failed result instead
    /// of throwing when the query is invalid.
    /// </summary>
    public async ValueTask<QueryResult<Expression<Func<T, bool>>>> TryBuildFilterAsync<T>(string query, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        try
        {
            return QueryResult<Expression<Func<T, bool>>>.Success(await BuildFilterAsync<T>(query, options, cancellationToken).ConfigureAwait(false));
        }
        catch (QueryException ex)
        {
            return QueryResult<Expression<Func<T, bool>>>.Failure(ex);
        }
    }

    /// <summary>
    /// Validates a query for <typeparamref name="T"/> with the full pipeline, including field and value checks,
    /// without returning the filter.
    /// </summary>
    /// <exception cref="InvalidOperationException">Asynchronous resolvers are configured; use <see cref="ValidateQueryAsync{T}"/>.</exception>
    public QueryValidationResult ValidateQuery<T>(string query, EntityFrameworkQueryOptions? options = null) where T : class
    {
        return ValidateQuery(typeof(T), query, options);
    }

    /// <summary>
    /// Validates a query for <paramref name="entityType"/>.
    /// </summary>
    /// <inheritdoc cref="ValidateQuery{T}(string, EntityFrameworkQueryOptions?)"/>
    public QueryValidationResult ValidateQuery(Type entityType, string query, EntityFrameworkQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        return ValidateQuery(query, CreateContext(GetEntityType(entityType, options), options));
    }

    /// <summary>
    /// Validates a query for <typeparamref name="T"/>, first running the asynchronous resolution phase.
    /// </summary>
    public ValueTask<QueryValidationResult> ValidateQueryAsync<T>(string query, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        return ValidateQueryAsync(typeof(T), query, options, cancellationToken);
    }

    /// <summary>
    /// Validates a query for <paramref name="entityType"/>, first running the asynchronous resolution phase.
    /// </summary>
    public ValueTask<QueryValidationResult> ValidateQueryAsync(Type entityType, string query, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return ValidateQueryAsync(query, CreateContext(GetEntityType(entityType, options), options), cancellationToken);
    }

    /// <summary>
    /// Validates a sort expression for <typeparamref name="T"/>, including that every field exists and can be sorted on.
    /// </summary>
    public QueryValidationResult ValidateSort<T>(string sort, EntityFrameworkQueryOptions? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(sort);
        var context = CreateContext(GetEntityType(typeof(T), options), options);
        try
        {
            CreateSort<T>(ProcessSort(sort, context), context);
        }
        catch (QueryValidationException) when (context.ValidationOptions is not { ShouldThrow: true })
        {
        }

        return context.ValidationResult;
    }

    /// <summary>
    /// Validates a sort expression for <typeparamref name="T"/>, first running the asynchronous resolution phase.
    /// </summary>
    public async ValueTask<QueryValidationResult> ValidateSortAsync<T>(string sort, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(sort);
        var context = CreateContext(GetEntityType(typeof(T), options), options);
        try
        {
            CreateSort<T>(await ProcessSortAsync(sort, context, cancellationToken).ConfigureAwait(false), context);
        }
        catch (QueryValidationException) when (context.ValidationOptions is not { ShouldThrow: true })
        {
        }

        return context.ValidationResult;
    }

    /// <inheritdoc/>
    protected override void ValidateProcessedQuery(QueryDocument document, EntityFrameworkQueryVisitorContext context)
    {
        context.ApplyColumnRestrictions();
        if (context.ValidationResult.IsValid)
            new FilterExpressionBuilder(context).Build(document);
    }

    /// <summary>
    /// Builds a sort for <typeparamref name="T"/> from a sort expression such as <c>-created +name</c> or
    /// <c>created:desc name</c>. Sort fields must be scalar fields reached through reference navigations only. A blank
    /// expression builds a sort without fields, which leaves the order of a query unchanged.
    /// </summary>
    /// <exception cref="QueryValidationException">The sort expression is invalid.</exception>
    public EntityFrameworkSort<T> BuildSort<T>(string sort, EntityFrameworkQueryOptions? options = null) where T : class
    {
        return BuildSort<T>(GetEntityType(typeof(T), options), sort, options);
    }

    internal EntityFrameworkSort<T> BuildSort<T>(IEntityType entityType, string sort, EntityFrameworkQueryOptions? options) where T : class
    {
        var context = CreateContext(entityType, options);
        return CreateSort<T>(ProcessSort(sort, context), context);
    }

    /// <summary>
    /// Builds a sort for <typeparamref name="T"/>, first running the asynchronous resolution phase.
    /// </summary>
    /// <inheritdoc cref="BuildSort{T}(string, EntityFrameworkQueryOptions?)"/>
    public ValueTask<EntityFrameworkSort<T>> BuildSortAsync<T>(string sort, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        return BuildSortAsync<T>(GetEntityType(typeof(T), options), sort, options, cancellationToken);
    }

    internal async ValueTask<EntityFrameworkSort<T>> BuildSortAsync<T>(IEntityType entityType, string sort, EntityFrameworkQueryOptions? options, CancellationToken cancellationToken) where T : class
    {
        var context = CreateContext(entityType, options);
        var fields = await ProcessSortAsync(sort, context, cancellationToken).ConfigureAwait(false);
        return CreateSort<T>(fields, context);
    }

    /// <summary>
    /// Builds a sort, returning a failed result instead of throwing when the sort expression is invalid.
    /// </summary>
    public QueryResult<EntityFrameworkSort<T>> TryBuildSort<T>(string sort, EntityFrameworkQueryOptions? options = null) where T : class
    {
        try
        {
            return QueryResult<EntityFrameworkSort<T>>.Success(BuildSort<T>(sort, options));
        }
        catch (QueryException ex)
        {
            return QueryResult<EntityFrameworkSort<T>>.Failure(ex);
        }
    }

    /// <summary>
    /// Builds a sort, first running the asynchronous resolution phase, returning a failed result instead of throwing
    /// when the sort expression is invalid.
    /// </summary>
    public async ValueTask<QueryResult<EntityFrameworkSort<T>>> TryBuildSortAsync<T>(string sort, EntityFrameworkQueryOptions? options = null, CancellationToken cancellationToken = default) where T : class
    {
        try
        {
            return QueryResult<EntityFrameworkSort<T>>.Success(await BuildSortAsync<T>(sort, options, cancellationToken).ConfigureAwait(false));
        }
        catch (QueryException ex)
        {
            return QueryResult<EntityFrameworkSort<T>>.Failure(ex);
        }
    }

    /// <summary>
    /// Looks up a queryable field of <typeparamref name="T"/> by name (case-insensitive), or returns null when the
    /// field does not exist or is excluded by the configured filters.
    /// </summary>
    public EntityFieldInfo? GetField<T>(string field, EntityFrameworkQueryOptions? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(field);
        var context = CreateContext(GetEntityType(typeof(T), options), options);
        return context.TryGetField(field, out var info) ? info : null;
    }

    private QueryDocument ProcessFilter(QueryDocument document, EntityFrameworkQueryVisitorContext context, bool clone = false)
    {
        document = ProcessQuery(document, context, clone);
        context.ApplyColumnRestrictions();
        context.ValidationResult.ThrowIfInvalid();
        return document;
    }

    private static LambdaExpression Build(QueryDocument document, EntityFrameworkQueryVisitorContext context)
    {
        var filter = new FilterExpressionBuilder(context).Build(document);
        context.ValidationResult.ThrowIfInvalid();
        return filter;
    }

    private static EntityFrameworkSort<T> CreateSort<T>(List<SortField> fields, EntityFrameworkQueryVisitorContext context) where T : class
    {
        var result = context.ValidationResult;
        context.ApplyColumnRestrictions();
        var keys = new SortKey[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (field.Value is not null)
            {
                result.AddError($"Sort values are not supported by the Entity Framework provider ({field.OriginalField}:{field.Value}); use :asc or :desc.", field.Position, QueryErrorCode.UnsupportedQueryType);
                continue;
            }

            if (!context.TryGetField(field.Field, out var info))
            {
                result.UnresolvedFields.Add(field.OriginalField);
                result.AddError($"Field ({field.OriginalField}) is not a queryable field of {context.EntityType.ClrType.Name}.", field.Position, QueryErrorCode.UnresolvedField);
                continue;
            }

            if (GetSortKey(info, context.EntityType.ClrType) is { } key)
            {
                keys[i] = key;
                field.Field = info.FullName;
            }
            else
                result.AddError($"Field ({field.OriginalField}) cannot be sorted on: sort fields must be scalar fields that are not reached through a collection.", field.Position, QueryErrorCode.UnsupportedQueryType);
        }

        result.ThrowIfInvalid();
        return new EntityFrameworkSort<T>(fields, keys);
    }

    private static SortKey? GetSortKey(EntityFieldInfo field, Type rootType)
    {
        if (field.SortKey is { } cached)
            return cached;

        if (field.Kind != EntityFieldKind.Property || field.IsCollection)
            return null;

        var chain = new List<EntityFieldInfo>();
        for (var current = field; current is not null; current = current.Parent)
        {
            if (current != field && current.IsCollection)
                return null;
            chain.Add(current);
        }

        var parameter = Expression.Parameter(rootType, "e");
        Expression body = parameter;
        for (int i = chain.Count - 1; i >= 0; i--)
            body = ExpressionHelpers.Access(body, chain[i]);

        var key = new SortKey(Expression.Lambda(body, parameter));
        field.SortKey = key;
        return key;
    }

    internal IEntityType GetEntityType(Type clrType, EntityFrameworkQueryOptions? options)
    {
        ArgumentNullException.ThrowIfNull(clrType);
        var model = options?.Model ?? GetOptions(clrType)?.Model ?? Configuration.Model
            ?? throw new InvalidOperationException($"No EF Core model is available to discover the fields of {clrType.Name}. Use the DbSet or IQueryable extension methods, set EntityFrameworkQueryOptions.Model, or call UseModel on the parser configuration.");

        return model.FindEntityType(clrType)
            ?? throw new InvalidOperationException($"{clrType.Name} is not an entity type of the EF Core model.");
    }

    internal EntityFrameworkQueryVisitorContext CreateContext(IEntityType entityType, EntityFrameworkQueryOptions? options)
    {
        var registered = GetOptions(entityType.ClrType);
        var context = new EntityFrameworkQueryVisitorContext(Configuration, _fields, entityType) { Options = options };
        ApplyOptions(context, registered, options);
        context.DefaultSearchOperator = options?.DefaultSearchOperator ?? registered?.DefaultSearchOperator ?? Configuration.DefaultSearchOperator;
        context.DefaultTimeZone = options?.DefaultTimeZone ?? registered?.DefaultTimeZone ?? Configuration.DefaultTimeZone;
        context.CustomFieldExpressionBuilder = options?.CustomFieldExpressionBuilder ?? registered?.CustomFieldExpressionBuilder ?? Configuration.CustomFieldExpressionBuilder;
        context.AdditionalFields = Combine(registered?.AdditionalFields, options?.AdditionalFields);
        return context;
    }

    private static IReadOnlyList<EntityFieldInfo> Combine(IReadOnlyList<EntityFieldInfo>? registered, IReadOnlyList<EntityFieldInfo>? request)
    {
        if (registered is not { Count: > 0 })
            return request ?? [];
        if (request is not { Count: > 0 })
            return registered;

        return [.. registered, .. request];
    }
}
