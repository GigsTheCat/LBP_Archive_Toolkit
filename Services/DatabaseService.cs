using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LbpArchiveToolkit.Services
{
    public class DatabaseService : IDisposable
    {
        private readonly DatabaseConnectionManager _connManager;
        private DatabaseSchemaInfo Schema => _connManager.Schema;

        public bool HasContributorsTable
        {
            get { _connManager.EnsureSchemaResolved(); return Schema.HasContribsTable; }
        }

        public bool HasObjectContributorsTable
        {
            get { _connManager.EnsureSchemaResolved(); return Schema.HasObjectContribsTable; }
        }

        public bool HasCommunityLabels
        {
            get { _connManager.EnsureSchemaResolved(); return Schema.ColCommunityLabels != "NULL"; }
        }

        public bool HasCompletionData
        {
            get { _connManager.EnsureSchemaResolved(); return Schema.ColCompletion != "NULL"; }
        }

        public string DbPath => _connManager.DbPath;

        public bool HasExtendedSlotProperties
        {
            get { _connManager.EnsureSchemaResolved(); return Schema.ColInitiallyLocked != "NULL" && Schema.ColIsSubLevel != "NULL" && Schema.ColShareable != "NULL"; }
        }

        public bool HasEarthViewerData
        {
            get
            {
                _connManager.EnsureSchemaResolved();
                return !Schema.HasIncompleteEarthPatch
                    && Schema.ColLocationX != "NULL"
                    && Schema.ColLocationY != "NULL"
                    && Schema.HasUserTable
                    && Schema.UserColLocationX != "NULL"
                    && Schema.UserColLocationY != "NULL"
                    && Schema.UserColPlanets != "NULL"
                    && Schema.UserColCommentsEnabled != "NULL";
            }
        }

        public bool CanApplyEarthViewerPatch
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_connManager.DbPath) || !File.Exists(_connManager.DbPath))
                    return false;
                _connManager.EnsureSchemaResolved();
                return Schema.HasSlotTable && Schema.HasUserTable && !HasEarthViewerData;
            }
        }

        public void ReleaseConnectionsForPatch() => _connManager.InvalidateSchemaAndRamCache();

        public void RefreshSchema()
        {
            _connManager.InvalidateSchemaAndRamCache();
            _connManager.EnsureSchemaResolved();
        }

        public readonly struct AutoCompleteResult
        {
            public readonly string DisplayText;
            public readonly string QueryText;
            public readonly int SearchTypeIndex;

            public AutoCompleteResult(string display, string query, int type)
            {
                DisplayText = display;
                QueryText = query;
                SearchTypeIndex = type;
            }
        }

        public DatabaseService(string dbPath)
        {
            _connManager = new DatabaseConnectionManager(dbPath);
        }

        public async Task<string> GetLevelDescriptionAsync(long levelId, CancellationToken token = default)
        {
            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            if (Schema.ColDesc == "NULL") return "No description provided.";

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);
            using var cmd = new SqliteCommand($"SELECT {Schema.ColDesc} FROM slot WHERE id = @id", conn);
            cmd.Parameters.AddWithValue("@id", levelId);

            var result = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
            return result == null || result is DBNull ? "No description provided." : (string)result;
        }

        // virtual: test seam letting regression tests gate these queries deterministically.
        public virtual async Task FetchLevelDetailsAsync(LevelItem level, CancellationToken token = default, bool includeObjectOrigin = false)
        {
            bool needDetails = level.Hash == null || level.Description == null;
            bool needOrigin = includeObjectOrigin && !level.IsObjectOrigin.HasValue;
            if (!needDetails && !needOrigin) return;

            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);

            string originExpr = (needOrigin && Schema.HasObjectOriginsTable)
                ? "(SELECT COUNT(*) FROM (SELECT 1 FROM object_origins WHERE origin_slot_id = @id LIMIT 501))"
                : "0";
            string q = $"SELECT {Schema.ColHash}, {Schema.ColIcon}, {Schema.ColLabels}, {Schema.ColTags}, {Schema.ColCommunityLabels}, {Schema.ColDesc}, {originExpr} FROM slot WHERE id = @id";
            using var cmd = new SqliteCommand(q, conn);
            cmd.Parameters.AddWithValue("@id", level.Id);

            using var r = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (await r.ReadAsync(token).ConfigureAwait(false))
            {
                level.Hash ??= r.IsDBNull(0) ? "" : (r.GetFieldType(0) == typeof(byte[]) ? Convert.ToHexStringLower(r.GetFieldValue<byte[]>(0)) : r.GetString(0));
                level.IconHash ??= r.IsDBNull(1) ? "" : (r.GetFieldType(1) == typeof(byte[]) ? Convert.ToHexStringLower(r.GetFieldValue<byte[]>(1)) : r.GetString(1));
                level.LabelsBlob ??= r.IsDBNull(2) ? null : r.GetFieldValue<byte[]>(2);
                level.TagsBlob ??= r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3);
                level.CommunityLabelsBlob ??= Schema.ColCommunityLabels != "NULL" && !r.IsDBNull(4) ? r.GetFieldValue<byte[]>(4) : null;
                if (level.Description == null)
                {
                    level.Description = Schema.ColDesc != "NULL" && !r.IsDBNull(5) ? r.GetString(5) : "";
                }
                if (needOrigin)
                {
                    int usageCount = r.IsDBNull(6) ? 0 : r.GetInt32(6);
                    level.ObjectUsageCount = usageCount;
                    level.IsObjectOrigin = usageCount > 0;
                }
            }
        }

        // Virtual wrapper so tests can override the pre-dialog level query (the iterator itself
        // cannot be virtual because it uses yield return).
        public virtual IAsyncEnumerable<LevelItem> SearchLevelsAsync(
            string keyword,
            bool exact,
            bool searchDesc,
            int gameFilter,
            string? genreFilter,
            string? limitFilter,
            HashSet<long> savedLevels,
            HashSet<long> heartedLevels,
            HashSet<long> playlistLevels,
            AdvancedSearchCriteria advanced,
            IProgress<string>? progress = null,
            bool searchContributions = false,
            bool searchObjects = false,
            bool searchById = false,
            bool searchByHash = false,
            bool randomSingle = false,
            bool searchByCreator = false,
            CancellationToken token = default)
            => EnumerateLevelsAsync(keyword, exact, searchDesc, gameFilter, genreFilter, limitFilter,
                savedLevels, heartedLevels, playlistLevels, advanced, progress,
                searchContributions, searchObjects, searchById, searchByHash, randomSingle, searchByCreator, token);

        private async IAsyncEnumerable<LevelItem> EnumerateLevelsAsync(
            string keyword,
            bool exact,
            bool searchDesc,
            int gameFilter,
            string? genreFilter,
            string? limitFilter,
            HashSet<long> savedLevels,
            HashSet<long> heartedLevels,
            HashSet<long> playlistLevels,
            AdvancedSearchCriteria advanced,
            IProgress<string>? progress = null,
            bool searchContributions = false,
            bool searchObjects = false,
            bool searchById = false,
            bool searchByHash = false,
            bool randomSingle = false,
            bool searchByCreator = false,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            if (!File.Exists(_connManager.DbPath)) throw new FileNotFoundException($"Could not find '{_connManager.DbPath}'");

            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);

            if (ConfigManager.LoadDbIntoRam)
            {
                await _connManager.EnsureRamDbLoadedAsync(progress, token).ConfigureAwait(false);
            }

            bool isHashSearch = searchByHash && !string.IsNullOrWhiteSpace(keyword);

            if (isHashSearch && Schema.ColHash != "NULL" && !Schema.HasHashIndex)
            {
                await _connManager.EnsureHashIndexCreatedAsync(progress, token).ConfigureAwait(false);
            }

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);

            var plan = DatabaseQueryBuilder.BuildLevelSearchQuery(
                Schema, keyword, exact, searchDesc, gameFilter, genreFilter, limitFilter,
                advanced, searchById, isHashSearch,
                searchContributions, searchObjects, randomSingle, searchByCreator);

            using var cmd = new SqliteCommand(plan.Sql, conn);
            foreach (var param in plan.Parameters) cmd.Parameters.Add(param);

            var creatorCache = new Dictionary<string, string>();
            var dateCache = new DatabaseQueryBuilder.DateCache();
            var nameCache = new Dictionary<string, string>();

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            byte[] sharedBlobBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256);
            int remainingLimit = plan.ParsedLimit;

            try
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if (plan.NeedsCSharpFiltering && !DatabaseQueryBuilder.PassesCSharpFilters(reader, Schema, advanced, in plan, sharedBlobBuffer))
                    {
                        continue;
                    }

                    long id = reader.GetInt64(0);
                    yield return DatabaseQueryBuilder.ReadLevelItem(reader, id, savedLevels, heartedLevels, playlistLevels, creatorCache, dateCache, nameCache);

                    if (randomSingle && !plan.NeedsCSharpFiltering) break;

                    if (plan.NeedsCSharpFiltering)
                    {
                        remainingLimit--;
                        if (remainingLimit <= 0) break;
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(sharedBlobBuffer);
            }
        }

        public async Task<Dictionary<long, LevelItem>> GetLevelsByIdsAsync(IReadOnlyList<long> levelIds, CancellationToken token = default)
        {
            var results = new Dictionary<long, LevelItem>();
            if (levelIds == null || levelIds.Count == 0) return results;
            if (!File.Exists(_connManager.DbPath)) throw new FileNotFoundException($"Could not find '{_connManager.DbPath}'");

            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);

            if (ConfigManager.LoadDbIntoRam)
            {
                await _connManager.EnsureRamDbLoadedAsync(null, token).ConfigureAwait(false);
            }

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);

            var uniqueIds = levelIds.Distinct().ToList();
            var creatorCache = new Dictionary<string, string>();
            var dateCache = new DatabaseQueryBuilder.DateCache();
            var nameCache = new Dictionary<string, string>();

            const int batchSize = 500;
            for (int offset = 0; offset < uniqueIds.Count; offset += batchSize)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(batchSize, uniqueIds.Count - offset);

                var queryBuilder = new StringBuilder();
                DatabaseQueryBuilder.AppendLevelSelectColumns(queryBuilder, Schema, "");
                queryBuilder.Append(" FROM slot WHERE id IN (");

                using var cmd = new SqliteCommand { Connection = conn };
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) queryBuilder.Append(", ");
                    string paramName = $"@id{i}";
                    queryBuilder.Append(paramName);
                    cmd.Parameters.AddWithValue(paramName, uniqueIds[offset + i]);
                }
                queryBuilder.Append(')');
                cmd.CommandText = queryBuilder.ToString();

                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    long id = reader.GetInt64(0);
                    results[id] = DatabaseQueryBuilder.ReadLevelItem(reader, id, null, null, null, creatorCache, dateCache, nameCache);
                }
            }

            return results;
        }

        public virtual async Task<List<UserItem>> SearchUsersAsync(string keyword, bool exact, string? limitFilter, bool randomSingle = false, CancellationToken token = default)
        {
            if (!File.Exists(_connManager.DbPath)) throw new FileNotFoundException($"Could not find '{_connManager.DbPath}'");

            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);

            if (ConfigManager.LoadDbIntoRam)
            {
                await _connManager.EnsureRamDbLoadedAsync(null, token).ConfigureAwait(false);
            }

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);

            var queryBuilder = new StringBuilder("SELECT npHandle, icon, heartCount, lbp1UsedSlots, lbp2UsedSlots, lbp3UsedSlots FROM user WHERE 1=1 ");
            var parameters = new List<SqliteParameter>();

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                queryBuilder.Append("AND ");
                if (exact)
                {
                    // True exact, case-insensitive handle match; wildcard matching would
                    // let substring handles win by heart count in exact lookups.
                    queryBuilder.Append("npHandle = @k COLLATE NOCASE");
                    parameters.Add(new SqliteParameter("@k", keyword));
                }
                else
                {
                    var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var conds = new List<string>(words.Length);
                    for (int i = 0; i < words.Length; i++)
                    {
                        conds.Add($"npHandle LIKE @w{i} ESCAPE '\\'");
                        parameters.Add(new SqliteParameter($"@w{i}", $"%{DatabaseQueryBuilder.EscapeLike(words[i])}%"));
                    }
                    queryBuilder.Append("(" + string.Join(" AND ", conds) + ")");
                }
            }

            if (randomSingle)
            {
                string baseQuery = queryBuilder.ToString();
                queryBuilder.Clear();
                queryBuilder.Append($"SELECT * FROM ({baseQuery} ORDER BY heartCount DESC LIMIT 20000) ORDER BY RANDOM() LIMIT 1");
            }
            else
            {
                queryBuilder.Append(" ORDER BY heartCount DESC");
                if (limitFilter != "All" && int.TryParse(limitFilter, out int limit))
                {
                    queryBuilder.Append($" LIMIT {limit}");
                }
            }

            using var cmd = new SqliteCommand(queryBuilder.ToString(), conn);
            foreach (var param in parameters) cmd.Parameters.Add(param);

            var items = new List<UserItem>();
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                items.Add(new UserItem
                {
                    NpHandle = reader.IsDBNull(0) ? "Unknown" : reader.GetString(0),
                    IconHash = reader.IsDBNull(1) ? "" : DatabaseQueryBuilder.GetHashString(reader.GetValue(1)),
                    HeartCount = reader.IsDBNull(2) ? 0 : reader.GetInt64(2),
                    Lbp1UsedSlots = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                    Lbp2UsedSlots = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                    Lbp3UsedSlots = reader.IsDBNull(5) ? 0 : reader.GetInt32(5)
                });
            }
            return items;
        }

        public async ValueTask GetAutocompleteSuggestionsAsync(string prefix, bool isUserSearch, List<AutoCompleteResult> buffer, CancellationToken token = default, int userSearchTypeIndex = 1)
        {
            buffer.Clear();
            if (string.IsNullOrWhiteSpace(prefix) || prefix.Length < 2) return;

            // Autocomplete runs automatically while typing: return silently (no throw, no logging)
            // when the database is missing instead of spamming debug_log.txt on every keystroke.
            if (string.IsNullOrWhiteSpace(_connManager.DbPath) || !File.Exists(_connManager.DbPath)) return;

            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);

            string safePrefix = DatabaseQueryBuilder.SanitizeFts(prefix);
            string orderBy = Schema.ColHeart != "NULL"
                ? $"ORDER BY MAX(s.{Schema.ColHeart}) DESC"
                : (Schema.ColPlay != "NULL" ? $"ORDER BY MAX(s.{Schema.ColPlay}) DESC" : "");

            string query;
            bool useLike;
            if (isUserSearch)
            {
                query = "SELECT npHandle FROM user WHERE npHandle LIKE @prefix ESCAPE '\\' GROUP BY npHandle ORDER BY MAX(heartCount) DESC LIMIT 10";
                useLike = true;
            }
            else if (Schema.HasFtsTable)
            {
                // Everything stripped away (e.g. prefix of only punctuation) can't match an FTS
                // prefix query; MATCH '^""*' would be meaningless, so return nothing early.
                if (string.IsNullOrWhiteSpace(safePrefix)) return;
                query = $"SELECT MIN(s.id), s.name, s.npHandle FROM slot s INNER JOIN slot_fts f ON s.id = f.id WHERE f.name MATCH '^\"' || @safePrefix || '\"*' GROUP BY s.name, s.npHandle {orderBy} LIMIT 10";
                useLike = false;
            }
            else
            {
                query = $"SELECT MIN(s.id), s.name, s.npHandle FROM slot s WHERE s.name LIKE @prefix ESCAPE '\\' GROUP BY s.name, s.npHandle {orderBy} LIMIT 10";
                useLike = true;
            }

            using var cmd = new SqliteCommand(query, conn);
            if (useLike)
            {
                // Escape LIKE wildcards so literal % or _ in user input doesn't match everything.
                string escaped = DatabaseQueryBuilder.EscapeLike(prefix);
                cmd.Parameters.AddWithValue("@prefix", escaped + "%");
            }
            else
            {
                cmd.Parameters.AddWithValue("@safePrefix", safePrefix);
            }

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (isUserSearch)
                {
                    if (!reader.IsDBNull(0))
                    {
                        string name = reader.GetString(0);
                        buffer.Add(new AutoCompleteResult(name, name, userSearchTypeIndex));
                    }
                }
                else
                {
                    long id = reader.GetInt64(0);
                    string name = reader.IsDBNull(1) ? "Unknown" : reader.GetString(1);
                    string creator = reader.IsDBNull(2) ? "Unknown" : reader.GetString(2);
                    buffer.Add(new AutoCompleteResult($"{name} (by {creator})", id.ToString(), 4));
                }
            }
        }

        public virtual Task<List<string>> GetContributorsAsync(long slotId, CancellationToken token = default) =>
            QueryStringsBySlotIdAsync("SELECT npHandle FROM level_contributors WHERE slot_id = @id ORDER BY npHandle ASC", () => HasContributorsTable, slotId, token);

        public virtual Task<List<string>> GetObjectContributorsAsync(long slotId, CancellationToken token = default) =>
            QueryStringsBySlotIdAsync("SELECT npHandle FROM object_contributors WHERE slot_id = @id ORDER BY npHandle ASC", () => HasObjectContributorsTable, slotId, token);

        public virtual async Task<List<(long id, string name)>> GetLevelsUsingObjectsFromAsync(long originSlotId, CancellationToken token = default)
        {
            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            var list = new List<(long id, string name)>();
            if (!Schema.HasObjectOriginsTable) return list;

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);
            using var cmd = new SqliteCommand("SELECT s.id, s.name FROM object_origins oo JOIN slot s ON oo.slot_id = s.id WHERE oo.origin_slot_id = @id ORDER BY oo.object_count DESC LIMIT 500", conn);
            cmd.Parameters.AddWithValue("@id", originSlotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add((reader.GetInt64(0), reader.IsDBNull(1) ? "Unknown" : reader.GetString(1)));
            }
            return list;
        }

        public virtual async Task<List<(long id, string name)>> GetObjectOriginsAsync(long slotId, CancellationToken token = default)
        {
            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            var list = new List<(long id, string name)>();
            if (!Schema.HasObjectOriginsTable) return list;

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);
            using var cmd = new SqliteCommand("SELECT s.id, s.name FROM object_origins oo JOIN slot s ON oo.origin_slot_id = s.id WHERE oo.slot_id = @id ORDER BY oo.object_count DESC", conn);
            cmd.Parameters.AddWithValue("@id", slotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add((reader.GetInt64(0), reader.IsDBNull(1) ? "Unknown" : reader.GetString(1)));
            }
            return list;
        }

        public virtual async Task<List<ObjectLineageItem>> GetObjectOriginLineageAsync(long slotId, CancellationToken token = default)
        {
            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            var list = new List<ObjectLineageItem>();
            if (!Schema.HasObjectOriginsTable) return list;

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);
            using var cmd = new SqliteCommand("SELECT s.id, s.name, s.npHandle, oo.object_count FROM object_origins oo JOIN slot s ON oo.origin_slot_id = s.id WHERE oo.slot_id = @id ORDER BY oo.object_count DESC", conn);
            cmd.Parameters.AddWithValue("@id", slotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new ObjectLineageItem(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? "Unknown" : reader.GetString(1),
                    reader.IsDBNull(2) ? "Unknown" : reader.GetString(2),
                    reader.IsDBNull(3) ? 0 : reader.GetInt32(3)));
            }
            return list;
        }

        public virtual async Task<(List<ObjectLineageItem> Items, bool HasMore)> GetLevelsUsingObjectsLineageAsync(long originSlotId, CancellationToken token = default)
        {
            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            var items = new List<ObjectLineageItem>();
            if (!Schema.HasObjectOriginsTable) return (items, false);

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);
            using var cmd = new SqliteCommand("SELECT s.id, s.name, s.npHandle, oo.object_count FROM object_origins oo JOIN slot s ON oo.slot_id = s.id WHERE oo.origin_slot_id = @id ORDER BY oo.object_count DESC LIMIT 501", conn);
            cmd.Parameters.AddWithValue("@id", originSlotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                items.Add(new ObjectLineageItem(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? "Unknown" : reader.GetString(1),
                    reader.IsDBNull(2) ? "Unknown" : reader.GetString(2),
                    reader.IsDBNull(3) ? 0 : reader.GetInt32(3)));
            }

            bool hasMore = items.Count > 500;
            if (hasMore) items.RemoveAt(500);
            return (items, hasMore);
        }

        public virtual async Task<CreatorEarthData> GetCreatorEarthDataAsync(string npHandle, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(npHandle))
                return new CreatorEarthData { User = new EarthUserInfo { NpHandle = npHandle ?? string.Empty } };

            if (!File.Exists(_connManager.DbPath))
                throw new FileNotFoundException($"Could not find '{_connManager.DbPath}'");

            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);

            if (ConfigManager.LoadDbIntoRam)
            {
                await _connManager.EnsureRamDbLoadedAsync(null, token).ConfigureAwait(false);
            }

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);

            var userInfo = new EarthUserInfo { NpHandle = npHandle };
            if (Schema.HasUserTable)
            {
                string userSql =
                    $"SELECT npHandle, {Schema.UserColIcon}, {Schema.UserColHeartCount}, " +
                    $"{Schema.UserColLbp1UsedSlots}, {Schema.UserColLbp2UsedSlots}, {Schema.UserColLbp3UsedSlots}, " +
                    $"{Schema.UserColLocationX}, {Schema.UserColLocationY}, {Schema.UserColPlanets}, {Schema.UserColCommentsEnabled} " +
                    "FROM user WHERE npHandle = @handle COLLATE NOCASE LIMIT 1";

                using var userCmd = new SqliteCommand(userSql, conn);
                userCmd.Parameters.AddWithValue("@handle", npHandle);

                using var ur = await userCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (await ur.ReadAsync(token).ConfigureAwait(false))
                {
                    bool hasUserLoc = Schema.UserColLocationX != "NULL" && Schema.UserColLocationY != "NULL" && !ur.IsDBNull(6) && !ur.IsDBNull(7);
                    userInfo = new EarthUserInfo
                    {
                        NpHandle = ur.IsDBNull(0) ? npHandle : ur.GetString(0),
                        IconHash = ur.IsDBNull(1) ? string.Empty : DatabaseQueryBuilder.GetHashString(ur.GetValue(1)),
                        HeartCount = ur.IsDBNull(2) ? 0 : ur.GetInt64(2),
                        Lbp1UsedSlots = ur.IsDBNull(3) ? 0 : ur.GetInt32(3),
                        Lbp2UsedSlots = ur.IsDBNull(4) ? 0 : ur.GetInt32(4),
                        Lbp3UsedSlots = ur.IsDBNull(5) ? 0 : ur.GetInt32(5),
                        LocationX = hasUserLoc ? ReadUInt16Safe(ur, 6) : (ushort)0,
                        LocationY = hasUserLoc ? ReadUInt16Safe(ur, 7) : (ushort)0,
                        HasLocation = hasUserLoc,
                        PlanetsResourceRef = ur.IsDBNull(8) ? string.Empty : DatabaseQueryBuilder.GetHashString(ur.GetValue(8)),
                        CommentsEnabled = !ur.IsDBNull(9) && ur.GetBoolean(9)
                    };
                }
            }

            var slots = new List<EarthSlotItem>();
            bool hasSlotLocCols = Schema.ColLocationX != "NULL" && Schema.ColLocationY != "NULL";

            var queryBuilder = new StringBuilder();
            DatabaseQueryBuilder.AppendLevelSelectColumns(queryBuilder, Schema, "");
            queryBuilder.Append(", ")
                        .Append(Schema.ColLocationX).Append(", ")
                        .Append(Schema.ColLocationY).Append(", ")
                        .Append(Schema.ColIsAdventurePlanet).Append(", ")
                        .Append(Schema.ColBackground).Append(", ")
                        .Append(Schema.ColDesc).Append(", ")
                        .Append(Schema.ColLevelType)
                        .Append(" FROM slot WHERE npHandle = @handle COLLATE NOCASE");

            if (Schema.ColHeart != "NULL")
                queryBuilder.Append($" ORDER BY {Schema.ColHeart} DESC");

            using var cmd = new SqliteCommand(queryBuilder.ToString(), conn);
            cmd.Parameters.AddWithValue("@handle", npHandle);

            var creatorCache = new Dictionary<string, string>();
            var dateCache = new DatabaseQueryBuilder.DateCache();
            var nameCache = new Dictionary<string, string>();

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                var level = DatabaseQueryBuilder.ReadLevelItem(reader, id, null, null, null, creatorCache, dateCache, nameCache);

                // Populate hash, icon, and description eagerly so badges load without extra DB round-trips.
                level.Hash = reader.IsDBNull(9) ? string.Empty : DatabaseQueryBuilder.GetHashString(reader.GetValue(9));
                level.IconHash = reader.IsDBNull(10) ? string.Empty : DatabaseQueryBuilder.GetHashString(reader.GetValue(10));
                level.Description = reader.IsDBNull(23) ? string.Empty : reader.GetString(23);

                bool hasLoc = hasSlotLocCols && !reader.IsDBNull(19) && !reader.IsDBNull(20);
                ushort locX = hasLoc ? ReadUInt16Safe(reader, 19) : (ushort)0;
                ushort locY = hasLoc ? ReadUInt16Safe(reader, 20) : (ushort)0;
                bool isAdventure = !reader.IsDBNull(21) && reader.GetBoolean(21);
                uint bgGuid = reader.IsDBNull(22) ? 0u : unchecked((uint)reader.GetInt64(22));
                int levelType = 0;
                if (!reader.IsDBNull(24))
                    _ = int.TryParse(reader.GetValue(24).ToString(), out levelType);

                int gameVer = level.Game switch
                {
                    "LBP1" => 1,
                    "LBP2" => 2,
                    "LBP3" => 3,
                    _ => 0
                };

                slots.Add(new EarthSlotItem
                {
                    Level = level,
                    LocationX = locX,
                    LocationY = locY,
                    HasLocation = hasLoc,
                    IsAdventurePlanet = isAdventure,
                    LevelType = levelType,
                    BackgroundGuid = bgGuid,
                    GameVersion = gameVer
                });
            }

            return new CreatorEarthData
            {
                User = userInfo,
                Slots = slots,
                HasUserTable = Schema.HasUserTable,
                HasUserLocationColumns = Schema.UserColLocationX != "NULL" && Schema.UserColLocationY != "NULL",
                HasPlanetsColumn = Schema.UserColPlanets != "NULL",
                HasSlotLocationColumns = hasSlotLocCols
            };
        }

        private static ushort ReadUInt16Safe(SqliteDataReader reader, int ordinal)
        {
            long raw = reader.GetInt64(ordinal);
            if (raw < 0) return unchecked((ushort)(short)Math.Clamp(raw, short.MinValue, short.MaxValue));
            return (ushort)Math.Min(raw, ushort.MaxValue);
        }

        public Task<HashSet<string>> GetGenresAsync() =>
            Task.FromResult(new HashSet<string>(DatabaseQueryBuilder.ActualGenres));

        private async Task<List<string>> QueryStringsBySlotIdAsync(string sql, Func<bool> checkTable, long slotId, CancellationToken token)
        {
            await Task.Run(() => _connManager.EnsureSchemaResolved(), token).ConfigureAwait(false);
            var list = new List<string>();
            if (!checkTable()) return list;

            using var conn = await _connManager.OpenConnectionAsync(token).ConfigureAwait(false);
            using var cmd = new SqliteCommand(sql, conn);
            cmd.Parameters.AddWithValue("@id", slotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(reader.GetString(0));
            }
            return list;
        }

        public virtual void Dispose() => _connManager.Dispose();
    }
}
