using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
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
            -- Level whose name matches CreatorAlpha's handle but is authored by someone else.
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, rootLevel, icon)
            VALUES (601, 'ImpostorCreator', 'CreatorAlpha', 0, 1700000010, 'Handle-named level by another author', '0601', '01020304');
            INSERT INTO slot_fts (id, name, npHandle, description) VALUES (601, 'CreatorAlpha', 'ImpostorCreator', 'Handle-named level by another author');
            -- A different creator whose handle shares the CreatorAlpha prefix.
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, rootLevel, icon)
            VALUES (602, 'CreatorAlpha2', 'Alpha Lookalike', 0, 1700000011, 'Prefix-sharing creator level', '0602', '01020304');
            INSERT INTO slot_fts (id, name, npHandle, description) VALUES (602, 'Alpha Lookalike', 'CreatorAlpha2', 'Prefix-sharing creator level');
            """;
        extra.ExecuteNonQuery();

        tx.Commit();
    }

    private void InsertTestLevel(long id, string name, object timestamp)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using var insSlot = conn.CreateCommand();
        insSlot.CommandText = """
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, rootLevel, icon)
            VALUES (@id, 'CreatorAlpha', @name, 0, @ts, @name, @hash, '01020304');
            """;
        insSlot.Parameters.AddWithValue("@id", id);
        insSlot.Parameters.AddWithValue("@name", name);
        insSlot.Parameters.AddWithValue("@ts", timestamp);
        insSlot.Parameters.AddWithValue("@hash", $"{id:x40}");
        insSlot.ExecuteNonQuery();

        using var insFts = conn.CreateCommand();
        insFts.CommandText = "INSERT INTO slot_fts (id, name, npHandle, description) VALUES (@id, @name, 'CreatorAlpha', @name);";
        insFts.Parameters.AddWithValue("@id", id);
        insFts.Parameters.AddWithValue("@name", name);
        insFts.ExecuteNonQuery();
    }

    private async Task<List<LevelItem>> SearchAsync(DatabaseService db, string keyword, AdvancedSearchCriteria criteria)
    {
        var results = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            keyword, exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "100",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(), criteria))
        {
            results.Add(lvl);
        }
        return results;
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
    public async Task GetLevelsByIdsAsync_DateFormatting_UsesUtcDayBucket()
    {
        // 2023-11-14 00:00:01Z and 23:59:59Z share a UTC day bucket.
        InsertTestLevel(910, "Utc Day Start", 1699920001L);
        InsertTestLevel(911, "Utc Day End", 1700006399L);
        // Millisecond-precision timestamp (> 9999999999L): 1700000002 seconds → 2023-11-14.
        InsertTestLevel(912, "Millis Timestamp", 1700000002000L);
        // Pre-1970 negative timestamp: -1 = 1969-12-31 23:59:59Z (floor division, not truncation).
        InsertTestLevel(913, "Pre Epoch Timestamp", -1L);

        using var db = new DatabaseService(_dbPath);
        var results = await db.GetLevelsByIdsAsync(new long[] { 910, 911, 912, 913 });

        Assert.Equal("2023-11-14", results[910].Date);
        Assert.Equal("2023-11-14", results[911].Date);
        Assert.Equal("2023-11-14", results[912].Date);
        Assert.Equal("1969-12-31", results[913].Date);
    }

    [Fact]
    public async Task SearchLevelsAsync_DateFilters_CompareNumericTimestampsAtExactSecondBoundaries()
    {
        // 2010-01-01 12:00:00Z.
        InsertTestLevel(920, "Noon Boundary Level", 1262347200L);

        using var db = new DatabaseService(_dbPath);

        // PublishedBefore at midnight excludes the noon level.
        Assert.Empty(await SearchAsync(db, "Noon Boundary", new AdvancedSearchCriteria { PublishedBefore = new DateTime(2010, 1, 1) }));
        // PublishedBefore at 23:59:59 includes it.
        Assert.Single(await SearchAsync(db, "Noon Boundary", new AdvancedSearchCriteria { PublishedBefore = new DateTime(2010, 1, 1, 23, 59, 59) }));
        // Inclusive exact-second bound.
        Assert.Single(await SearchAsync(db, "Noon Boundary", new AdvancedSearchCriteria { PublishedAfter = new DateTime(2010, 1, 1, 12, 0, 0) }));
        Assert.Empty(await SearchAsync(db, "Noon Boundary", new AdvancedSearchCriteria { PublishedAfter = new DateTime(2010, 1, 1, 12, 0, 1) }));
    }

    [Fact]
    public async Task SearchLevelsAsync_DateFilters_HandleMillisecondAndStringTimestamps()
    {
        InsertTestLevel(930, "Millis Filter Level", 1339754402000L); // 2012-06-15 10:00:02Z in ms
        InsertTestLevel(931, "Plain Date String Level", "2012-06-15");
        InsertTestLevel(932, "Datetime String Level", "2012-06-15T10:00:00Z");

        using var db = new DatabaseService(_dbPath);

        foreach (string keyword in new[] { "Millis Filter", "Plain Date String", "Datetime String" })
        {
            // String timestamps truncate to their UTC date; millisecond timestamps normalize to seconds.
            var results = await SearchAsync(db, keyword, new AdvancedSearchCriteria());
            Assert.Single(results);
            Assert.Equal("2012-06-15", results[0].Date);
        }

        // Date-only bounds include all three; bounds outside the day exclude them.
        foreach (string keyword in new[] { "Millis Filter", "Plain Date String", "Datetime String" })
        {
            Assert.Single(await SearchAsync(db, keyword, new AdvancedSearchCriteria
            {
                PublishedAfter = new DateTime(2012, 6, 14),
                PublishedBefore = new DateTime(2012, 6, 16),
            }));
            Assert.Empty(await SearchAsync(db, keyword, new AdvancedSearchCriteria { PublishedBefore = new DateTime(2012, 6, 14) }));
        }
    }

    [Fact]
    public async Task SearchLevelsAsync_SearchByCreator_MatchesNpHandleStrictly()
    {
        using var db = new DatabaseService(_dbPath);

        // FTS-token-splitting lookalikes: "CreatorAlpha_2" tokenizes to
        // creatoralpha/_2 and "CreatorAlpha Beta" to creatoralpha/beta, so the
        // slot_fts pre-filter '{npHandle} : ("creatoralpha")' matches both even
        // though neither equals the searched handle. The strict
        // s.npHandle = @creatorHandle COLLATE NOCASE check must exclude them.
        using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            conn.Open();
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, heartCount, icon)
                VALUES (903, 'CreatorAlpha_2', 'Underscore Split Lookalike', 0, 1700000012, 'FTS underscore-split candidate', 500, '0903'),
                       (904, 'CreatorAlpha Beta', 'Space Split Lookalike', 0, 1700000013, 'FTS space-split candidate', 400, '0904');
                INSERT INTO slot_fts (id, name, npHandle, description)
                VALUES (903, 'Underscore Split Lookalike', 'CreatorAlpha_2', 'FTS underscore-split candidate'),
                       (904, 'Space Split Lookalike', 'CreatorAlpha Beta', 'FTS space-split candidate');
                """;
            ins.ExecuteNonQuery();

            // Confirm the FTS pre-filter really does pull these rows in as candidates.
            using var chk = conn.CreateCommand();
            chk.CommandText = """SELECT count(*) FROM slot_fts WHERE slot_fts MATCH '{npHandle} : ("creatoralpha")'""";
            Assert.True(Convert.ToInt64(chk.ExecuteScalar()) >= 2);
        }

        // searchByCreator must match npHandle directly: levels merely named/titled
        // "CreatorAlpha" by other authors, creators sharing the prefix
        // (CreatorAlpha2), and FTS-token lookalikes ('CreatorAlpha_2',
        // 'CreatorAlpha Beta') must not leak into the results.
        var results = new List<LevelItem>();
        await foreach (var lvl in db.SearchLevelsAsync(
            "creatoralpha", exact: false, searchDesc: false, gameFilter: 0,
            genreFilter: "All Genres", limitFilter: "1000",
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(),
            new AdvancedSearchCriteria(), searchByCreator: true))
        {
            results.Add(lvl);
        }

        Assert.NotEmpty(results);
        Assert.All(results, lvl => Assert.Equal("CreatorAlpha", lvl.Creator));

        // The 300 even-ids authored by CreatorAlpha (i % 2 == 0); nothing else.
        var ids = results.Select(x => x.Id).OrderBy(x => x).ToList();
        Assert.Equal(Enumerable.Range(1, 600).Where(i => i % 2 == 0).Select(i => (long)i).ToList(), ids);
        Assert.DoesNotContain(601L, ids); // impostor level named 'CreatorAlpha' by ImpostorCreator
        Assert.DoesNotContain(602L, ids); // 'CreatorAlpha2' does not equal the handle
        Assert.DoesNotContain(903L, ids); // 'CreatorAlpha_2' matches FTS but fails exact equality
        Assert.DoesNotContain(904L, ids); // 'CreatorAlpha Beta' matches FTS but fails exact equality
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

    private void InsertOriginRows(IEnumerable<(long slotId, long originSlotId, int count)> rows)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO object_origins (slot_id, origin_slot_id, object_count) VALUES (@slot, @origin, @count);";
        foreach (var (slotId, originSlotId, count) in rows)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@slot", slotId);
            cmd.Parameters.AddWithValue("@origin", originSlotId);
            cmd.Parameters.AddWithValue("@count", count);
            cmd.ExecuteNonQuery();
        }
    }

    [Fact]
    public async Task GetObjectOriginLineageAsync_ReturnsRichDataOrderedByObjectCountDesc()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using (var insertNullSlot = conn.CreateCommand())
        {
            insertNullSlot.CommandText = "INSERT INTO slot (id, npHandle, name) VALUES (900, NULL, NULL);";
            insertNullSlot.ExecuteNonQuery();
        }
        // Existing row (2, 1, 5) is in the fixture.
        InsertOriginRows([(2, 3, 10), (2, 601, 2), (2, 900, 1)]);

        using var db = new DatabaseService(_dbPath);
        var lineage = await db.GetObjectOriginLineageAsync(2);

        Assert.Equal([3L, 1L, 601L, 900L], lineage.Select(l => l.LevelId));
        Assert.Equal("Test Level 3", lineage[0].LevelName);
        Assert.Equal("CreatorBeta", lineage[0].Creator);
        Assert.Equal(10, lineage[0].ObjectCount);
        Assert.Equal("ImpostorCreator", lineage[2].Creator);
        Assert.Equal("Unknown", lineage[3].LevelName);
        Assert.Equal("Unknown", lineage[3].Creator);
        Assert.Equal(1, lineage[3].ObjectCount);
    }

    [Fact]
    public async Task GetLevelsUsingObjectsLineageAsync_SmallResult_HasMoreIsFalse()
    {
        using var db = new DatabaseService(_dbPath);
        var (items, hasMore) = await db.GetLevelsUsingObjectsLineageAsync(1);

        Assert.False(hasMore);
        var item = Assert.Single(items);
        Assert.Equal(2L, item.LevelId);
        Assert.Equal("Test Level 2", item.LevelName);
        Assert.Equal("CreatorAlpha", item.Creator); // level 2 is even, per the fixture
        Assert.Equal(5, item.ObjectCount);
    }

    [Fact]
    public async Task GetLevelsUsingObjectsLineageAsync_MoreThan500_HasMoreIsTrueAndTruncatesTo500()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        for (long i = 2000; i < 2505; i++) // 505 using levels
        {
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO slot (id, npHandle, name, description) VALUES (@id, 'BulkCreator', @name, 'bulk');";
            insert.Parameters.AddWithValue("@id", i);
            insert.Parameters.AddWithValue("@name", $"Bulk Level {i}");
            insert.ExecuteNonQuery();
        }
        InsertOriginRows(Enumerable.Range(0, 505).Select(i => (2000L + i, 999L, 505 - i)));

        using var db = new DatabaseService(_dbPath);
        var (items, hasMore) = await db.GetLevelsUsingObjectsLineageAsync(999);

        Assert.True(hasMore);
        Assert.Equal(500, items.Count);
        Assert.Equal(505, items[0].ObjectCount);
        Assert.Equal("BulkCreator", items[0].Creator);
        Assert.Equal(6, items[^1].ObjectCount); // 5 and 6th-lowest (5) excluded by the 501 cap
        Assert.True(items.Zip(items.Skip(1)).All(p => p.First.ObjectCount >= p.Second.ObjectCount));
    }

    [Fact]
    public async Task FetchLevelDetailsAsync_IncludeObjectOrigin_PopulatesObjectUsageCount()
    {
        using var db = new DatabaseService(_dbPath);

        var used = new LevelItem { Id = 1 }; // level 2 uses objects from level 1
        await db.FetchLevelDetailsAsync(used, includeObjectOrigin: true);
        Assert.Equal(1, used.ObjectUsageCount);
        Assert.True(used.IsObjectOrigin);

        var unused = new LevelItem { Id = 42 };
        await db.FetchLevelDetailsAsync(unused, includeObjectOrigin: true);
        Assert.Equal(0, unused.ObjectUsageCount);
        Assert.False(unused.IsObjectOrigin);
    }

    [Fact]
    public async Task FetchLevelDetailsAsync_IncludeObjectOrigin_CapsUsageCountAt501()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using (var insert = conn.CreateCommand())
        {
            insert.CommandText = "INSERT INTO slot (id, npHandle, name, description, rootLevel, icon) VALUES (888, 'OriginOwner', 'Capped Origin', 'desc', '0888', '01020304');";
            insert.ExecuteNonQuery();
        }
        InsertOriginRows(Enumerable.Range(1, 505).Select(i => ((long)i, 888L, i)));

        using var db = new DatabaseService(_dbPath);
        var level = new LevelItem { Id = 888 };
        await db.FetchLevelDetailsAsync(level, includeObjectOrigin: true);

        Assert.Equal(501, level.ObjectUsageCount);
        Assert.True(level.IsObjectOrigin);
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
    public async Task GetAutocompleteSuggestionsAsync_UserSearch_UsesProvidedSearchTypeIndexAndDefaultsToOne()
    {
        using var db = new DatabaseService(_dbPath);

        // Creator Levels (6) reuses the creator-handle query but must tag results with 6.
        var creatorLevelsResults = new List<DatabaseService.AutoCompleteResult>();
        await db.GetAutocompleteSuggestionsAsync("Creator", isUserSearch: true, creatorLevelsResults, userSearchTypeIndex: 6);
        Assert.Equal(["CreatorAlpha", "CreatorBeta"], creatorLevelsResults.Select(r => r.QueryText).ToArray());
        Assert.All(creatorLevelsResults, r =>
        {
            Assert.Equal(6, r.SearchTypeIndex);
            Assert.Equal(r.QueryText, r.DisplayText);
        });

        // Omitting the parameter keeps the historical Creators (1) tagging.
        var defaultResults = new List<DatabaseService.AutoCompleteResult>();
        await db.GetAutocompleteSuggestionsAsync("Creator", isUserSearch: true, defaultResults);
        Assert.Equal(["CreatorAlpha", "CreatorBeta"], defaultResults.Select(r => r.QueryText).ToArray());
        Assert.All(defaultResults, r => Assert.Equal(1, r.SearchTypeIndex));
    }

    [Fact]
    public async Task SearchUsersAsync_NonExact_EscapesLikeWildcards()
    {
        using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO user VALUES ('S_per', '01020304', 98, 0, 0, 0);
                INSERT INTO user VALUES ('S1per', '01020304', 97, 0, 0, 0);
                INSERT INTO user VALUES ('A%B', '01020304', 96, 0, 0, 0);
                INSERT INTO user VALUES ('AXXB', '01020304', 95, 0, 0, 0);
                """;
            cmd.ExecuteNonQuery();
        }

        using var db = new DatabaseService(_dbPath);

        // A literal '_' in the keyword must not act as a single-character wildcard:
        // only 'S_per' matches, not 'S1per' (unescaped '%S_p%' would match it).
        var underscoreResults = await db.SearchUsersAsync("S_p", exact: false, "10");
        Assert.Equal("S_per", Assert.Single(underscoreResults).NpHandle);

        // A literal '%' must not act as an any-string wildcard: only 'A%B' matches,
        // not 'AXXB' (unescaped '%A%B%' would match it).
        var percentResults = await db.SearchUsersAsync("A%B", exact: false, "10");
        Assert.Equal("A%B", Assert.Single(percentResults).NpHandle);
    }

    private void InsertBitmaskLevel(long id, string keyword, byte[] authorLabels, byte[] communityLabels, byte[] tags)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using var insSlot = conn.CreateCommand();
        insSlot.CommandText = """
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, rootLevel, icon, authorLabels, labels, tags)
            VALUES (@id, 'CreatorAlpha', @name, 0, 1700000000, @name, @hash, '01020304', @authorLabels, @communityLabels, @tags);
            """;
        insSlot.Parameters.AddWithValue("@id", id);
        insSlot.Parameters.AddWithValue("@name", keyword);
        insSlot.Parameters.AddWithValue("@hash", $"{id:x40}");
        insSlot.Parameters.AddWithValue("@authorLabels", authorLabels);
        insSlot.Parameters.AddWithValue("@communityLabels", communityLabels);
        insSlot.Parameters.AddWithValue("@tags", tags);
        insSlot.ExecuteNonQuery();

        using var insFts = conn.CreateCommand();
        insFts.CommandText = "INSERT INTO slot_fts (id, name, npHandle, description) VALUES (@id, @name, 'CreatorAlpha', @name);";
        insFts.Parameters.AddWithValue("@id", id);
        insFts.Parameters.AddWithValue("@name", keyword);
        insFts.ExecuteNonQuery();
    }

    // Encodes names as a big-endian bitmask blob: bit i lives in byte (len - 1) - (i >> 3),
    // at bit position (i & 7), matching LabelParser.ParseLabelHashes / TagParser.ParseTagNames.
    private static byte[] BitmaskBlob(IReadOnlyCollection<string> names, IReadOnlyList<string> universe)
    {
        if (names.Count == 0) return Array.Empty<byte>();
        int[] indices = names.Select(name =>
        {
            int index = -1;
            for (int i = 0; i < universe.Count; i++)
            {
                if (universe[i] == name) { index = i; break; }
            }
            if (index < 0) throw new InvalidOperationException($"Unknown bitmask entry: {name}");
            return index;
        }).ToArray();

        byte[] blob = new byte[indices.Max() / 8 + 1];
        foreach (int index in indices)
            blob[(blob.Length - 1) - (index >> 3)] |= (byte)(1 << (index & 7));
        return blob;
    }

    private static byte[] LabelBlob(params string[] names) => BitmaskBlob(names, LabelParser.GetTags());
    private static byte[] TagBlob(params string[] names) => BitmaskBlob(names, TagParser.GetNames());

    [Fact]
    public async Task SearchLevelsAsync_RequiredAndExcludedLabels_RespectLabelMatchMode()
    {
        const string reqLow = "LABEL_SinglePlayer"; // index 0 (< 64)
        const string reqHigh = "LABEL_ODDSOCK"; // index 84 (>= 64)
        const string exclLow = "LABEL_Funny"; // index 6 (< 64)
        const string exclHigh = "LABEL_SACKBOY"; // index 81 (>= 64)

        InsertBitmaskLevel(7001, "LabelTestAuthorClean", LabelBlob(reqLow, reqHigh), Array.Empty<byte>(), Array.Empty<byte>());
        InsertBitmaskLevel(7002, "LabelTestAuthorExcludedLow", LabelBlob(reqLow, reqHigh, exclLow), Array.Empty<byte>(), Array.Empty<byte>());
        InsertBitmaskLevel(7003, "LabelTestCommunityExcludedHigh", LabelBlob(reqLow, reqHigh), LabelBlob(reqLow, reqHigh, exclHigh), Array.Empty<byte>());
        InsertBitmaskLevel(7004, "LabelTestSplitRequired", LabelBlob(reqLow), LabelBlob(reqHigh), Array.Empty<byte>());
        InsertBitmaskLevel(7005, "LabelTestCommunityClean", Array.Empty<byte>(), LabelBlob(reqLow, reqHigh), Array.Empty<byte>());
        InsertBitmaskLevel(7006, "LabelTestCommunityExcludedLow", Array.Empty<byte>(), LabelBlob(reqLow, reqHigh, exclLow), Array.Empty<byte>());
        InsertBitmaskLevel(7007, "LabelTestAuthorExcludedHigh", LabelBlob(reqLow, reqHigh, exclHigh), Array.Empty<byte>(), Array.Empty<byte>());

        // expected[mode][id]: 0 = Any, 1 = Author Only, 2 = Community Only.
        var expected = new Dictionary<int, Dictionary<long, bool>>
        {
            [0] = new() { [7001] = true, [7002] = false, [7003] = false, [7004] = true, [7005] = true, [7006] = false, [7007] = false },
            [1] = new() { [7001] = true, [7002] = false, [7003] = true, [7004] = false, [7005] = false, [7006] = false, [7007] = false },
            [2] = new() { [7001] = false, [7002] = false, [7003] = false, [7004] = false, [7005] = true, [7006] = false, [7007] = false },
        };
        var keywords = new Dictionary<long, string>
        {
            [7001] = "LabelTestAuthorClean", [7002] = "LabelTestAuthorExcludedLow",
            [7003] = "LabelTestCommunityExcludedHigh", [7004] = "LabelTestSplitRequired",
            [7005] = "LabelTestCommunityClean", [7006] = "LabelTestCommunityExcludedLow",
            [7007] = "LabelTestAuthorExcludedHigh",
        };

        using var db = new DatabaseService(_dbPath);
        foreach (int mode in new[] { 0, 1, 2 })
        {
            var criteria = new AdvancedSearchCriteria
            {
                RequiredLabels = [reqLow, reqHigh],
                ExcludedLabels = [exclLow, exclHigh],
                LabelMatchMode = mode,
            };
            foreach (var (id, passes) in expected[mode])
            {
                var results = await SearchAsync(db, keywords[id], criteria);
                if (passes)
                    Assert.Equal(id, Assert.Single(results).Id);
                else
                    Assert.Empty(results);
            }
        }
    }

    [Fact]
    public async Task SearchLevelsAsync_RequiredAndExcludedTags_ReturnsOnlyLevelsWithoutExcludedTags()
    {
        const string reqLow = "Brilliant"; // index 0 (< 64)
        const string reqHigh = "Balancing"; // index 75 (>= 64)
        const string exclLow = "Beautiful"; // index 1 (< 64)
        const string exclHigh = "Gas"; // index 69 (>= 64)

        InsertBitmaskLevel(7101, "TagTestClean", Array.Empty<byte>(), Array.Empty<byte>(), TagBlob(reqLow, reqHigh));
        InsertBitmaskLevel(7102, "TagTestExcludedLow", Array.Empty<byte>(), Array.Empty<byte>(), TagBlob(reqLow, reqHigh, exclLow));
        InsertBitmaskLevel(7103, "TagTestExcludedHigh", Array.Empty<byte>(), Array.Empty<byte>(), TagBlob(reqLow, reqHigh, exclHigh));
        InsertBitmaskLevel(7104, "TagTestMissingHigh", Array.Empty<byte>(), Array.Empty<byte>(), TagBlob(reqLow));
        InsertBitmaskLevel(7105, "TagTestMissingLow", Array.Empty<byte>(), Array.Empty<byte>(), TagBlob(reqHigh));
        InsertBitmaskLevel(7106, "TagTestOnlyExcluded", Array.Empty<byte>(), Array.Empty<byte>(), TagBlob(exclLow, exclHigh));

        var expected = new Dictionary<long, bool>
        {
            [7101] = true, [7102] = false, [7103] = false,
            [7104] = false, [7105] = false, [7106] = false,
        };
        var keywords = new Dictionary<long, string>
        {
            [7101] = "TagTestClean", [7102] = "TagTestExcludedLow",
            [7103] = "TagTestExcludedHigh", [7104] = "TagTestMissingHigh",
            [7105] = "TagTestMissingLow", [7106] = "TagTestOnlyExcluded",
        };

        using var db = new DatabaseService(_dbPath);
        var criteria = new AdvancedSearchCriteria
        {
            RequiredTags = [reqLow, reqHigh],
            ExcludedTags = [exclLow, exclHigh],
        };
        foreach (var (id, passes) in expected)
        {
            var results = await SearchAsync(db, keywords[id], criteria);
            if (passes)
                Assert.Equal(id, Assert.Single(results).Id);
            else
                Assert.Empty(results);
        }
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
