using Foundatio.Lucene.Ast;
using Foundatio.Lucene.Extensions;

namespace Foundatio.Lucene.Visitors;

/// <summary>
/// Collects the fields, operations, and nesting depth a query uses into
/// <see cref="IQueryVisitorContext.ValidationResult"/>. When it visits a <see cref="QueryDocument"/> it then applies
/// the context's <see cref="QueryValidationOptions"/> (see <see cref="ApplyRestrictions"/>).
/// </summary>
public class ValidationVisitor : QueryVisitor
{
    private const string FieldStackKey = "@ValidationFieldStack";
    private const string HandledDepthKey = "@ValidationHandledDepth";

    // Compared by reference, so a field written as "@" is still recorded.
    private static readonly string SpecialField = new('@', 1);

    /// <summary>
    /// A shared instance. The visitor is stateless.
    /// </summary>
    public static ValidationVisitor Instance { get; } = new();

    /// <inheritdoc/>
    public override QueryNode Accept(QueryNode node, IQueryVisitorContext context)
    {
        var result = node.IsHandled() ? AcceptHandled(node, context) : base.Accept(node, context);
        if (node is QueryDocument)
            ApplyRestrictions(context);

        return result;
    }

    private QueryNode AcceptHandled(QueryNode node, IQueryVisitorContext context)
    {
        int depth = context.GetValue<int>(HandledDepthKey);
        context.SetValue(HandledDepthKey, depth + 1);
        try
        {
            return base.Accept(node, context);
        }
        finally
        {
            context.SetValue(HandledDepthKey, depth);
        }
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(GroupNode node, IQueryVisitorContext context)
    {
        var result = context.ValidationResult;
        result.CurrentNodeDepth++;
        try
        {
            return base.Visit(node, context);
        }
        finally
        {
            result.CurrentNodeDepth--;
        }
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(FieldQueryNode node, IQueryVisitorContext context)
    {
        RecordField(node, context);

        var fields = GetFieldStack(context);
        fields.Push(QueryNodeExtensions.IsSpecialField(node, node.Field) ? SpecialField : node.Field);
        try
        {
            return base.Visit(node, context);
        }
        finally
        {
            fields.Pop();
        }
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(TermNode node, IQueryVisitorContext context)
    {
        string operation = node.IsPrefix ? QueryOperations.Prefix
            : node.IsWildcard ? QueryOperations.Wildcard
            : node.IsFuzzy ? QueryOperations.Fuzzy
            : QueryOperations.Term;
        AddOperation(operation, context);

        var options = context.ValidationOptions;
        if (options is { AllowLeadingWildcards: false } && node.IsWildcard && StartsWithWildcard(node.TermMemory.Span))
            context.ValidationResult.AddError($"Terms must not start with a wildcard: {node.Term}", node.StartPosition, QueryErrorCode.LeadingWildcardNotAllowed);

        return node;
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(PhraseNode node, IQueryVisitorContext context)
    {
        AddOperation(QueryOperations.Phrase, context);
        return node;
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(RegexNode node, IQueryVisitorContext context)
    {
        AddOperation(QueryOperations.Regex, context);
        return node;
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(RangeNode node, IQueryVisitorContext context)
    {
        AddOperation(QueryOperations.Range, context);
        return node;
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(MatchAllNode node, IQueryVisitorContext context)
    {
        // In a field group (title:(*)) a bare * is an exists query on the group's field.
        bool inField = context.GetValue<Stack<string>>(FieldStackKey) is { Count: > 0 };
        AddOperation(inField ? QueryOperations.Exists : QueryOperations.MatchAll, context);
        return node;
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(ExistsNode node, IQueryVisitorContext context)
    {
        RecordField(node, context);
        context.ValidationResult.AddOperation(QueryOperations.Exists, node.Field);
        return node;
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(MissingNode node, IQueryVisitorContext context)
    {
        RecordField(node, context);
        context.ValidationResult.AddOperation(QueryOperations.Missing, node.Field);
        return node;
    }

    private static void RecordField<T>(T node, IQueryVisitorContext context) where T : QueryNode, IFieldNode
    {
        string field = node.Field;
        if (field.Length == 0 || QueryNodeExtensions.IsSpecialField(node, field))
            return;

        var result = context.ValidationResult;
        result.ReferencedFields.Add(node.GetOriginalField());
        result.ResolvedFields.Add(field);
    }

    private static void AddOperation(string operation, IQueryVisitorContext context)
    {
        var fields = context.GetValue<Stack<string>>(FieldStackKey);
        string? field = fields is { Count: > 0 } ? fields.Peek() : null;
        if (ReferenceEquals(field, SpecialField))
            return;

        if (field is null && operation != QueryOperations.MatchAll)
            RecordDefaultFields(context);

        context.ValidationResult.AddOperation(operation, field);
    }

    private static void RecordDefaultFields(IQueryVisitorContext context)
    {
        var result = context.ValidationResult;
        if (context.DefaultFields is not { } defaultFields || defaultFields.All(string.IsNullOrEmpty))
        {
            // A visitor that handled the term (or a group around it) decides what is searched.
            result.HasUnscopedTerms |= context.GetValue<int>(HandledDepthKey) == 0;
            return;
        }

        foreach (string defaultField in defaultFields)
        {
            if (string.IsNullOrEmpty(defaultField) || !result.ReferencedFields.Add(defaultField))
                continue;

            if (!FieldResolverQueryVisitor.TryResolveField(defaultField, context, out string resolved))
                result.UnresolvedFields.Add(defaultField);

            result.ResolvedFields.Add(resolved);
        }
    }

    private static Stack<string> GetFieldStack(IQueryVisitorContext context)
    {
        var stack = context.GetValue<Stack<string>>(FieldStackKey);
        if (stack is null)
        {
            stack = new Stack<string>();
            context.SetValue(FieldStackKey, stack);
        }

        return stack;
    }

    private static bool StartsWithWildcard(ReadOnlySpan<char> term)
    {
        return term.Length > 0 && term[0] is '*' or '?';
    }

    /// <summary>
    /// Applies the context's <see cref="QueryValidationOptions"/> to the information collected so far, adding
    /// errors to <see cref="IQueryVisitorContext.ValidationResult"/>.
    /// </summary>
    public static void ApplyRestrictions(IQueryVisitorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var options = context.ValidationOptions ?? QueryValidationOptions.Default;
        var result = context.ValidationResult;

        ApplyFieldRules(options, result);

        if (!options.AllowUnresolvedFields && result.HasUnresolvedFields)
            result.AddError($"{result.QueryType} uses field(s) ({string.Join(", ", result.UnresolvedFields)}) that can't be resolved.", code: QueryErrorCode.UnresolvedField);

        if (!options.AllowUnresolvedIncludes && result.HasUnresolvedIncludes)
            result.AddError($"{result.QueryType} uses include(s) ({string.Join(", ", result.UnresolvedIncludes)}) that can't be resolved.", code: QueryErrorCode.UnresolvedInclude);

        if (options.AllowedOperations.Count > 0 && result.HasOperations)
        {
            var notAllowed = result.Operations.Keys.Where(op => !options.AllowedOperations.Contains(op)).ToList();
            if (notAllowed.Count > 0)
                result.AddError($"{result.QueryType} uses operation(s) ({string.Join(", ", notAllowed)}) that are not allowed to be used.", code: QueryErrorCode.OperationNotAllowed);
        }

        if (options.RestrictedOperations.Count > 0 && result.HasOperations)
        {
            var restricted = result.Operations.Keys.Where(options.RestrictedOperations.Contains).ToList();
            if (restricted.Count > 0)
                result.AddError($"{result.QueryType} uses operation(s) ({string.Join(", ", restricted)}) that are restricted from use.", code: QueryErrorCode.OperationRestricted);
        }

        if (options.AllowedMaxNodeDepth > 0 && result.MaxNodeDepth > options.AllowedMaxNodeDepth)
            result.AddError($"{result.QueryType} has a node depth {result.MaxNodeDepth} greater than the allowed maximum {options.AllowedMaxNodeDepth}.", code: QueryErrorCode.MaxDepthExceeded);
    }

    /// <summary>
    /// Checks the fields recorded in <paramref name="result"/> against the allowed and restricted fields.
    /// </summary>
    internal static void ApplyFieldRules(QueryValidationOptions options, QueryValidationResult result)
    {
        bool hasFieldRules = options.AllowedFields.Count > 0 || options.RestrictedFields.Count > 0;
        if (hasFieldRules)
        {
            var wildcardFields = result.ReferencedFields.Where(f => f.AsSpan().IndexOfAny('*', '?') >= 0).ToList();
            if (wildcardFields.Count > 0)
                result.AddError($"{result.QueryType} uses wildcard field name(s) ({string.Join(", ", wildcardFields)}) which are not allowed when field restrictions are configured.", code: QueryErrorCode.FieldNotAllowed);

            if (result.HasUnscopedTerms)
                result.AddError($"{result.QueryType} has terms without a field, which are not allowed when field restrictions are configured without default fields.", code: QueryErrorCode.FieldNotAllowed);
        }

        if (options.RestrictedFields.Count > 0)
        {
            var restricted = result.ReferencedFields.Concat(result.ResolvedFields)
                .Where(f => MatchesAny(f, options.RestrictedFields))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (restricted.Count > 0)
                result.AddError($"{result.QueryType} uses field(s) ({string.Join(", ", restricted)}) that are restricted from use.", code: QueryErrorCode.FieldRestricted);
        }

        if (options.AllowedFields.Count > 0)
        {
            var notAllowed = result.ReferencedFields.Where(f => !MatchesAny(f, options.AllowedFields)).ToList();
            if (notAllowed.Count > 0)
                result.AddError($"{result.QueryType} uses field(s) ({string.Join(", ", notAllowed)}) that are not allowed to be used.", code: QueryErrorCode.FieldNotAllowed);
        }
    }

    /// <summary>
    /// Whether <paramref name="field"/> is one of <paramref name="fields"/> or a sub-field of one.
    /// </summary>
    internal static bool MatchesAny(string field, ICollection<string> fields)
    {
        if (fields.Contains(field))
            return true;

        int dot = field.IndexOf('.');
        while (dot > 0)
        {
            if (fields.Contains(field[..dot]))
                return true;
            dot = field.IndexOf('.', dot + 1);
        }

        return false;
    }

    /// <summary>
    /// Validates a node using the context's options and returns the result.
    /// </summary>
    public static QueryValidationResult Run(QueryNode node, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(node);

        context ??= new QueryVisitorContext();
        Instance.Accept(node, context);
        if (node is not QueryDocument)
            ApplyRestrictions(context);

        return context.ValidationResult;
    }

    /// <summary>
    /// Validates a node using the specified options and returns the result.
    /// </summary>
    public static QueryValidationResult Run(QueryNode node, QueryValidationOptions options, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        context ??= new QueryVisitorContext();
        context.ValidationOptions = options;
        return Run(node, context);
    }
}
