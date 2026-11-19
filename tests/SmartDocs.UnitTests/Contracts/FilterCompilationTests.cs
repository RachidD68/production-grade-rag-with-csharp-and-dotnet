using System.Linq.Expressions;
using static SmartDocs.UnitTests.Contracts.AuthorizationFixtures;

namespace SmartDocs.UnitTests.Contracts;

/// <summary>
/// <c>RetrievalContext.ToFilter()</c> must compile with the Qdrant, Azure AI Search and
/// pgvector filter compilers, so its predicate may use only the node kinds they read:
/// <c>==</c>, <c>&amp;&amp;</c>, <c>||</c>, <c>== null</c>, constant-array <c>Contains</c>, and
/// the <c>Invoke</c> nodes that <c>MetadataFilter.And</c> composes (the compilers inline them).
/// </summary>
public sealed class FilterCompilationTests
{
    private sealed class WhitelistVisitor : ExpressionVisitor
    {
        public List<string> Violations { get; } = [];

        public override Expression? Visit(Expression? node)
        {
            if (node is not null && !Allowed(node))
            {
                Violations.Add($"{node.NodeType}: {node}");
            }
            return base.Visit(node);
        }

        private static bool Allowed(Expression node) => node switch
        {
            LambdaExpression or ParameterExpression or ConstantExpression or InvocationExpression => true,
            BinaryExpression b => b.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.Equal,
            MemberExpression => true,
            MethodCallExpression call => call.Method.Name is "Contains" or "op_Implicit",
            UnaryExpression u => u.NodeType == ExpressionType.Convert,
            _ => false,
        };
    }

    [Theory]
    [InlineData(null, null, new string[0])]
    [InlineData("Paris", null, new[] { "hr" })]
    [InlineData("Paris", "hr-policies", new[] { "hr", "finance" })]
    public void Context_filter_uses_only_compiler_supported_nodes(string? office, string? silo, string[] groups)
    {
        var filter = Context(office: office, silo: silo, groups: groups).ToFilter();

        var visitor = new WhitelistVisitor();
        visitor.Visit(filter.Predicate);

        Assert.Empty(visitor.Violations);
    }

    [Fact]
    public void Member_access_reads_only_metadata_properties_or_captured_constants()
    {
        var filter = Context(office: "Paris", silo: "hr-policies", groups: ["hr"]).ToFilter();
        var members = new List<MemberExpression>();
        new MemberCollector(members).Visit(filter.Predicate);

        Assert.NotEmpty(members);
        Assert.All(members, m => Assert.True(
            m.Expression is ParameterExpression || m.Expression is ConstantExpression,
            $"member {m} is neither a metadata property nor a captured value"));
        Assert.Contains(members, m => m.Member.Name == "TenantId");
        Assert.Contains(members, m => m.Member.Name == "AccessGroup");
        Assert.DoesNotContain(members, m => m.Member.Name == "IndexGeneration");
    }

    private sealed class MemberCollector(List<MemberExpression> members) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            members.Add(node);
            return base.VisitMember(node);
        }
    }
}
