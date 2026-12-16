using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

public class DatabaseServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public DatabaseServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_DbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_dry.db");
        CreateTestDatabase(_dbPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static void CreateTestDatabase(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE slot (
                id INTEGER PRIMARY KEY,
                npHandle TEXT,
                name TEXT,
                gameVersion INTEGER,
                timestamp INTEGER,
                description TEXT,
                playCount INTEGER,
                completionCount INTEGER,
                heartCount INTEGER,
                yayCount INTEGER,
                genre INTEGER,
                rootLevel TEXT,
                icon TEXT,
                mmpick INTEGER,
                initiallyLocked INTEGER,
                isSubLevel INTEGER,
                shareable INTEGER,
                authorLabels BLOB,
                labels BLOB,
                tags BLOB
            );

            CREATE VIRTUAL TABLE slot_fts USING fts5(id UNINDEXED, name, npHandle, description);
            CREATE TABLE level_contributors (slot_id INTEGER, npHandle TEXT);
            CREATE TABLE object_origins (slot_id INTEGER, origin_slot_id INTEGER, object_count INTEGER);
            CREATE TABLE user (
                npHandle TEXT PRIMARY KEY,
                icon TEXT,
                heartCount INTEGER,
                lbp1UsedSlots INTEGER,
                lbp2UsedSlots INTEGER,
                lbp3UsedSlots INTEGER
            );
            """;
        cmd.ExecuteNonQuery();

        using var tx = conn.BeginTransaction();
        using var insSlot = conn.CreateCommand();
        insSlot.Transaction = tx;
        insSlot.CommandText = """
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, playCount, completionCount, heartCount, yayCount, genre, rootLevel, icon, mmpick, initiallyLocked, isSubLevel, shareable)
            VALUES (@id, @np, @name, @game, @ts, @desc, @plays, @clears, @hearts, @yays, @genre, @hash, @icon, @mm, @locked, @sub, @share);
            """;

        using var insFts = conn.CreateCommand();
        insFts.Transaction = tx;
        insFts.CommandText = "INSERT INTO slot_fts (id, name, npHandle, description) VALUES (@id, @name, @np, @desc);";

        for (long i = 1; i <= 600; i++)
        {
            string creator = i % 2 == 0 ? "CreatorAlpha" : "CreatorBeta";
            string name = i == 1 ? "Bionic Platformer Adventure" : $"Test Level {i}";
            string desc = i == 2 ? "Secret keyword: pineapple" : $"Description {i}";
            int game = (int)(i % 3);
            string hash = $"{i:x40}";
            int hearts = (int)(1000 - i);
            int plays = (int)(2000 + i);
            int mm = i == 1 ? 1 : 0;

            insSlot.Parameters.Clear();
            insSlot.Parameters.AddWithValue("@id", i);
            insSlot.Parameters.AddWithValue("@np", creator);
            insSlot.Parameters.AddWithValue("@name", name);
            insSlot.Parameters.AddWithValue("@game", game);
            insSlot.Parameters.AddWithValue("@ts", 1700000000L + i);
            insSlot.Parameters.AddWithValue("@desc", desc);
            insSlot.Parameters.AddWithValue("@plays", plays);
            insSlot.Parameters.AddWithValue("@clears", 100);
            insSlot.Parameters.AddWithValue("@hearts", hearts);
            insSlot.Parameters.AddWithValue("@yays", 50);
            insSlot.Parameters.AddWithValue("@genre", 1);
            insSlot.Parameters.AddWithValue("@hash", hash);
            insSlot.Parameters.AddWithValue("@icon", "01020304");
            insSlot.Parameters.AddWithValue("@mm", mm);
            insSlot.Parameters.AddWithValue("@locked", i == 3 ? 1 : 0);
            insSlot.Parameters.AddWithValue("@sub", 0);
            insSlot.Parameters.AddWithValue("@share", 1);
            insSlot.ExecuteNonQuery();

            insFts.Parameters.Clear();
            insFts.Parameters.AddWithValue("@id", i);
            insFts.Parameters.AddWithValue("@name", name);
            insFts.Parameters.AddWithValue("@np", creator);
            insFts.Parameters.AddWithValue("@desc", desc);
            insFts.ExecuteNonQuery();
        }

        using var extra = conn.CreateCommand();
        extra.Transaction = tx;
        extra.CommandText = """
            INSERT INTO level_contributors VALUES (1, 'HelperOne'), (1, 'HelperTwo');
            INSERT INTO object_origins VALUES (2, 1, 5);
            INSERT INTO user VALUES ('CreatorAlpha', '01020304', 5000, 10, 20, 30);
            INSERT INTO user VALUES ('CreatorBeta', '01020304', 1000, 1, 2, 3);
            """;
        extra.ExecuteNonQuery();

        tx.Commit();
    }

    [Fact]
    public async Task SchemaFlagsAndFeatureDetection_ReflectTestDatabase()
    {
        using var db = new DatabaseService(_dbPath);

        Assert.True(db.HasContributorsTable);
        Assert.True(db.HasCompletionData);
        Assert.True(db.HasExtendedSlotProperties);
        Assert.True(db.HasCommunityLabels);
    }

    [Fact]
    public async Task GetLevelsByIdsAsync_HandlesBatchesOver500AndPreservesExpectedIds()
    {
        using var db = new DatabaseService(_dbPath);

        Assert.Empty(await db.GetLevelsByIdsAsync(Array.Empty<long>()));

        var requestedIds = Enumerable.Range(1, 550).Select(x => (long)x).Append(999999L).ToList();
        var map = await db.GetLevelsByIdsAsync(requestedIds);

        Assert.Equal(550, map.Count);
        Assert.Equal("Bionic Platformer Adventure", map[1].LevelName);
        Assert.Equal("LBP2", map[1].Game);
        Assert.True(map[1].IsMmPick);
        Assert.True(map[3].IsLocked);
        Assert.False(map.ContainsKey(999999L));
    }

    [Fact]
    public async Task SearchLevelsAsync_SupportsFtsHashIdAndAdvancedFilters()
    {
        using var db = new DatabaseService(_dbPath);

        // FTS keyword + special FTS characters sanitization
        var ftsResults = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            "Bionic (Adventure)*", exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria()))
        {
            ftsResults.Add(lvl);
        }
        Assert.Single(ftsResults);
        Assert.Equal(1, ftsResults[0].Id);

        // Description search
        var descResults = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            "pineapple", exact: false, searchDesc: true, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria()))
        {
            descResults.Add(lvl);
        }
        Assert.Single(descResults);
        Assert.Equal(2, descResults[0].Id);

        // Hash search
        string targetHash = $"{42L:x40}";
        var hashResults = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            targetHash, exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria(), searchByHash: true))
        {
            hashResults.Add(lvl);
        }
        Assert.Single(hashResults);
        Assert.Equal(42, hashResults[0].Id);

        // Deferred detail loading
        await db.FetchLevelDetailsAsync(hashResults[0], includeObjectOrigin: true);
        Assert.Equal(targetHash, hashResults[0].Hash);
        Assert.Equal("Description 42", hashResults[0].Description);
        Assert.False(hashResults[0].IsObjectOrigin);
    }

    [Fact]
    public async Task SearchLevelsAsync_IdSearch_DoesNotFallBackToTextSearch()
    {
        using var db = new DatabaseService(_dbPath);

        // Valid numeric ID search returns the matching level.
        var idResults = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            "2", exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria(), searchById: true))
        {
            idResults.Add(lvl);
        }
        Assert.Single(idResults);
        Assert.Equal(2, idResults[0].Id);

        // Non-numeric input in Level ID mode must not fall back to a normal search.
        var invalidResults = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            "Bionic", exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria(), searchById: true))
        {
            invalidResults.Add(lvl);
        }
        Assert.Empty(invalidResults);

        // Blank input in Level ID mode matches nothing instead of loading every level.
        var blankResults = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            "", exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria(), searchById: true))
        {
            blankResults.Add(lvl);
        }
        Assert.Empty(blankResults);
    }

    [Fact]
    public async Task SearchLevelsAsync_DateFilters_ExcludeNullAndUnparseableTimestamps()
    {
        using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // Timestamp out of the DateTimeOffset range makes FormatDate throw and return "Unknown".
            cmd.CommandText = """
                INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, rootLevel, icon)
                VALUES (901, 'CreatorAlpha', 'Null Date Level', 0, NULL, 'Null timestamp row', '0901', '01020304');
                INSERT INTO slot_fts (id, name, npHandle, description) VALUES (901, 'Null Date Level', 'CreatorAlpha', 'Null timestamp row');
                INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, rootLevel, icon)
                VALUES (902, 'CreatorAlpha', 'Broken Date Level', 0, 9223372036854775807, 'Unparseable timestamp row', '0902', '01020304');
                INSERT INTO slot_fts (id, name, npHandle, description) VALUES (902, 'Broken Date Level', 'CreatorAlpha', 'Unparseable timestamp row');
                """;
            cmd.ExecuteNonQuery();
        }

        using var db = new DatabaseService(_dbPath);

        var dateCriteria = new[]
        {
            new AdvancedSearchCriteria { PublishedAfter = new DateTime(2000, 1, 1) },
            new AdvancedSearchCriteria { PublishedBefore = new DateTime(2100, 1, 1) },
        };

        foreach (var criteria in dateCriteria)
        {
            // Regression: rows with a NULL or unparseable timestamp used to slip through
            // the date filter instead of being excluded.
            foreach (string keyword in new[] { "Null Date", "Broken Date" })
            {
                var results = new List<LevelItem>();
                await foreach (var lvl in db.SearchLevelsAsync(
                    keyword, exact: false, searchDesc: false, gameFilter: 0,
                    genreFilter: "All Genres", limitFilter: "100",
                    new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
                    criteria))
                {
                    results.Add(lvl);
                }
                Assert.Empty(results);
            }

            // Sanity: rows with a valid timestamp still match (level 2 has ts 1700000002 → Nov 2023).
            var valid = new List<LevelItem>();
            await foreach (var lvl in db.SearchLevelsAsync(
                "pineapple", exact: false, searchDesc: true, gameFilter: 0,
                genreFilter: "All Genres", limitFilter: "100",
                new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
                criteria))
            {
                valid.Add(lvl);
            }
            Assert.Single(valid);
            Assert.Equal(2, valid[0].Id);
        }
    }

    [Fact]
    public async Task SearchLevelsAsync_RandomSingleWithCSharpFiltering_DoesNotCutCandidatesAtSqlLimit()
    {
        using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            conn.Open();
            using var tx = conn.BeginTransaction();

            using var insSlot = conn.CreateCommand();
            insSlot.Transaction = tx;
            insSlot.CommandText = "INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, heartCount, mmpick) VALUES (@id, 'CreatorAlpha', @name, 0, @ts, @hearts, @mm);";
            using var insFts = conn.CreateCommand();
            insFts.Transaction = tx;
            insFts.CommandText = "INSERT INTO slot_fts (id, name, npHandle) VALUES (@id, @name, 'CreatorAlpha');";

            // 20,005 recent high-heart rows that fail a PublishedBefore date filter in C#,
            // plus 3 matching old rows far below them in hearts order. The old SQL-side
            // LIMIT 20000 would have discarded every match before C# filtering ran.
            // Timestamps are Unix seconds; 1104537600 is 2005-01-01, before the 2010 cutoff.
            insSlot.Parameters.AddWithValue("@id", 30000L);
            insSlot.Parameters.AddWithValue("@name", "Old Random Match");
            insSlot.Parameters.AddWithValue("@ts", 1104537600L);
            insSlot.Parameters.AddWithValue("@hearts", 1);
            insSlot.Parameters.AddWithValue("@mm", 0);
            insSlot.ExecuteNonQuery();

            insFts.Parameters.AddWithValue("@id", 30000L);
            insFts.Parameters.AddWithValue("@name", "Old Random Match");
            insFts.ExecuteNonQuery();

            insSlot.Parameters.Clear();
            insFts.Parameters.Clear();
            insSlot.Parameters.AddWithValue("@id", 30001L);
            insSlot.Parameters.AddWithValue("@name", "Old Random Exclude");
            insSlot.Parameters.AddWithValue("@ts", 1104537600L);
            insSlot.Parameters.AddWithValue("@hearts", 1);
            insSlot.Parameters.AddWithValue("@mm", 1);
            insSlot.ExecuteNonQuery();

            insFts.Parameters.AddWithValue("@id", 30001L);
            insFts.Parameters.AddWithValue("@name", "Old Random Exclude");
            insFts.ExecuteNonQuery();

            for (int i = 0; i < 20005; i++)
            {
                long id = 40000L + i;

                insSlot.Parameters.Clear();
                insSlot.Parameters.AddWithValue("@id", id);
                insSlot.Parameters.AddWithValue("@name", $"Recent Random {i}");
                insSlot.Parameters.AddWithValue("@ts", 1700000000L + i);
                insSlot.Parameters.AddWithValue("@hearts", 50000 - i);
                insSlot.Parameters.AddWithValue("@mm", i == 0 ? 1 : 0);
                insSlot.ExecuteNonQuery();

                insFts.Parameters.Clear();
                insFts.Parameters.AddWithValue("@id", id);
                insFts.Parameters.AddWithValue("@name", $"Recent Random {i}");
                insFts.ExecuteNonQuery();
            }

            tx.Commit();
        }

        using var db = new DatabaseService(_dbPath);

        // Regression: "Surprise Me!" with a C# filter used to wrap LIMIT 20000 in SQL,
        // so a match past row 20,000 was cut off before PassesCSharpFilters ran and the
        // search falsely reported no results. ExcludeTeamPick (the row-20,005 team pick)
        // must survive as one of the random survivors.
        var results = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            "", exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria
            {
                PublishedBefore = new DateTime(2010, 1, 1),
                ExcludeTeamPick = true,
            },
            randomSingle: true))
        {
            results.Add(lvl);
        }

        Assert.NotEmpty(results);
        Assert.All(results, lvl =>
        {
            Assert.NotEqual(30001L, lvl.Id);
            DateTime parsed = DateTime.Parse(lvl.Date ?? "Unknown");
            Assert.True(parsed < new DateTime(2010, 1, 1), $"Row {lvl.Id} failed the PublishedBefore filter.");
        });
    }

    [Fact]
    public async Task SearchUsersAsync_ExactMatch_ReturnsOnlyExactHandle()
    {
        using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // Impostors that would win a LIKE '%keyword%' exact lookup because of their heartCount.
            cmd.CommandText = """
                INSERT INTO user VALUES ('xCreatorBeta', '01020304', 9000, 0, 0, 0);
                INSERT INTO user VALUES ('CreatorBetaFan', '01020304', 9500, 0, 0, 0);
                """;
            cmd.ExecuteNonQuery();
        }

        using var db = new DatabaseService(_dbPath);

        var exact = await db.SearchUsersAsync("CreatorBeta", exact: true, "1");
        var user = Assert.Single(exact);
        Assert.Equal("CreatorBeta", user.NpHandle);

        // Exact matching is case-insensitive.
        var caseInsensitive = await db.SearchUsersAsync("creatorBETA", exact: true, "1");
        Assert.Equal("CreatorBeta", Assert.Single(caseInsensitive).NpHandle);

        // Non-existent handles return nothing instead of substring matches.
        Assert.Empty(await db.SearchUsersAsync("no_such_handle", exact: true, "1"));
    }

    [Fact]
    public async Task UserContributorAndAutocompleteQueries_ReturnExpectedData()
    {
        using var db = new DatabaseService(_dbPath);

        var users = await db.SearchUsersAsync("Creator", exact: false, "10");
        Assert.Equal(2, users.Count);
        Assert.Equal("CreatorAlpha", users[0].NpHandle);

        var contributors = await db.GetContributorsAsync(1);
        Assert.Equal(["HelperOne", "HelperTwo"], contributors);

        var usages = await db.GetLevelsUsingObjectsFromAsync(1);
        Assert.Single(usages);
        Assert.Equal(2, usages[0].id);

        var origins = await db.GetObjectOriginsAsync(2);
        Assert.Single(origins);
        Assert.Equal(1, origins[0].id);

        var suggestions = new List<DatabaseService.AutoCompleteResult>();
        await db.GetAutocompleteSuggestionsAsync("Bion", isUserSearch: false, suggestions);
        Assert.Single(suggestions);
        Assert.Equal("1", suggestions[0].QueryText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAutocompleteSuggestionsAsync_MissingOrEmptyDatabase_ReturnsEmptyWithoutThrowing(bool isUserSearch)
    {
        // Nonexistent database file must return silently instead of throwing.
        using (var db = new DatabaseService(Path.Combine(_tempDir, "missing.db")))
        {
            var buffer = new List<DatabaseService.AutoCompleteResult>
            {
                new("stale suggestion", "stale", isUserSearch ? 1 : 4)
            };
            await db.GetAutocompleteSuggestionsAsync("Bio", isUserSearch, buffer);
            Assert.Empty(buffer);
        }

        // Empty-path configuration must also return silently.
        using (var db = new DatabaseService(""))
        {
            var buffer = new List<DatabaseService.AutoCompleteResult>
            {
                new("stale suggestion", "stale", isUserSearch ? 1 : 4)
            };
            await db.GetAutocompleteSuggestionsAsync("Bio", isUserSearch, buffer);
            Assert.Empty(buffer);
        }
    }

    [Fact]
    public async Task GetAutocompleteSuggestionsAsync_UserSearch_EscapesLikeWildcards()
    {
        using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
 INSERT INTO user VALUES ('A%B', '01020304', 100, 0, 0, 0);
 INSERT INTO user VALUES ('AXXB', '01020304', 99, 0, 0, 0);
 INSERT INTO user VALUES ('S_per', '01020304', 98, 0, 0, 0);
 INSERT INTO user VALUES ('S1per', '01020304', 97, 0, 0, 0);
""";
            cmd.ExecuteNonQuery();
        }

        using var db = new DatabaseService(_dbPath);

        // A literal '%' in the prefix must not act as a wildcard: only handles starting
        // with the literal text 'A%B' match, not 'AXXB' (which an unescaped 'A%B%' would).
        var percentResults = new List<DatabaseService.AutoCompleteResult>();
        await db.GetAutocompleteSuggestionsAsync("A%B", isUserSearch: true, percentResults);
        var percentUser = Assert.Single(percentResults);
        Assert.Equal("A%B", percentUser.QueryText);

        // Same for a literal '_': only 'S_per' matches, not 'S1per' (unescaped 'S_p%'
        // would treat '_' as a single-character wildcard).
        var underscoreResults = new List<DatabaseService.AutoCompleteResult>();
        await db.GetAutocompleteSuggestionsAsync("S_p", isUserSearch: true, underscoreResults);
        var underscoreUser = Assert.Single(underscoreResults);
        Assert.Equal("S_per", underscoreUser.QueryText);

        // Wildcard + literal prefix: 'A%' matches only handles starting with literal 'A%'.
        var mixedResults = new List<DatabaseService.AutoCompleteResult>();
        await db.GetAutocompleteSuggestionsAsync("A%", isUserSearch: true, mixedResults);
        var mixedUser = Assert.Single(mixedResults);
        Assert.Equal("A%B", mixedUser.QueryText);
    }

    [Fact]
    public async Task GetAutocompleteSuggestionsAsync_FtsPunctuationOnlyPrefix_ReturnsEmptyWithoutThrowing()
    {
        using var db = new DatabaseService(_dbPath);

        // A prefix whose FTS-sanitized form is empty must not build a meaningful MATCH
        // pattern; it should return nothing rather than throwing.
        var buffer = new List<DatabaseService.AutoCompleteResult>();
        await db.GetAutocompleteSuggestionsAsync("*#", isUserSearch: false, buffer);
        Assert.Empty(buffer);
    }
}
