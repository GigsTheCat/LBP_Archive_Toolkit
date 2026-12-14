using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

public class DatabaseQueryBuilderFtsTests
{
    private static SqliteConnection CreateFtsConnection()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE slot (
                id INTEGER PRIMARY KEY,
                npHandle TEXT,
                name TEXT
            );
            CREATE VIRTUAL TABLE slot_fts USING fts5(id UNINDEXED, name, npHandle);
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }

    private static LevelSearchQueryPlan BuildKeywordQuery(SqliteConnection conn, string keyword, bool exact)
    {
        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.True(schema.HasFtsTable);

        return DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, keyword, exact, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false);
    }

    // The MATCH parameter wraps the term in a column filter: {name npHandle} : (<term>)
    private static string MatchTerm(LevelSearchQueryPlan plan) =>
        plan.Parameters.Single(p => p.ParameterName == "@match").Value as string ?? "";

    [Fact]
    public void BuildLevelSearchQuery_TokenWithOnlyStrippedCharacters_IsSkipped()
    {
        using var conn = CreateFtsConnection();

        // Regression: a token like "***" (all FTS-bad characters) sanitizes to an
        // empty term, and "\"\"*" AND "jump"* matched zero rows, killing the whole
        // search even though other tokens were valid.
        var plan = BuildKeywordQuery(conn, "jump *** moon", exact: false);

        Assert.Equal("{name npHandle} : (\"jump\"* AND \"moon\"*)", MatchTerm(plan));
    }

    [Fact]
    public void BuildLevelSearchQuery_AllTokensStripped_FallsBackToNoMatchTerm()
    {
        using var conn = CreateFtsConnection();

        var plan = BuildKeywordQuery(conn, "*** +++", exact: false);

        // Guard: never emit an empty/invalid MATCH expression; this term is
        // valid FTS5 syntax yet matches no rows, so the query still executes.
        Assert.Equal("{name npHandle} : (\"\"*)", MatchTerm(plan));
    }

    [Fact]
    public void BuildLevelSearchQuery_StrippedTokenDoesNotBreakExecution()
    {
        using var conn = CreateFtsConnection();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO slot (id, npHandle, name) VALUES (1, 'Creator', 'Jumping Course');
                INSERT INTO slot_fts (id, name, npHandle) VALUES (1, 'Jumping Course', 'Creator');
                """;
            cmd.ExecuteNonQuery();
        }

        var plan = BuildKeywordQuery(conn, "jumping ***", exact: false);
        Assert.Equal("{name npHandle} : (\"jumping\"*)", MatchTerm(plan));

        using var execCmd = conn.CreateCommand();
        execCmd.CommandText = plan.Sql;
        foreach (var p in plan.Parameters)
            execCmd.Parameters.Add(p);

        int rowCount = 0;
        using (var reader = execCmd.ExecuteReader())
        {
            while (reader.Read()) rowCount++;
        }

        Assert.Equal(1, rowCount);
    }
}