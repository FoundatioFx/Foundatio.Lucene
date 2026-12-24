using Foundatio.Lucene.Ast;
using Foundatio.Lucene.Extensions;
using Foundatio.Lucene.Visitors;

namespace Foundatio.Lucene;

/// <summary>
/// Validates query, sort, and aggregation expressions without building them. Includes and field aliases on the
/// context are applied first, so the result reflects what would actually be queried.
/// </summary>
public static class QueryValidator
{
    /// <summary>
    /// Validates a query.
    /// </summary>
    /// <param name="query">The query text.</param>
    /// <param name="options">Validation rules, or null for the defaults (or the context's options).</param>
    /// <param name="context">Optional context carrying includes, a field map or resolver, and parser options.</param>
    public static QueryValidationResult ValidateQuery(string query, QueryValidationOptions? options = null, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        context = Prepare(context, options, QueryType.Query);

        var parsed = LuceneQuery.Parse(query, context.ParserOptions);
        AddParseErrors(parsed, context);
        if (context.ValidationResult.IsValid)
            Validate(parsed.Document, context);

        return Finish(context);
    }

    /// <summary>
    /// Validates a query, throwing a <see cref="QueryValidationException"/> when it is invalid.
    /// </summary>
    public static QueryValidationResult ValidateQueryAndThrow(string query, QueryValidationOptions? options = null, IQueryVisitorContext? context = null)
    {
        var result = ValidateQuery(query, options, context);
        result.ThrowIfInvalid();
        return result;
    }

    /// <summary>
    /// Validates a parsed query. The document is not modified.
    /// </summary>
    public static QueryValidationResult Validate(QueryDocument document, QueryValidationOptions? options = null, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        context = Prepare(context, options, QueryType.Query);
        Validate(document.CloneDocument(), context);
        return Finish(context);
    }

    /// <summary>
    /// Validates a sort expression such as <c>-created +name</c>.
    /// </summary>
    public static QueryValidationResult ValidateSort(string sort, QueryValidationOptions? options = null, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(sort);
        context = Prepare(context, options, QueryType.Sort);
        var result = context.ValidationResult;

        var parsed = LuceneQuery.Parse(sort, context.ParserOptions);
        AddParseErrors(parsed, context);
        if (result.IsValid)
        {
            var document = (QueryDocument)IncludeVisitor.Instance.Accept(parsed.Document, context);
            var fields = SortExpression.FromDocument(document, result);
            ResolveSortFields(fields, context);

            if (context.ValidationOptions is { AllowedMaxSortFields: > 0 } sortOptions && fields.Count > sortOptions.AllowedMaxSortFields)
                result.AddError($"Sort has {fields.Count} fields which exceeds the allowed maximum of {sortOptions.AllowedMaxSortFields}.");

            ValidationVisitor.ApplyRestrictions(context);
        }

        return Finish(context);
    }

    /// <summary>
    /// Validates an aggregation expression such as <c>terms:(status min:created)</c>.
    /// </summary>
    public static QueryValidationResult ValidateAggregations(string aggregations, QueryValidationOptions? options = null, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(aggregations);
        context = Prepare(context, options, QueryType.Aggregation);
        var result = context.ValidationResult;

        var parsed = LuceneQuery.Parse(aggregations, context.ParserOptions);
        AddParseErrors(parsed, context);
        if (result.IsValid)
        {
            var document = (QueryDocument)IncludeVisitor.Instance.Accept(parsed.Document, context);
            ResolveAggregations(AggregationExpressionParser.FromDocument(document, result), context);
            ValidationVisitor.ApplyRestrictions(context);
        }

        return Finish(context);
    }

    /// <summary>
    /// Resolves the fields of a sort expression, recording them in the validation result.
    /// </summary>
    internal static void ResolveSortFields(List<SortField> fields, IQueryVisitorContext context)
    {
        foreach (var field in fields)
        {
            if (!IsSpecialField(field))
                field.Field = ResolveField(field.OriginalField, context);
        }
    }

    /// <summary>
    /// Whether the field is a shortcut such as <c>@popular</c> that a visitor has handled, rather than a data field.
    /// </summary>
    internal static bool IsSpecialField(SortField field) => field.OriginalField[0] == '@' && field.GetData<bool>(QueryNodeExtensions.HandledKey);

    /// <inheritdoc cref="IsSpecialField(SortField)"/>
    internal static bool IsSpecialField(AggregationExpression aggregation) =>
        aggregation.OriginalField is "" or "_" || aggregation.OriginalField[0] == '@' && aggregation.GetData<bool>(QueryNodeExtensions.HandledKey);

    /// <summary>
    /// Resolves the fields of aggregations and their sub-aggregations, recording the fields, operations, and nesting
    /// depth they use in the validation result.
    /// </summary>
    internal static void ResolveAggregations(List<AggregationExpression> aggregations, IQueryVisitorContext context)
    {
        foreach (var aggregation in aggregations)
        {
            context.ValidationResult.AddOperation(aggregation.Type, aggregation.OriginalField);
            if (!IsSpecialField(aggregation))
                aggregation.Field = ResolveField(aggregation.OriginalField, context);

            if (aggregation.Type == AggregationTypes.TopHits)
                RecordSourceFields(aggregation, context);

            if (!aggregation.IsGroup)
                continue;

            context.ValidationResult.CurrentNodeDepth++;
            ResolveAggregations(aggregation.Aggregations, context);
            context.ValidationResult.CurrentNodeDepth--;
        }
    }

    /// <summary>
    /// Records the source fields that top hits return, so field rules apply to them.
    /// </summary>
    private static void RecordSourceFields(AggregationExpression topHits, IQueryVisitorContext context)
    {
        foreach (var modifier in topHits.GetModifiers("include"))
        {
            if (IsPattern(modifier.Value))
                context.ValidationResult.ReferencedFields.Add(modifier.Value);
            else if (modifier.Value.Length > 0)
                ResolveField(modifier.Value, context);
        }
    }

    internal static bool IsPattern(string field) => field.AsSpan().IndexOfAny('*', '?') >= 0;

    /// <summary>
    /// Resolves a field of a sort or aggregation expression, recording it in the validation result.
    /// </summary>
    internal static string ResolveField(string field, IQueryVisitorContext context)
    {
        var result = context.ValidationResult;
        if (!FieldResolverQueryVisitor.TryResolveField(field, context, out string resolved))
            result.UnresolvedFields.Add(field);

        result.ReferencedFields.Add(field);
        result.ResolvedFields.Add(resolved);
        return resolved;
    }

    private static void Validate(QueryDocument document, IQueryVisitorContext context)
    {
        var processed = IncludeVisitor.Instance.Accept(document, context);
        processed = FieldResolverQueryVisitor.Instance.Accept(processed, context);
        ValidationVisitor.Instance.Accept(processed, context);
    }

    internal static IQueryVisitorContext Prepare(IQueryVisitorContext? context, QueryValidationOptions? options, QueryType type)
    {
        context ??= new QueryVisitorContext();
        if (options is not null)
            context.ValidationOptions = options;

        context.QueryType = type;
        context.ValidationResult.QueryType = type;
        return context;
    }

    internal static void AddParseErrors(LuceneParseResult parsed, IQueryVisitorContext context)
    {
        foreach (var error in parsed.Errors)
            context.ValidationResult.AddError(error.Message, error.Position, error.Code);
    }

    internal static QueryValidationResult Finish(IQueryVisitorContext context)
    {
        var result = context.ValidationResult;
        if (context.ValidationOptions is { ShouldThrow: true })
            result.ThrowIfInvalid();

        return result;
    }
}

/// <summary>
/// Validation extension methods.
/// </summary>
public static class QueryValidationExtensions
{
    /// <summary>
    /// Validates a parsed query. The document is not modified.
    /// </summary>
    public static QueryValidationResult Validate(this QueryDocument document, QueryValidationOptions? options = null, IQueryVisitorContext? context = null)
    {
        return QueryValidator.Validate(document, options, context);
    }

    /// <summary>
    /// Validates a parse result, including its syntax errors.
    /// </summary>
    public static QueryValidationResult Validate(this LuceneParseResult result, QueryValidationOptions? options = null, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsSuccess)
            return QueryValidator.Validate(result.Document, options, context);

        context = QueryValidator.Prepare(context, options, QueryType.Query);
        QueryValidator.AddParseErrors(result, context);
        return QueryValidator.Finish(context);
    }
}
