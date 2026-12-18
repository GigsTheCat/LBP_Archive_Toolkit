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
    public void SanitizeFts_PreservesApostrophes()
    {
        // Regression: ' was stripped by _ftsBadChars even though terms are wrapped in
        // double quotes, turning searches like O'Brien into "OBrien"* which failed to match.
        Assert.Equal("O'Brien", DatabaseQueryBuilder.SanitizeFts("O'Brien"));
        Assert.Equal("it's a test", DatabaseQueryBuilder.SanitizeFts("it's a test"));
    }

    [Fact]
    public void BuildLevelSearchQuery_ApostropheTerm_MatchesRowContainingApostrophe()
    {
        using var conn = CreateFtsConnection();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO slot (id, npHandle, name) VALUES (1, 'Builder', 'O''Brien''s Castle');
                INSERT INTO slot_fts (id, name, npHandle) VALUES (1, 'O''Brien''s Castle', 'Builder');
                """;
            cmd.ExecuteNonQuery();
        }

        var plan = BuildKeywordQuery(conn, "O'Brien", exact: false);
        Assert.Contains("\"O'Brien\"*", MatchTerm(plan));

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

    private static SqliteConnection CreatePlainConnection()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT);";
        cmd.ExecuteNonQuery();
        return conn;
    }

    [Fact]
    public void BuildLevelSearchQuery_NonFts_HashSearchWithoutHashColumn_MatchesNothingInsteadOfKeywordSearch()
    {
        using var conn = CreatePlainConnection();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO slot (id, npHandle, name) VALUES (1, 'Builder', 'Test Level 7');";
            cmd.ExecuteNonQuery();
        }

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.Equal("NULL", schema.ColHash);
        Assert.False(schema.HasFtsTable);

        // Regression: with ColHash == "NULL" the hash branch was skipped and execution
        // fell through to a keyword search for the hash text instead of matching nothing.
        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "Test Level", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: true,
            searchContributions: false, searchObjects: false, randomSingle: false);

        Assert.Contains("1=0", plan.Sql);
        Assert.DoesNotContain("Test Level", plan.Sql);

        using var execCmd = conn.CreateCommand();
        execCmd.CommandText = plan.Sql;
        foreach (var p in plan.Parameters)
            execCmd.Parameters.Add(p);

        int rowCount = 0;
        using (var reader = execCmd.ExecuteReader())
        {
            while (reader.Read()) rowCount++;
        }

        Assert.Equal(0, rowCount);
    }

    [Fact]
    public void BuildLevelSearchQuery_FtsWithTagsDb_HashSearchWithoutHashColumn_MatchesNothingInsteadOfKeywordSearch()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT);
                CREATE VIRTUAL TABLE slot_fts USING fts5(id UNINDEXED, name, npHandle);
                CREATE VIRTUAL TABLE slot_tags_fts USING fts5(tag);
                INSERT INTO slot (id, npHandle, name) VALUES (1, 'Builder', 'Test Level 7');
                INSERT INTO slot_fts (id, name, npHandle) VALUES (1, 'Test Level 7', 'Builder');
                INSERT INTO slot_tags_fts (rowid, tag) VALUES (1, 'MM_PICK');
                """;
            cmd.ExecuteNonQuery();
        }

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.Equal("NULL", schema.ColHash);
        Assert.True(schema.HasFtsTable);
        Assert.True(schema.HasTagsFtsTable);

        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "Test Level", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria { IsTeamPick = true },
            searchById: false, isHashSearch: true,
            searchContributions: false, searchObjects: false, randomSingle: false);

        Assert.Contains("1=0", plan.Sql);

        using var execCmd = conn.CreateCommand();
        execCmd.CommandText = plan.Sql;
        foreach (var p in plan.Parameters)
            execCmd.Parameters.Add(p);

        int rowCount = 0;
        using (var reader = execCmd.ExecuteReader())
        {
            while (reader.Read()) rowCount++;
        }

        Assert.Equal(0, rowCount);
    }

    private static int ExecuteRowCount(LevelSearchQueryPlan plan, SqliteConnection conn)
    {
        using var execCmd = conn.CreateCommand();
        execCmd.CommandText = plan.Sql;
        foreach (var p in plan.Parameters)
            execCmd.Parameters.Add(p);

        int rowCount = 0;
        using (var reader = execCmd.ExecuteReader())
        {
            while (reader.Read()) rowCount++;
        }
        return rowCount;
    }

    [Theory]
    [InlineData(false)] // mmpick column present
    [InlineData(true)]  // mmpick column absent
    public void BuildLevelSearchQuery_TagsFtsWithoutSlotFts_ReturnsOnlyTagMatches(bool omitMmPickColumn)
    {
        // slot_tags_fts exists but slot_fts does not, and there is no keyword:
        // label/tag/team-pick filtering must activate slot_tags_fts on its own
        // instead of silently ignoring the criteria.
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = omitMmPickColumn
                ? "CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, heartCount INTEGER);"
                : "CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, heartCount INTEGER, mmpick INTEGER);";
            cmd.CommandText += """
                CREATE VIRTUAL TABLE slot_tags_fts USING fts5(tag);
                INSERT INTO slot (id, npHandle, name, heartCount) VALUES
                    (1, 'A', 'Quick Level', 100),
                    (2, 'B', 'Other Level', 200),
                    (3, 'C', 'Team Pick Level', 300);
                INSERT INTO slot_tags_fts (rowid, tag) VALUES
                    (1, 'LBL_Quick TAG_Quick'),
                    (2, 'LBL_Other'),
                    (3, 'MM_PICK');
                """;
            if (!omitMmPickColumn)
                cmd.CommandText += " UPDATE slot SET mmpick = 1 WHERE id = 3;";
            cmd.ExecuteNonQuery();
        }

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.True(schema.HasTagsFtsTable);
        Assert.False(schema.HasFtsTable);

        var labelPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria { RequiredLabels = ["LABEL_Quick"] },
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false);

        Assert.Contains("INNER JOIN slot_tags_fts", labelPlan.Sql);
        Assert.DoesNotContain("slot_fts f", labelPlan.Sql); // slot_fts does not exist in this schema
        Assert.False(labelPlan.NeedsCSharpFiltering);
        Assert.Equal(1, ExecuteRowCount(labelPlan, conn));

        var tagPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria { RequiredTags = ["Quick"] },
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false);

        Assert.Contains("INNER JOIN slot_tags_fts", tagPlan.Sql);
        Assert.Contains("TAG_Quick", tagPlan.Parameters.Single(p => p.ParameterName == "@tagMatch").Value as string ?? "");
        Assert.False(tagPlan.NeedsCSharpFiltering);
        Assert.Equal(1, ExecuteRowCount(tagPlan, conn));

        var pickPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria { IsTeamPick = true },
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false);

        // No keyword, so IsTeamPick resolves through slot_tags_fts.
        Assert.Contains("INNER JOIN slot_tags_fts tf", pickPlan.Sql);
        Assert.Contains("MM_PICK", pickPlan.Parameters.Single(p => p.ParameterName == "@tagMatch").Value as string ?? "");
        Assert.False(pickPlan.NeedsCSharpFiltering);
        Assert.Equal(1, ExecuteRowCount(pickPlan, conn));

        conn.Dispose();
    }

    [Fact]
    public void BuildLevelSearchQuery_TeamPickWithKeyword_WithoutMmPickColumn_UsesTagFtsSubquery()
    {
        // ColMmPick == "NULL" plus a keyword: useFtsForTags is false, so IsTeamPick
        // previously fell through to no filtering at all. It must fall back to
        // slot_tags_fts like ExcludeTeamPick already does.
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, heartCount INTEGER);
                CREATE VIRTUAL TABLE slot_fts USING fts5(id UNINDEXED, name, npHandle);
                CREATE VIRTUAL TABLE slot_tags_fts USING fts5(tag);
                INSERT INTO slot (id, npHandle, name, heartCount) VALUES
                    (1, 'A', 'Pick Adventure', 100),
                    (2, 'B', 'Pick Puzzle', 200),
                    (3, 'C', 'Plain Adventure', 300);
                INSERT INTO slot_fts (id, name, npHandle) VALUES
                    (1, 'Pick Adventure', 'A'),
                    (2, 'Pick Puzzle', 'B'),
                    (3, 'Plain Adventure', 'C');
                INSERT INTO slot_tags_fts (rowid, tag) VALUES
                    (1, 'MM_PICK'),
                    (2, 'MM_PICK');
                """;
            cmd.ExecuteNonQuery();
        }

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.Equal("NULL", schema.ColMmPick);
        Assert.True(schema.HasFtsTable);
        Assert.True(schema.HasTagsFtsTable);

        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "Adventure", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria { IsTeamPick = true },
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false);

        Assert.Contains("slot_tags_fts", plan.Sql);
        Assert.DoesNotContain("IsTeamPick", plan.Sql);
        Assert.Equal(1, ExecuteRowCount(plan, conn)); // only id 1 ("Pick Adventure")

        conn.Dispose();
    }

    [Fact]
    public void BuildLevelSearchQuery_RandomSingleWithCSharpFiltering_OmitsSqlLimitButCapsParsedLimit()
    {
        using var conn = CreatePlainConnection();

        // Date filtering always needs C# filtering, so the randomSingle branch must
        // not bound the candidates in SQL; the 20,000 cap moves to ParsedLimit.
        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            new DatabaseSchemaInfo(), "", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria { PublishedBefore = new DateTime(2009, 1, 1) },
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: true);

        Assert.True(plan.NeedsCSharpFiltering);
        Assert.DoesNotContain("LIMIT", plan.Sql);
        Assert.Equal(20000, plan.ParsedLimit);

        // Plain randomSingle without C# filtering keeps the old behavior verbatim.
        var plainPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            new DatabaseSchemaInfo(), "", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: true);

        Assert.False(plainPlan.NeedsCSharpFiltering);
        Assert.Contains("ORDER BY RANDOM() LIMIT 1", plainPlan.Sql);
        Assert.Contains("LIMIT 20000", plainPlan.Sql);

        // Random ID search with C# filtering caps the candidate pool at one row.
        var idPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            new DatabaseSchemaInfo(), "1", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria { PublishedBefore = new DateTime(2009, 1, 1) },
            searchById: true, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: true);

        Assert.True(idPlan.NeedsCSharpFiltering);
        Assert.DoesNotContain("LIMIT", idPlan.Sql);
        Assert.Equal(1, idPlan.ParsedLimit);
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

    [Fact]
    public void BuildLevelSearchQuery_SearchByCreator_MatchesNpHandleDirectlyWithoutFts()
    {
        using var conn = CreateFtsConnection();

        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema: new DatabaseSchemaInfo(),
            keyword: "  CreatorAlpha  ",
            exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false,
            searchByCreator: true);

        // Strict handle equality replaces the FTS keyword search entirely.
        Assert.Contains("npHandle = @creatorHandle COLLATE NOCASE", plan.Sql);
        Assert.DoesNotContain("slot_fts f", plan.Sql);
        Assert.DoesNotContain("ORDER BY f.rank", plan.Sql);
        Assert.Equal("CreatorAlpha", plan.Parameters.Single(p => p.ParameterName == "@creatorHandle").Value as string);

        // Blank keyword emits 1=0 instead of falling back to a text search.
        var blankPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema: new DatabaseSchemaInfo(),
            keyword: "   ",
            exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false,
            searchByCreator: true);

        Assert.DoesNotContain("@creatorHandle", string.Join(",", blankPlan.Parameters.Select(p => p.ParameterName)));
        Assert.DoesNotContain("slot_fts f", blankPlan.Sql);
        Assert.DoesNotContain("MATCH", blankPlan.Sql);
    }

    [Fact]
    public void BuildLevelSearchQuery_SearchByCreator_CombinesWithAdvancedFiltersAndRandomSingle()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, heartCount INTEGER, mmpick INTEGER);
                CREATE VIRTUAL TABLE slot_fts USING fts5(id UNINDEXED, name, npHandle);
                INSERT INTO slot (id, npHandle, name, heartCount, mmpick) VALUES
                    (1, 'CreatorAlpha', 'Team Pick Level', 300, 1),
                    (2, 'CreatorAlpha', 'Plain Level', 200, 0),
                    (3, 'CreatorBeta', 'Rival Title', 100, 0);
                INSERT INTO slot_fts (id, name, npHandle) VALUES
                    (1, 'Team Pick Level', 'CreatorAlpha'),
                    (2, 'Plain Level', 'CreatorAlpha'),
                    (3, 'Rival Title', 'CreatorBeta');
                """;
            cmd.ExecuteNonQuery();
        }

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.True(schema.HasFtsTable);

        // The randomSingle branch must not order by f.rank when searchByCreator is active.
        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "CreatorAlpha", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: "500",
            advanced: new AdvancedSearchCriteria { IsTeamPick = true },
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: true,
            searchByCreator: true);

        // slot_fts is used as an inverted-index pre-filter on npHandle, joined via the
        // column-restricted MATCH, while ordering still comes from heartCount.
        Assert.Contains("INNER JOIN slot_fts f ON s.id = f.id", plan.Sql);
        Assert.Contains("slot_fts MATCH @matchCreator", plan.Sql);
        Assert.Equal("{npHandle} : (\"CreatorAlpha\")", plan.Parameters.Single(p => p.ParameterName == "@matchCreator").Value as string);
        Assert.Contains("s.npHandle = @creatorHandle COLLATE NOCASE", plan.Sql);
        Assert.Contains("mmpick = 1", plan.Sql);
        Assert.DoesNotContain("ORDER BY f.rank", plan.Sql);
        Assert.Contains("ORDER BY s.heartCount DESC LIMIT 20000", plan.Sql);
        Assert.Contains("ORDER BY RANDOM() LIMIT 1", plan.Sql);

        // Execute the plan to confirm it returns only the team-pick level authored by CreatorAlpha.
        using var execCmd = conn.CreateCommand();
        execCmd.CommandText = plan.Sql;
        foreach (var p in plan.Parameters)
            execCmd.Parameters.Add(p);

        long returnedId = -1;
        using (var reader = execCmd.ExecuteReader())
        {
            while (reader.Read()) returnedId = reader.GetInt64(0);
        }
        Assert.Equal(1, returnedId);

        conn.Dispose();
    }

    [Theory]
    [InlineData("O'Brien")]
    [InlineData("cool_player-99")]
    public void BuildLevelSearchQuery_SearchByCreator_ResolvedFtsSchema_UsesFtsPreFilter(string handle)
    {
        using var conn = CreateFtsConnection();

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.True(schema.HasFtsTable);

        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, handle, exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false,
            searchByCreator: true);

        // slot_fts acts only as an inverted-index pre-filter on the npHandle column;
        // the exact NOCASE equality stays the authority and ordering ignores f.rank.
        Assert.Contains("INNER JOIN slot_fts f ON s.id = f.id", plan.Sql);
        Assert.Contains("slot_fts MATCH @matchCreator", plan.Sql);
        Assert.Contains("s.npHandle = @creatorHandle COLLATE NOCASE", plan.Sql);
        Assert.DoesNotContain("ORDER BY f.rank", plan.Sql);
        Assert.Equal(handle, plan.Parameters.Single(p => p.ParameterName == "@creatorHandle").Value as string);
    }

    [Fact]
    public void BuildLevelSearchQuery_SearchByCreator_PunctuationOnlyHandle_FallsBackWithoutFts()
    {
        using var conn = CreateFtsConnection();

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.True(schema.HasFtsTable);

        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "---", exact: false, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false,
            searchByCreator: true);

        // A zero-token MATCH would always return 0 rows, so fall back to plain equality.
        Assert.DoesNotContain("slot_fts f", plan.Sql);
        Assert.DoesNotContain("MATCH", plan.Sql);
        Assert.Contains("npHandle = @creatorHandle COLLATE NOCASE", plan.Sql);
        Assert.Equal("---", plan.Parameters.Single(p => p.ParameterName == "@creatorHandle").Value as string);
    }

    private static long SingleMatchedId(LevelSearchQueryPlan plan, SqliteConnection conn)
    {
        using var execCmd = conn.CreateCommand();
        execCmd.CommandText = plan.Sql;
        foreach (var p in plan.Parameters)
            execCmd.Parameters.Add(p);

        long id = -1;
        bool seenSecond = false;
        using (var reader = execCmd.ExecuteReader())
        {
            while (reader.Read())
            {
                if (id != -1) seenSecond = true;
                id = reader.GetInt64(0);
            }
        }

        Assert.False(seenSecond); // exactly one row must match
        return id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildLevelSearchQuery_NonFtsSearchCondition_EscapesLikeWildcards(bool exact)
    {
        // Without slot_fts the keyword search uses raw LIKE columns; '_' and '%' in the
        // keyword must match literally instead of acting as single-character/any wildcards.
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, description TEXT);
                INSERT INTO slot (id, npHandle, name, description) VALUES
                    (1, 'user_1', 'user_1 Level', 'built by user_1'),
                    (2, 'userA1', 'userA1 Level', 'built by userA1'),
                    (3, 'creator', '100% Done', 'a percent level'),
                    (4, 'creator', '1000 Done', 'a thousand level');
                """;
            cmd.ExecuteNonQuery();
        }

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.False(schema.HasFtsTable);
        Assert.Equal("description", schema.ColDesc);

        var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "user_1", exact: exact, searchDesc: true,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false);

        // Only the literal 'user_1' slot matches; an unescaped '_' would also match 'userA1'.
        Assert.Equal(1, SingleMatchedId(plan, conn));

        var percentPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "100%", exact: exact, searchDesc: true,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: false, randomSingle: false);

        // Only the literal '100% Done' slot matches; an unescaped '%' would also match '1000 Done'.
        Assert.Equal(3, SingleMatchedId(percentPlan, conn));

        conn.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildLevelSearchQuery_NonFtsContributorSearch_EscapesLikeWildcards(bool exact)
    {
        // level_contributors / object_contributors without their FTS tables fall back to
        // LIKE subqueries; wildcards in the keyword must match literally.
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE slot (id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT);
                CREATE TABLE level_contributors (slot_id INTEGER, npHandle TEXT);
                CREATE TABLE object_contributors (slot_id INTEGER, npHandle TEXT);
                INSERT INTO slot (id, npHandle, name) VALUES (1, 'Creator', 'Contrib Level'), (2, 'Other', 'Other Level');
                INSERT INTO level_contributors VALUES (1, 'user_1'), (2, 'userA1');
                INSERT INTO object_contributors VALUES (1, '100%'), (2, '1000');
                """;
            cmd.ExecuteNonQuery();
        }

        var schema = new DatabaseSchemaInfo();
        schema.Resolve(conn);
        Assert.True(schema.HasContribsTable);
        Assert.False(schema.HasContribFtsTable);
        Assert.True(schema.HasObjectContribsTable);
        Assert.False(schema.HasObjectContribFtsTable);

        var contribPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "user_1", exact: exact, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: true, searchObjects: false, randomSingle: false);

        Assert.Contains("level_contributors", contribPlan.Sql);
        Assert.Contains("ESCAPE", contribPlan.Sql);
        Assert.Equal(1, SingleMatchedId(contribPlan, conn));

        var objectPlan = DatabaseQueryBuilder.BuildLevelSearchQuery(
            schema, "100%", exact: exact, searchDesc: false,
            gameFilter: 0, genreFilter: null, limitFilter: null,
            advanced: new AdvancedSearchCriteria(),
            searchById: false, isHashSearch: false,
            searchContributions: false, searchObjects: true, randomSingle: false);

        Assert.Contains("object_contributors", objectPlan.Sql);
        Assert.Contains("ESCAPE", objectPlan.Sql);
        Assert.Equal(1, SingleMatchedId(objectPlan, conn));

        conn.Dispose();
    }

    [Fact]
    public void EscapeLike_EscapesBackslashPercentAndUnderscore()
    {
        Assert.Equal(@"a\\b\%c\_d", DatabaseQueryBuilder.EscapeLike(@"a\b%c_d"));
    }
}