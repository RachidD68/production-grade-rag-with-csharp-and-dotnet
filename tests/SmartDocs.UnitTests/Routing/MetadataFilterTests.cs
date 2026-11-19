using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.Filtering;
using SmartDocs.Retrieval.Hybrid;
using SmartDocs.UnitTests.Contracts;

namespace SmartDocs.UnitTests.Routing;

public sealed class MetadataFilterTests
{
    private static DocumentMetadata Meta(string office = "Montreal", int year = 2026, string dept = "HR") =>
        new("d", "hr-policies", dept, office, "Internal", "Policy",
            year, "x", new DateOnly(2026, 1, 1), "x");

    [Fact]
    public void Where_predicate_matches_metadata()
    {
        var filter = MetadataFilter.Where(m => m.Office == "Paris");
        Assert.False(filter.Matches(Meta()));
        Assert.True(filter.Matches(Meta(office: "Paris")));
    }

    [Fact]
    public void And_combines_predicates()
    {
        var f1 = MetadataFilter.Where(m => m.Department == "HR");
        var f2 = MetadataFilter.Where(m => m.FiscalYear == 2026);
        var combined = f1.And(f2);

        Assert.True(combined.Matches(Meta(year: 2026, dept: "HR")));
        Assert.False(combined.Matches(Meta(year: 2024, dept: "HR")));
        Assert.False(combined.Matches(Meta(year: 2026, dept: "Engineering")));
    }

    [Fact]
    public void All_matches_anything()
    {
        Assert.True(MetadataFilter.All.Matches(Meta()));
    }

    // The tests above prove .And()/.Or() work through Matches() -- the in-memory
    // compiled delegate. The Qdrant path is a different code route (it walks the
    // expression TREE), and because And/Or compose via Expression.Invoke, every
    // composed filter used to throw NotSupportedException there. Nothing caught
    // it because no test compiled a composed filter. These do.

    [Fact]
    public void Qdrant_compiler_handles_And_composed_filters()
    {
        var combined = MetadataFilter
            .Where(m => m.Office == "Paris")
            .And(MetadataFilter.Where(m => m.ConfidentialityLevel == "Public"));

        var json = QdrantFilterCompiler.Compile(combined);

        Assert.Contains("\"must\":", json, StringComparison.Ordinal);
        Assert.Contains("\"key\":\"office\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Paris\"", json, StringComparison.Ordinal);
        Assert.Contains("\"key\":\"confidentiality\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Public\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_grpc_builder_handles_And_composed_filters()
    {
        var combined = MetadataFilter
            .Where(m => m.Department == "HR")
            .And(MetadataFilter.Where(m => m.FiscalYear == 2026));

        // The gRPC builder is the path QdrantVectorStore actually uses.
        var grpc = QdrantFilterCompiler.ToGrpcFilter(combined);

        Assert.Equal(2, grpc.Must.Count);
    }

    [Fact]
    public void Qdrant_compiler_handles_Or_composed_filters()
    {
        var either = MetadataFilter
            .Where(m => m.Office == "Paris")
            .Or(MetadataFilter.Where(m => m.Office == "London"));

        var json = QdrantFilterCompiler.Compile(either);

        Assert.Contains("\"should\":", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Paris\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"London\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_handles_a_three_way_composition()
    {
        // A security scope ANDed with two query constraints -- the shape
        // SelfQueryRetriever builds on every filtered search.
        var filter = MetadataFilter
            .Where(m => m.Silo == "hr-policies")
            .And(MetadataFilter.Where(m => m.Office == "Paris"))
            .And(MetadataFilter.Where(m => m.FiscalYear == 2026));

        var grpc = QdrantFilterCompiler.ToGrpcFilter(filter);

        Assert.Equal(3, grpc.Must.Count);
    }

    [Fact]
    public void Qdrant_compiler_treats_All_as_an_unconstrained_filter()
    {
        // MetadataFilter.All is `_ => true` -- a bare constant body, which the
        // node switch also could not read.
        var grpc = QdrantFilterCompiler.ToGrpcFilter(MetadataFilter.All);

        Assert.Empty(grpc.Must);
    }

    [Fact]
    public void Qdrant_compiler_emits_must_array_for_AndAlso_chain()
    {
        var filter = MetadataFilter.Where(m => m.Department == "HR" && m.Office == "Paris");
        var json = QdrantFilterCompiler.Compile(filter);

        Assert.Contains("\"must\":", json, StringComparison.Ordinal);
        Assert.Contains("\"key\":\"department\"", json, StringComparison.Ordinal);
        Assert.Contains("\"key\":\"office\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"HR\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Paris\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_handles_int_equality()
    {
        var year = 2026;
        var filter = MetadataFilter.Where(m => m.FiscalYear == year);
        var json = QdrantFilterCompiler.Compile(filter);

        Assert.Contains("\"key\":\"fiscal_year\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":2026", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Or_combines_predicates()
    {
        var f1 = MetadataFilter.Where(m => m.Office == "Paris");
        var f2 = MetadataFilter.Where(m => m.Office == "Montreal");
        var either = f1.Or(f2);

        Assert.True(either.Matches(Meta(office: "Paris")));
        Assert.True(either.Matches(Meta(office: "Montreal")));
        Assert.False(either.Matches(Meta(office: "Casablanca")));
    }

    // ----- C2: extended Qdrant compiler operators ------------------------

    [Fact]
    public void Qdrant_compiler_emits_range_for_gte_and_lte()
    {
        var filterGte = MetadataFilter.Where(m => m.FiscalYear >= 2024);
        var jsonGte = QdrantFilterCompiler.Compile(filterGte);
        Assert.Contains("\"key\":\"fiscal_year\"", jsonGte, StringComparison.Ordinal);
        Assert.Contains("\"range\":", jsonGte, StringComparison.Ordinal);
        Assert.Contains("\"gte\":2024", jsonGte, StringComparison.Ordinal);

        var filterLte = MetadataFilter.Where(m => m.FiscalYear <= 2026);
        var jsonLte = QdrantFilterCompiler.Compile(filterLte);
        Assert.Contains("\"lte\":2026", jsonLte, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_emits_must_not_for_not_equal()
    {
        var filter = MetadataFilter.Where(m => m.Department != "Legal");
        var json = QdrantFilterCompiler.Compile(filter);

        Assert.Contains("\"must_not\":", json, StringComparison.Ordinal);
        Assert.Contains("\"key\":\"department\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Legal\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_emits_should_for_or()
    {
        var filter = MetadataFilter.Where(m => m.Office == "Paris" || m.Office == "Montreal");
        var json = QdrantFilterCompiler.Compile(filter);

        Assert.Contains("\"should\":", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Paris\"", json, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Montreal\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_emits_match_any_for_contains()
    {
        var offices = new[] { "Paris", "Montreal" };
        var filter = MetadataFilter.Where(m => offices.Contains(m.Office));
        var json = QdrantFilterCompiler.Compile(filter);

        Assert.Contains("\"key\":\"office\"", json, StringComparison.Ordinal);
        Assert.Contains("\"any\":", json, StringComparison.Ordinal);
        Assert.Contains("Paris", json, StringComparison.Ordinal);
        Assert.Contains("Montreal", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_emits_is_empty_for_null_check()
    {
        var filter = MetadataFilter.Where(m => m.Author == null);
        var json = QdrantFilterCompiler.Compile(filter);

        Assert.Contains("\"is_empty\":", json, StringComparison.Ordinal);
        Assert.Contains("\"key\":\"author\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_emits_must_not_is_empty_for_not_null()
    {
        var filter = MetadataFilter.Where(m => m.Author != null);
        var json = QdrantFilterCompiler.Compile(filter);

        Assert.Contains("\"must_not\":", json, StringComparison.Ordinal);
        Assert.Contains("\"is_empty\":", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_compiler_throws_only_on_genuinely_unsupported_node()
    {
        // String.StartsWith is not a node the compiler models.
        var filter = MetadataFilter.Where(m => m.Title.StartsWith("Q3", StringComparison.Ordinal));
        Assert.Throws<NotSupportedException>(() => QdrantFilterCompiler.Compile(filter));
    }

    [Fact]
    public void Qdrant_compiler_builds_grpc_filter_for_supported_operators()
    {
        var filter = MetadataFilter.Where(m => m.Department == "HR" && m.FiscalYear >= 2024);
        var grpc = QdrantFilterCompiler.ToGrpcFilter(filter);

        // One must-condition is the nested AND sub-filter (HR + range).
        Assert.NotEmpty(grpc.Must);
    }

    // ----- Second edition: Azure AI Search OData compiler -----------------
    // RetrievalContext.ToFilter() composes with MetadataFilter.And, so its tree is
    // made of Invoke nodes and a constant-array Contains. The Azure compiler must
    // translate the whole of it server-side: a null (post-filter fallback) here would
    // mean the tenant top-k is drawn from every tenant's rows.

    [Fact]
    public void Azure_compiler_handles_And_composed_filters()
    {
        var combined = MetadataFilter
            .Where(m => m.Office == "Paris")
            .And(MetadataFilter.Where(m => m.ConfidentialityLevel == "Public"));

        var odata = AzureSearchFilterCompiler.TryCompile(combined);

        Assert.Equal("(office eq 'Paris' and confidentiality eq 'Public')", odata);
    }

    [Fact]
    public void Azure_compiler_handles_Or_composed_filters()
    {
        var either = MetadataFilter
            .Where(m => m.Office == "Paris")
            .Or(MetadataFilter.Where(m => m.Office == "London"));

        Assert.Equal("(office eq 'Paris' or office eq 'London')", AzureSearchFilterCompiler.TryCompile(either));
    }

    [Fact]
    public void Azure_compiler_emits_search_in_for_constant_array_contains()
    {
        var levels = new[] { "Public", "Internal" };
        var filter = MetadataFilter.Where(m => levels.Contains(m.ConfidentialityLevel));

        Assert.Equal("search.in(confidentiality, 'Public|Internal', '|')", AzureSearchFilterCompiler.TryCompile(filter));
    }

    [Fact]
    public void Azure_compiler_falls_back_to_an_or_chain_when_a_value_holds_the_delimiter()
    {
        var groups = new[] { "a|b", "c" };
        var filter = MetadataFilter.Where(m => groups.Contains(m.AccessGroup));

        Assert.Equal("(access_group eq 'a|b' or access_group eq 'c')", AzureSearchFilterCompiler.TryCompile(filter));
    }

    [Fact]
    public void Azure_compiler_maps_the_tenant_and_access_group_stamps()
    {
        var filter = MetadataFilter.Where(m => m.TenantId == "tenant-a" && m.AccessGroup == null);

        Assert.Equal("(tenant_id eq 'tenant-a' and access_group eq null)", AzureSearchFilterCompiler.TryCompile(filter));
    }

    [Fact]
    public void Azure_compiler_compiles_the_whole_retrieval_context_filter_server_side()
    {
        var ctx = AuthorizationFixtures.Context(tenant: "tenant-a", clearance: "Internal", office: "Paris", groups: ["hr", "finance"]);

        var odata = AzureSearchFilterCompiler.TryCompile(ctx.ToFilter());

        Assert.NotNull(odata);
        Assert.Contains("tenant_id eq 'tenant-a'", odata, StringComparison.Ordinal);
        Assert.Contains("search.in(confidentiality, 'Public|Internal', '|')", odata, StringComparison.Ordinal);
        Assert.Contains("office eq 'Paris'", odata, StringComparison.Ordinal);
        Assert.Contains("(access_group eq null or search.in(access_group, 'finance|hr', '|'))", odata, StringComparison.Ordinal);
        Assert.DoesNotContain("index_generation", odata, StringComparison.Ordinal);
    }

    [Fact]
    public void Azure_compiler_compiles_an_empty_group_set_to_access_group_eq_null()
    {
        var ctx = AuthorizationFixtures.Context(tenant: "tenant-b");

        var odata = AzureSearchFilterCompiler.TryCompile(ctx.ToFilter());

        Assert.NotNull(odata);
        Assert.EndsWith("and access_group eq null)", odata, StringComparison.Ordinal);
    }

    [Fact]
    public void Azure_compiler_refuses_fields_the_index_does_not_make_filterable()
    {
        // title is a searchable, not a filterable, field; index_generation is a stamp
        // that is never filtered on. Either one must fall back to the post-filter
        // instead of sending a $filter the service rejects.
        Assert.Null(AzureSearchFilterCompiler.TryCompile(MetadataFilter.Where(m => m.Title == "Vacation Policy")));
        Assert.Null(AzureSearchFilterCompiler.TryCompile(MetadataFilter.Where(m => m.IndexGeneration == "g-1")));
    }

    [Fact]
    public void Azure_compiler_splits_conjuncts_and_keeps_every_context_clause_server_side()
    {
        var ctx = AuthorizationFixtures.Context(tenant: "tenant-a", clearance: "Internal", groups: ["hr"]);
        var filter = ctx.ToFilter()
            .And(MetadataFilter.Where(m => m.Title == "Vacation Policy"))
            .And(MetadataFilter.Where(m => m.Department == "HR"));

        // The whole filter does not compile (title), but its conjuncts mostly do.
        Assert.Null(AzureSearchFilterCompiler.TryCompile(filter));
        var (odata, hasRemainder) = AzureSearchFilterCompiler.CompileConjuncts(filter);

        Assert.True(hasRemainder);
        Assert.NotNull(odata);
        Assert.Contains("tenant_id eq 'tenant-a'", odata, StringComparison.Ordinal);
        Assert.Contains("search.in(confidentiality, 'Public|Internal', '|')", odata, StringComparison.Ordinal);
        Assert.Contains("(access_group eq null or search.in(access_group, 'hr', '|'))", odata, StringComparison.Ordinal);
        Assert.Contains("department eq 'HR'", odata, StringComparison.Ordinal);
        Assert.DoesNotContain("title", odata, StringComparison.Ordinal);
    }

    [Fact]
    public void Azure_compiler_conjunct_split_of_a_compilable_filter_has_no_remainder()
    {
        var filter = MetadataFilter.Where(m => m.TenantId == "tenant-a" && m.Office == "Paris");

        Assert.Equal(("(tenant_id eq 'tenant-a' and office eq 'Paris')", false), AzureSearchFilterCompiler.CompileConjuncts(filter));
        Assert.Equal((null, true), AzureSearchFilterCompiler.CompileConjuncts(MetadataFilter.Where(m => m.Title == "x")));
    }

    [Fact]
    public void Azure_compiler_never_splits_a_disjunction()
    {
        // An Or with one uncompilable side cannot be narrowed server-side: dropping
        // that side would lose rows, so the whole Or is the remainder.
        var filter = MetadataFilter.Where(m => m.TenantId == "tenant-a")
            .And(MetadataFilter.Where(m => m.Office == "Paris" || m.Title == "x"));

        Assert.Equal(("tenant_id eq 'tenant-a'", true), AzureSearchFilterCompiler.CompileConjuncts(filter));
    }

    [Fact]
    public void Azure_compiler_escapes_single_quotes()
    {
        Assert.Equal("author eq 'O''Brien'", AzureSearchFilterCompiler.TryCompile(MetadataFilter.Where(m => m.Author == "O'Brien")));
    }

    // ----- Second edition: pgvector SQL compiler --------------------------

    private static readonly string[] InternalCeiling = ["Public", "Internal"];
    private static readonly string[] FinanceAndHr = ["finance", "hr"];
    // PostgresHybridRetriever ANDs the RetrievalContext filter into both legs of
    // its single SQL statement. There is no post-filter fallback in SQL, so an
    // unsupported node must throw (fail closed) rather than drop the clause.

    [Fact]
    public void Postgres_compiler_binds_every_value_as_a_parameter()
    {
        var filter = MetadataFilter.Where(m => m.Office == "Paris").And(MetadataFilter.Where(m => m.FiscalYear >= 2024));

        var sql = PostgresFilterCompiler.Compile(filter, new PostgresHybridOptions());

        Assert.Equal("(\"office\" = @f0 AND \"fiscal_year\" >= @f1)", sql.Sql);
        Assert.Equal(["f0", "f1"], sql.Parameters.Select(p => p.Key));
        Assert.Equal("Paris", sql.Parameters[0].Value);
        Assert.Equal(2024, sql.Parameters[1].Value);
    }

    [Fact]
    public void Postgres_compiler_compiles_the_whole_retrieval_context_filter()
    {
        var ctx = AuthorizationFixtures.Context(tenant: "tenant-a", clearance: "Internal", groups: ["hr", "finance"]);

        var sql = PostgresFilterCompiler.Compile(ctx.ToFilter(), new PostgresHybridOptions(), qualifier: "t");

        Assert.Contains("t.\"tenant_id\" = @f0", sql.Sql, StringComparison.Ordinal);
        Assert.Contains("t.\"confidentiality\" = ANY(@f1)", sql.Sql, StringComparison.Ordinal);
        Assert.Contains("(t.\"access_group\" IS NULL OR t.\"access_group\" = ANY(@f2))", sql.Sql, StringComparison.Ordinal);
        Assert.Equal("tenant-a", sql.Parameters[0].Value);
        Assert.Equal<object>(InternalCeiling, sql.Parameters[1].Value);
        Assert.Equal<object>(FinanceAndHr, sql.Parameters[2].Value);
    }

    [Fact]
    public void Postgres_compiler_maps_columns_through_the_options()
    {
        var options = new PostgresHybridOptions { TenantIdColumn = "owner_tenant" };

        var sql = PostgresFilterCompiler.Compile(MetadataFilter.Where(m => m.TenantId == "tenant-b"), options);

        Assert.Equal("\"owner_tenant\" = @f0", sql.Sql);
    }

    [Fact]
    public void Postgres_compiler_uses_null_safe_inequality()
    {
        // C# 'm.Author != "x"' is true for a null author; SQL '<>' would yield NULL.
        var sql = PostgresFilterCompiler.Compile(MetadataFilter.Where(m => m.Author != "x"), new PostgresHybridOptions());

        Assert.Equal("\"author\" IS DISTINCT FROM @f0", sql.Sql);
    }

    [Fact]
    public void Postgres_compiler_fails_closed_on_an_unsupported_node()
    {
        var filter = MetadataFilter.Where(m => m.Title.StartsWith("Q3", StringComparison.Ordinal));

        Assert.Throws<NotSupportedException>(() => PostgresFilterCompiler.Compile(filter, new PostgresHybridOptions()));
    }

    [Fact]
    public void Postgres_compiler_fails_closed_when_a_stamp_column_is_not_mapped()
    {
        var options = new PostgresHybridOptions { TenantIdColumn = null };

        Assert.Throws<NotSupportedException>(() =>
            PostgresFilterCompiler.Compile(MetadataFilter.Where(m => m.TenantId == "tenant-a"), options));
    }
}
