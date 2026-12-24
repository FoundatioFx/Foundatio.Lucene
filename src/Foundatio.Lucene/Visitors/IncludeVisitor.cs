using Foundatio.Lucene.Ast;
using Foundatio.Lucene.Extensions;

namespace Foundatio.Lucene.Visitors;

/// <summary>
/// Expands <c>@include:name</c> references with query text from <see cref="IQueryVisitorContext.Includes"/>.
/// Each expansion is wrapped in a group so it keeps its meaning, and it takes the place of the reference, so a
/// prefix such as <c>-@include:name</c> applies to the whole expansion. Includes may reference other includes;
/// recursion, depth, and the total number of expansions are bounded by <see cref="QueryValidationOptions"/>, and the
/// nesting depth of the expanded query by <see cref="LuceneParserOptions.MaxDepth"/>. Expanded nodes take the position
/// of the reference in the query. Names match exactly when possible and otherwise ignoring case.
/// In aggregation expressions only references outside of aggregations are expanded: inside an aggregation, such as
/// <c>terms:(status @include:active)</c>, <c>@include</c> is an aggregation modifier.
/// </summary>
public class IncludeVisitor : QueryVisitor
{
    /// <summary>
    /// The field name that marks an include reference.
    /// </summary>
    public const string IncludeField = "@include";

    /// <summary>
    /// The <see cref="QueryNode.Data"/> key set on each expansion's group, holding the include name.
    /// </summary>
    public const string IncludeNameKey = "@IncludeName";

    private const string StateKey = "@IncludeState";

    /// <summary>
    /// A shared instance. The visitor is stateless.
    /// </summary>
    public static IncludeVisitor Instance { get; } = new();

    /// <inheritdoc/>
    protected override QueryNode Visit(QueryDocument node, IQueryVisitorContext context)
    {
        // Included text is only cached for one document, since a reused context can get different includes.
        context.SetValue(StateKey, null);
        return base.Visit(node, context);
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(GroupNode node, IQueryVisitorContext context)
    {
        var state = GetState(context);
        if (state.Stack.Count > 0 && ExceedsMaxDepth(state, node, context))
            return node;

        state.GroupDepth++;
        try
        {
            return base.Visit(node, context);
        }
        finally
        {
            state.GroupDepth--;
        }
    }

    /// <inheritdoc/>
    protected override QueryNode Visit(FieldQueryNode node, IQueryVisitorContext context)
    {
        if (!IsInclude(node))
            return CanContainIncludes(context) ? base.Visit(node, context) : node;

        string? name = GetIncludeName(node);
        var result = context.ValidationResult;
        if (string.IsNullOrEmpty(name))
        {
            result.AddError($"Invalid {IncludeField}: missing include name", node.StartPosition, QueryErrorCode.UnresolvedInclude);
            return node;
        }

        result.ReferencedIncludes.Add(name);
        if (IsSkipped(node, context))
            return node;

        var state = GetState(context);
        var options = context.ValidationOptions ?? QueryValidationOptions.Default;
        var (key, parsed) = state.GetParsed(name, context);
        if (state.Stack.Contains(key))
        {
            result.AddError($"Recursive {IncludeField} ({name})", node.StartPosition, QueryErrorCode.UnresolvedInclude);
            return node;
        }

        if (state.Stack.Count >= options.MaxIncludeDepth)
        {
            result.AddError($"Maximum {IncludeField} depth of {options.MaxIncludeDepth} exceeded at ({name})", node.StartPosition, QueryErrorCode.MaxDepthExceeded);
            return node;
        }

        if (ExceedsMaxDepth(state, node, context))
            return node;

        if (++state.Expansions > options.MaxIncludeExpansions)
        {
            if (state.Expansions == options.MaxIncludeExpansions + 1)
                result.AddError($"Maximum number of {IncludeField} expansions ({options.MaxIncludeExpansions}) exceeded", node.StartPosition, QueryErrorCode.MaxDepthExceeded);
            return node;
        }

        if (parsed is null)
        {
            result.UnresolvedIncludes.Add(name);
            return node;
        }

        if (!parsed.IsSuccess)
        {
            result.AddError($"Invalid query in {IncludeField}:{name}: {parsed.Errors[0].Message}", node.StartPosition, QueryErrorCode.UnresolvedInclude);
            return node;
        }

        state.Stack.Add(key);
        state.GroupDepth++;
        QueryNode? expanded;
        try
        {
            expanded = parsed.Document.Query is { } query ? Accept(CloneAt(query, node), context) : null;
        }
        finally
        {
            state.GroupDepth--;
            state.Stack.RemoveAt(state.Stack.Count - 1);
        }

        var group = new GroupNode
        {
            Query = expanded,
            BoostText = (node.Query as IBoostable)?.BoostText,
            StartPosition = node.StartPosition,
            EndPosition = node.EndPosition,
            StartLine = node.StartLine,
            StartColumn = node.StartColumn
        };
        group.SetData(IncludeNameKey, name);
        return group;
    }

    /// <summary>
    /// Whether the node is an <c>@include:name</c> reference.
    /// </summary>
    public static bool IsInclude(FieldQueryNode node) => node.FieldMemory.Span.Equals(IncludeField, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the include name referenced by an <c>@include:name</c> node.
    /// </summary>
    public static string? GetIncludeName(FieldQueryNode node)
    {
        return node.Query switch
        {
            TermNode term => term.UnescapedTerm,
            PhraseNode phrase => phrase.Phrase,
            _ => null
        };
    }

    /// <summary>
    /// Adds the names of the includes that expanding <paramref name="node"/> would look up to <paramref name="names"/>.
    /// </summary>
    internal static void CollectIncludeNames(QueryNode node, IQueryVisitorContext context, List<string> names)
    {
        new IncludeNameCollector(names).Accept(node, context);
    }

    /// <summary>
    /// Finds an include by its exact name, or otherwise by the first name that only differs by case.
    /// </summary>
    internal static bool TryFindInclude(IReadOnlyDictionary<string, string>? includes, string name, out string key, out string? text)
    {
        key = name;
        text = null;
        if (includes is null)
            return false;

        if (includes.TryGetValue(name, out text))
            return true;

        foreach (var include in includes)
        {
            if (string.Equals(include.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                (key, text) = include;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether fields can contain references: inside an aggregation <c>@include</c> is a modifier.
    /// </summary>
    private static bool CanContainIncludes(IQueryVisitorContext context) => context.QueryType != QueryType.Aggregation;

    private static bool IsSkipped(FieldQueryNode node, IQueryVisitorContext context) => context.ShouldSkipInclude?.Invoke(node, context) == true;

    private static bool ExceedsMaxDepth(IncludeState state, QueryNode node, IQueryVisitorContext context)
    {
        int maxDepth = context.ParserOptions.MaxDepth;
        if (state.GroupDepth < maxDepth)
            return false;

        if (!state.IsMaxDepthReported)
        {
            state.IsMaxDepthReported = true;
            context.ValidationResult.AddError($"Query nesting depth exceeds the maximum of {maxDepth} after expanding includes", node.StartPosition, QueryErrorCode.MaxDepthExceeded);
        }

        return true;
    }

    private static QueryNode CloneAt(QueryNode query, QueryNode reference)
    {
        var clone = query.Clone();
        clone.Walk(node =>
        {
            node.StartPosition = reference.StartPosition;
            node.EndPosition = reference.EndPosition;
            node.StartLine = reference.StartLine;
            node.StartColumn = reference.StartColumn;
        });
        return clone;
    }

    private static IncludeState GetState(IQueryVisitorContext context)
    {
        var state = context.GetValue<IncludeState>(StateKey);
        if (state is null)
        {
            state = new IncludeState();
            context.SetValue(StateKey, state);
        }

        return state;
    }

    /// <summary>
    /// Expands includes in a document using the specified includes.
    /// </summary>
    public static QueryDocument ExpandIncludes(QueryDocument document, IReadOnlyDictionary<string, string> includes, IQueryVisitorContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(includes);

        context ??= new QueryVisitorContext();
        context.Includes = includes;
        return (QueryDocument)Instance.Accept(document, context);
    }

    private sealed class IncludeNameCollector(List<string> names) : QueryVisitor
    {
        protected override QueryNode Visit(FieldQueryNode node, IQueryVisitorContext context)
        {
            if (!IsInclude(node))
                return CanContainIncludes(context) ? base.Visit(node, context) : node;

            if (!IsSkipped(node, context) && GetIncludeName(node) is { Length: > 0 } name)
                names.Add(name);

            return node;
        }
    }

    private sealed class IncludeState
    {
        private Dictionary<string, (string Key, LuceneParseResult? Parsed)>? _parsed;

        public List<string> Stack { get; } = [];

        public int Expansions { get; set; }

        public int GroupDepth { get; set; }

        public bool IsMaxDepthReported { get; set; }

        public (string Key, LuceneParseResult? Parsed) GetParsed(string name, IQueryVisitorContext context)
        {
            _parsed ??= new Dictionary<string, (string, LuceneParseResult?)>(StringComparer.Ordinal);
            if (_parsed.TryGetValue(name, out var result))
                return result;

            result = TryFindInclude(context.Includes, name, out string key, out string? text) && !string.IsNullOrWhiteSpace(text)
                ? (key, LuceneQuery.Parse(text, context.ParserOptions))
                : (key, null);

            _parsed[name] = result;
            return result;
        }
    }
}

/// <summary>
/// Extension methods for include expansion.
/// </summary>
public static class IncludeExtensions
{
    /// <summary>
    /// Expands includes in a document using the specified includes.
    /// </summary>
    public static QueryDocument ExpandIncludes(this QueryDocument document, IReadOnlyDictionary<string, string> includes, IQueryVisitorContext? context = null)
    {
        return IncludeVisitor.ExpandIncludes(document, includes, context);
    }
}
