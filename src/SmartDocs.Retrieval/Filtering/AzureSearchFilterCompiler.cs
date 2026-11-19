using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Retrieval.Filtering;

/// <summary>
/// Translator from a <see cref="MetadataFilter"/> to an Azure AI Search OData
/// <c>$filter</c> string over the filterable fields declared in
/// <c>AzureAiSearchVectorStore.BuildIndex</c>. Returns <see langword="null"/>
/// when the expression uses a node or a field this translator does not cover,
/// signaling the adapter to fall back to in-process post-filtering.
/// </summary>
/// <remarks>
/// <para>
/// Covers the operator family that is practical in OData: <c>eq</c>/<c>ne</c>,
/// <c>and</c>/<c>or</c>, range comparisons (<c>lt</c>/<c>le</c>/<c>gt</c>/<c>ge</c>),
/// null checks (<c>eq null</c> / <c>ne null</c>) and constant-collection
/// <c>Contains</c>, which becomes <c>search.in(field, 'a|b', '|')</c> (or an
/// <c>or</c> chain when a value holds the delimiter).
/// </para>
/// <para>
/// <see cref="MetadataFilter.And"/> and <see cref="MetadataFilter.Or"/> compose by
/// wrapping each side in an <c>Invoke</c> node; those are inlined first, so a
/// composed filter (every <c>RetrievalContext.ToFilter()</c> is one) compiles to a
/// true server-side pre-filter instead of falling back to the post-filter.
/// </para>
/// <para>
/// Only fields the index marks filterable are mapped. <c>title</c> is searchable,
/// not filterable, and <c>index_generation</c> is an audit stamp that is never
/// filtered on (readers are pinned to a physical index), so a filter on either one
/// returns <see langword="null"/> rather than a <c>$filter</c> the service rejects.
/// </para>
/// </remarks>
internal static class AzureSearchFilterCompiler
{
    private const char SearchInDelimiter = '|';

    /// <summary>Compile to an OData filter string, or null when unsupported.</summary>
    public static string? TryCompile(MetadataFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        try
        {
            var param = filter.Predicate.Parameters[0];
            return Visit(InvocationInliner.Inline(filter.Predicate.Body), param);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Compile a filter conjunct by conjunct: the top-level <c>and</c> chain is split,
    /// each conjunct that compiles stays in the OData <c>$filter</c>, and
    /// <c>HasRemainder</c> says whether at least one conjunct did not compile and must
    /// be checked in process. An <c>or</c> is never split, since dropping one side
    /// would lose rows.
    /// </summary>
    /// <remarks>
    /// This keeps a <c>RetrievalContext.ToFilter()</c> conjunct (tenant, clearance,
    /// office, access groups) server-side even when the caller ANDs in a clause the
    /// index cannot filter on (<c>title</c>, <c>last_modified</c>, a
    /// <c>StartsWith</c>). Without the split the whole filter would fall back to the
    /// post-filter over candidates drawn from every tenant, and recall for a small
    /// tenant could collapse to zero.
    /// </remarks>
    /// <returns>
    /// The OData filter of the compilable conjuncts (<see langword="null"/> when none
    /// compiles) and whether a remainder must be post-filtered. When nothing is left
    /// over, the filter is exactly <see cref="TryCompile"/>'s.
    /// </returns>
    public static (string? OData, bool HasRemainder) CompileConjuncts(MetadataFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var whole = TryCompile(filter);
        if (whole is not null)
        {
            return (whole, false);
        }

        var param = filter.Predicate.Parameters[0];
        var conjuncts = new List<Expression>();
        Flatten(InvocationInliner.Inline(filter.Predicate.Body), conjuncts);

        var compiled = new List<string>(conjuncts.Count);
        var hasRemainder = false;
        foreach (var conjunct in conjuncts)
        {
            try
            {
                compiled.Add(Visit(conjunct, param));
            }
            catch (NotSupportedException)
            {
                hasRemainder = true;
            }
        }
        var odata = compiled.Count switch
        {
            0 => null,
            1 => compiled[0],
            _ => $"({string.Join(" and ", compiled)})",
        };
        return (odata, hasRemainder);
    }

    private static void Flatten(Expression node, List<Expression> conjuncts)
    {
        if (node is BinaryExpression { NodeType: ExpressionType.AndAlso } and)
        {
            Flatten(and.Left, conjuncts);
            Flatten(and.Right, conjuncts);
            return;
        }
        conjuncts.Add(node);
    }

    private static string Visit(Expression node, ParameterExpression param) => node.NodeType switch
    {
        ExpressionType.AndAlso => Combine((BinaryExpression)node, "and", param),
        ExpressionType.OrElse => Combine((BinaryExpression)node, "or", param),
        ExpressionType.Equal => Comparison((BinaryExpression)node, "eq", param),
        ExpressionType.NotEqual => Comparison((BinaryExpression)node, "ne", param),
        ExpressionType.LessThan => Comparison((BinaryExpression)node, "lt", param),
        ExpressionType.LessThanOrEqual => Comparison((BinaryExpression)node, "le", param),
        ExpressionType.GreaterThan => Comparison((BinaryExpression)node, "gt", param),
        ExpressionType.GreaterThanOrEqual => Comparison((BinaryExpression)node, "ge", param),
        ExpressionType.Call => Contains((MethodCallExpression)node, param),
        ExpressionType.Constant when node is ConstantExpression { Value: bool b } => b ? "true" : "false",
        _ => throw new NotSupportedException($"Unsupported OData node {node.NodeType}."),
    };

    private static string Combine(BinaryExpression bin, string op, ParameterExpression param)
        => $"({Visit(bin.Left, param)} {op} {Visit(bin.Right, param)})";

    private static string Comparison(BinaryExpression bin, string op, ParameterExpression param)
    {
        // member <op> value
        if (TryMember(bin.Left, param, out var field) && TryValue(bin.Right, param, out var value))
        {
            return $"{field} {op} {Literal(value)}";
        }
        // value <op> member -> flip the operator so the member stays on the left.
        if (TryMember(bin.Right, param, out field) && TryValue(bin.Left, param, out value))
        {
            return $"{field} {FlipOp(op)} {Literal(value)}";
        }
        throw new NotSupportedException($"Unsupported OData comparison {bin}.");
    }

    /// <summary>
    /// <c>collection.Contains(m.Field)</c> over a captured constant collection. The
    /// shapes the C# compiler produces are an instance call (<c>List&lt;T&gt;</c>), a
    /// static <c>Enumerable.Contains</c>, and <c>MemoryExtensions.Contains</c> over an
    /// implicit span conversion of an array.
    /// </summary>
    private static string Contains(MethodCallExpression call, ParameterExpression param)
    {
        Expression? collection = null;
        Expression? member = null;
        if (call.Method.Name == "Contains")
        {
            if (call.Object is not null && call.Arguments.Count == 1)
            {
                collection = call.Object;
                member = call.Arguments[0];
            }
            else if (call.Object is null && call.Arguments.Count == 2)
            {
                collection = call.Arguments[0];
                member = call.Arguments[1];
            }
        }

        if (collection is not null && member is not null
            && TryMember(member, param, out var field)
            && TryValue(UnwrapSpanConversion(collection), param, out var raw)
            && raw is IEnumerable enumerable and not string)
        {
            var values = enumerable.Cast<object?>().ToList();
            if (values.Count == 0)
            {
                return "false";
            }
            if (values.TrueForAll(v => v is string s && !s.Contains(SearchInDelimiter, StringComparison.Ordinal)))
            {
                var joined = string.Join(SearchInDelimiter, values.Cast<string>());
                return $"search.in({field}, {Literal(joined)}, '{SearchInDelimiter}')";
            }
            return values.Count == 1
                ? $"{field} eq {Literal(values[0])}"
                : "(" + string.Join(" or ", values.Select(v => $"{field} eq {Literal(v)}")) + ")";
        }

        throw new NotSupportedException($"Unsupported OData method call {call.Method.Name}.");
    }

    private static Expression UnwrapSpanConversion(Expression expr)
    {
        if (expr is MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } conversion)
        {
            expr = conversion.Arguments[0];
        }
        if (expr is UnaryExpression { NodeType: ExpressionType.Convert } u)
        {
            expr = u.Operand;
        }
        return expr;
    }

    private static string FlipOp(string op) => op switch
    {
        "lt" => "gt",
        "le" => "ge",
        "gt" => "lt",
        "ge" => "le",
        _ => op,
    };

    private static string Literal(object? value) => value switch
    {
        null => "null",
        string s => $"'{s.Replace("'", "''", StringComparison.Ordinal)}'",
        bool b => b ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };

    private static bool TryMember(Expression expr, ParameterExpression param, out string field)
    {
        if (expr is UnaryExpression { NodeType: ExpressionType.Convert } u)
        {
            expr = u.Operand;
        }
        if (expr is MemberExpression me && me.Expression == param)
        {
            field = ToFieldName(me.Member.Name);
            return true;
        }
        field = "";
        return false;
    }

    private static bool TryValue(Expression expr, ParameterExpression param, out object? value)
    {
        if (expr is UnaryExpression { NodeType: ExpressionType.Convert } u)
        {
            expr = u.Operand;
        }
        if (expr is ConstantExpression ce)
        {
            value = ce.Value;
            return true;
        }
        if (expr is MemberExpression me && me.Expression is ConstantExpression target)
        {
            value = me.Member switch
            {
                System.Reflection.FieldInfo f => f.GetValue(target.Value),
                System.Reflection.PropertyInfo p => p.GetValue(target.Value),
                _ => null,
            };
            return true;
        }
        if (!ParameterFinder.References(expr, param))
        {
            // Any other closed-over subtree (a captured array's member, say).
            value = Expression.Lambda(Expression.Convert(expr, typeof(object))).Compile().DynamicInvoke();
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>
    /// Map a CLR property name to a FILTERABLE Azure index field (see BuildIndex).
    /// Anything else throws, so the adapter post-filters instead of sending a
    /// <c>$filter</c> over a field the service cannot filter.
    /// </summary>
    private static string ToFieldName(string property) => property switch
    {
        nameof(DocumentMetadata.Id) => "document_id",
        nameof(DocumentMetadata.Silo) => "silo",
        nameof(DocumentMetadata.Department) => "department",
        nameof(DocumentMetadata.Office) => "office",
        nameof(DocumentMetadata.ConfidentialityLevel) => "confidentiality",
        nameof(DocumentMetadata.DocumentType) => "document_type",
        nameof(DocumentMetadata.FiscalYear) => "fiscal_year",
        nameof(DocumentMetadata.Author) => "author",
        nameof(DocumentMetadata.TenantId) => "tenant_id",
        nameof(DocumentMetadata.AccessGroup) => "access_group",
        nameof(DocumentMetadata.DocumentVersion) => "document_version",
        _ => throw new NotSupportedException($"'{property}' is not a filterable Azure AI Search field."),
    };

    /// <summary>Rewrites <c>Invoke(lambda, p)</c> into the lambda body over the outer parameter.</summary>
    private sealed class InvocationInliner : ExpressionVisitor
    {
        private readonly Dictionary<ParameterExpression, Expression> _substitutions = [];

        public static Expression Inline(Expression node)
            => new InvocationInliner().Visit(node);

        protected override Expression VisitInvocation(InvocationExpression node)
        {
            if (node.Expression is not LambdaExpression lambda)
            {
                return base.VisitInvocation(node);
            }
            for (var i = 0; i < lambda.Parameters.Count && i < node.Arguments.Count; i++)
            {
                _substitutions[lambda.Parameters[i]] = Visit(node.Arguments[i]);
            }
            return Visit(lambda.Body);
        }

        protected override Expression VisitParameter(ParameterExpression node)
            => _substitutions.TryGetValue(node, out var replacement) ? replacement : node;
    }

    private sealed class ParameterFinder(ParameterExpression param) : ExpressionVisitor
    {
        private bool _found;

        public static bool References(Expression expr, ParameterExpression param)
        {
            var finder = new ParameterFinder(param);
            finder.Visit(expr);
            return finder._found;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            _found |= node == param;
            return base.VisitParameter(node);
        }
    }
}
