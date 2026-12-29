using System.Linq.Expressions;
using Foundatio.Lucene.Ast;

namespace Foundatio.Lucene.EntityFramework;

/// <summary>
/// Builds the predicate for one field comparison, for example to query a dynamic field stored in an
/// entity-attribute-value table. Return null to use the default expression.
/// </summary>
public delegate Expression? CustomFieldExpressionBuilder(CustomFieldContext context);

/// <summary>
/// Describes a field comparison for a <see cref="CustomFieldExpressionBuilder"/>.
/// </summary>
public sealed class CustomFieldContext
{
    private readonly FilterExpressionBuilder _builder;
    private readonly SearchOperator? _searchOperator;
    private readonly bool _lenient;
    private bool _hasDefaultPredicate;
    private bool _hasUnfitValue;

    internal CustomFieldContext(FilterExpressionBuilder builder, EntityFieldInfo field, QueryNode node, Expression instance, SearchOperator? searchOperator, bool lenient)
    {
        _builder = builder;
        _searchOperator = searchOperator;
        _lenient = lenient;
        Field = field;
        Node = node;
        Instance = instance;
    }

    /// <summary>
    /// The field being compared.
    /// </summary>
    public EntityFieldInfo Field { get; }

    /// <summary>
    /// The query node being translated: a <see cref="TermNode"/>, <see cref="PhraseNode"/>, <see cref="RangeNode"/>,
    /// <see cref="RegexNode"/>, <see cref="ExistsNode"/>, or <see cref="MissingNode"/>. The returned predicate must
    /// implement its meaning; negation and boolean logic are applied by the caller.
    /// </summary>
    public QueryNode Node { get; }

    /// <summary>
    /// The object that declares the field: the queried entity, or the element of a collection the field is reached
    /// through.
    /// </summary>
    public Expression Instance { get; }

    /// <summary>
    /// The lambda parameter for the queried entity.
    /// </summary>
    public ParameterExpression Parameter => _builder.Root;

    /// <summary>
    /// The context of the query being built.
    /// </summary>
    public EntityFrameworkQueryVisitorContext Context => _builder.Context;

    /// <summary>
    /// The value of a term or phrase with escape sequences processed (for a prefix term, without the trailing
    /// <c>*</c>), or null for other nodes.
    /// </summary>
    public string? Term => Node switch
    {
        TermNode term => term.UnescapedTerm,
        PhraseNode phrase => phrase.Phrase,
        _ => null
    };

    /// <summary>
    /// Whether the node is a prefix term such as <c>jo*</c>.
    /// </summary>
    public bool IsPrefix => Node is TermNode { IsPrefix: true };

    /// <summary>
    /// Whether the node is a wildcard term such as <c>j?n*</c>.
    /// </summary>
    public bool IsWildcard => Node is TermNode { IsWildcard: true };

    /// <summary>
    /// The range being compared, or null when the node is not a range.
    /// </summary>
    public RangeNode? Range => Node as RangeNode;

    /// <summary>
    /// Builds the predicate the parser would build if <paramref name="member"/> were the field, using the member's
    /// type to convert values. Use it to apply the query to the column that holds a custom field's value. When the
    /// field is searched as a default field and the value doesn't fit the member's type, the predicate matches nothing,
    /// so the term still matches the other default fields.
    /// </summary>
    public Expression BuildDefault(Expression member) => BuildDefault(member, Node);

    /// <summary>
    /// Builds the predicate the parser would build for <paramref name="node"/> if <paramref name="member"/> were the
    /// field. Use it to apply several clauses to the same related row (<c>x.Any(r =&gt; r.Date &lt; a &amp;&amp; r.Type == b)</c>),
    /// with nodes a visitor collected, or to build a different comparison, such as an <see cref="ExistsNode"/> for a
    /// <see cref="MissingNode"/>.
    /// </summary>
    /// <param name="member">The member to compare.</param>
    /// <param name="node">A <see cref="TermNode"/>, <see cref="PhraseNode"/>, <see cref="RangeNode"/>,
    /// <see cref="RegexNode"/>, <see cref="ExistsNode"/>, or <see cref="MissingNode"/>.</param>
    public Expression BuildDefault(Expression member, QueryNode node)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(node);
        var predicate = ReferenceEquals(node, Node) || _builder.ValidateModifiers(node)
            ? _builder.BuildDefaultForMember(member, Field, node, _searchOperator, _lenient)
            : null;
        if (predicate is null)
            _hasUnfitValue = true;
        else
            _hasDefaultPredicate = true;

        return predicate ?? ExpressionHelpers.False;
    }

    /// <summary>
    /// Whether the value didn't fit any member it was compared with.
    /// </summary>
    internal bool IsUnfit => _hasUnfitValue && !_hasDefaultPredicate;

    /// <summary>
    /// Creates an expression that supplies <paramref name="value"/> as a query parameter.
    /// </summary>
    public Expression Parameterize<T>(T value) => QueryParameter.Create(value, typeof(T));

    /// <summary>
    /// Creates an expression of type <paramref name="type"/> that supplies <paramref name="value"/> as a query parameter.
    /// </summary>
    public Expression Parameterize(object? value, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return QueryParameter.Create(value, type);
    }

    /// <summary>
    /// Creates <c>collection.Any(predicate)</c>.
    /// </summary>
    public Expression Any(Expression collection, LambdaExpression predicate)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(predicate);
        return ExpressionHelpers.Any(collection, predicate);
    }
}
