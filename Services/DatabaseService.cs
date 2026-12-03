using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Utils;
using Microsoft.Data.Sqlite;
using System.Collections.Frozen;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace LbpArchiveToolkit.Services
{
    public partial class DatabaseService : IDisposable
    {
        #region State & Caching

        private readonly string _dbPath;
        private readonly string _readOnlyConnString;
        private readonly string _memConnString;
        private readonly ConditionalWeakTable<SQLitePCL.sqlite3, object> _optimizedHandles = new();
        private static readonly object _optimizedSentinel = new();
        private readonly System.Threading.Lock _schemaLock = new();

        private readonly string _ramDbName = $"lbpramdb_{Guid.NewGuid():N}";
        private SqliteConnection? _keepAliveMemConn;
        private readonly SemaphoreSlim _ramLoadLock = new(1, 1);
        private readonly System.Threading.Lock _memConnLock = new();
        private readonly CancellationTokenSource _disposeCts = new();
        private int _disposed;
        private int _ramLoadUsers;
        private int _locksDisposed;

        private volatile bool _isSchemaResolved = false;
        private bool _hasFtsTable = false;
        private bool _hasTagsFtsTable = false;
        private bool _hasContribsTable = false;
        private bool _hasContribFtsTable = false;
        private bool _hasObjectContribsTable = false;
        private bool _hasObjectContribFtsTable = false;
        private bool _hasObjectOriginsTable = false;
        private bool _hasHashIndex = false;

        public bool HasContributorsTable
        {
            get
            {
                EnsureSchemaResolved();
                return _hasContribsTable;
            }
        }

        public bool HasObjectContributorsTable
        {
            get
            {
                EnsureSchemaResolved();
                return _hasObjectContribsTable;
            }
        }

        public bool HasCommunityLabels
        {
            get
            {
                EnsureSchemaResolved();
                return _colCommunityLabels != "NULL";
            }
        }

        public bool HasCompletionData
        {
            get
            {
                EnsureSchemaResolved();
                return _colCompletion != "NULL";
            }
        }

        public bool HasExtendedSlotProperties
        {
            get
            {
                EnsureSchemaResolved();
                return _colInitiallyLocked != "NULL" && _colIsSubLevel != "NULL" && _colShareable != "NULL";
            }
        }

        private string _colGame = "NULL";
        private string _colDate = "NULL";
        private string _colDesc = "NULL";
        private string _colPlay = "NULL";
        private string _colCompletion = "NULL";
        private string _colHeart = "NULL";
        private string _colYays = "NULL";
        private string _colGenre = "NULL";
        private string _colHash = "NULL";
        private string _colIcon = "NULL";
        private string _colLabels = "NULL";
        private string _colCommunityLabels = "NULL";
        private string _colTags = "NULL";
        private string _colMmPick = "NULL";
        private string _colInitiallyLocked = "NULL";
        private string _colIsSubLevel = "NULL";
        private string _colShareable = "NULL";

        private static readonly FrozenDictionary<string, int> _genreToIntMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
            {"Platformer", 1}, {"Versus", 2}, {"Arcade", 3}, {"Cinematic", 4}, {"Fighter", 5},
            {"RPG", 6}, {"Shooter", 7}, {"Survival", 8}, {"Tutorial", 9}, {"Music", 10},
            {"Vehicle", 11}, {"Social", 12}, {"Sports", 13}, {"Puzzle", 14}
        }.ToFrozenDictionary();

        private static readonly FrozenDictionary<int, string> _intToGenreMap = new Dictionary<int, string> {
            {1, "Platformer"}, {2, "Versus"}, {3, "Arcade"}, {4, "Cinematic"}, {5, "Fighter"},
            {6, "RPG"}, {7, "Shooter"}, {8, "Survival"}, {9, "Tutorial"}, {10, "Music"},
            {11, "Vehicle"}, {12, "Social"}, {13, "Sports"}, {14, "Puzzle"}
        }.ToFrozenDictionary();

        public DatabaseService(string dbPath)
        {
            _dbPath = dbPath;
            _readOnlyConnString = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = true
            }.ConnectionString;
            _memConnString = $"Data Source={_ramDbName};Mode=Memory;Cache=Shared;Pooling=False";
        }

        private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            SqliteConnection conn;
            lock (_memConnLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new OperationCanceledException(token);

                if (LbpArchiveToolkit.Configuration.ConfigManager.LoadDbIntoRam && _keepAliveMemConn != null)
                {
                    conn = new SqliteConnection(_memConnString);
                    try
                    {
                        conn.Open();
                        ApplyConnectionOptimizations(conn, isInMemory: true);
                        return conn;
                    }
                    catch
                    {
                        conn.Dispose();
                        throw;
                    }
                }
            }

            conn = new SqliteConnection(_readOnlyConnString);
            try
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                ApplyConnectionOptimizations(conn, isInMemory: false);
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        private void ApplyConnectionOptimizations(SqliteConnection conn, bool isInMemory = false)
        {
            try
            {
                var handle = conn.Handle;
                if (handle != null && _optimizedHandles.TryGetValue(handle, out _))
                    return;

                string pragmaCmd = "PRAGMA temp_store = MEMORY; PRAGMA cache_size = -64000;";
                if (!isInMemory && LbpArchiveToolkit.Configuration.ConfigManager.UseMemoryMappedIO)
                {
                    pragmaCmd += " PRAGMA mmap_size = 32212254720;";
                }

                using var cmdPragma = new SqliteCommand(pragmaCmd, conn);
                cmdPragma.ExecuteNonQuery();

                if (handle != null)
                    _optimizedHandles.TryAdd(handle, _optimizedSentinel);
            }
            catch (Exception ex)
            {
                LbpArchiveToolkit.LogManager.Log("DatabaseService.ApplyConnectionOptimizations", ex);
            }
        }

        private async Task EnsureRamDbLoadedAsync(IProgress<string>? progress, CancellationToken token = default)
        {
            if (!LbpArchiveToolkit.Configuration.ConfigManager.LoadDbIntoRam) return;

            lock (_memConnLock)
            {
                if (_keepAliveMemConn != null && Volatile.Read(ref _disposed) == 0) return;
            }

            Interlocked.Increment(ref _ramLoadUsers);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new OperationCanceledException(token);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);
                var linkedToken = linkedCts.Token;

                await _ramLoadLock.WaitAsync(linkedToken).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        throw new OperationCanceledException(linkedToken);

                    lock (_memConnLock)
                    {
                        if (_keepAliveMemConn != null) return;
                    }

                    string sizeStr = "the";
                    if (File.Exists(_dbPath))
                    {
                        try
                        {
                            double gbSize = new FileInfo(_dbPath).Length / (1024.0 * 1024.0 * 1024.0);
                            sizeStr = $"{gbSize:F1} GB";
                        }
                        catch { }
                    }
                    progress?.Report($"Loading {sizeStr} database into RAM... (This may take a moment)");

                    await Task.Run(() =>
                    {
                        linkedToken.ThrowIfCancellationRequested();

                        var memConn = new SqliteConnection($"Data Source={_ramDbName};Mode=Memory;Cache=Shared");
                        try
                        {
                            memConn.Open();

                            var builder = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
                            using var diskConn = new SqliteConnection(builder.ConnectionString);
                            diskConn.Open();

                            // Performs an incremental raw page copy from SSD into RAM so cancellation can abort between steps
                            using var backup = SQLitePCL.raw.sqlite3_backup_init(memConn.Handle!, "main", diskConn.Handle!, "main");
                            if (backup.IsInvalid)
                            {
                                int err = SQLitePCL.raw.sqlite3_errcode(memConn.Handle!);
                                SqliteException.ThrowExceptionForRC(err, memConn.Handle);
                            }

                            int lastPct = -1;
                            while (true)
                            {
                                linkedToken.ThrowIfCancellationRequested();
                                int rc = SQLitePCL.raw.sqlite3_backup_step(backup, 4096);
                                if (rc == SQLitePCL.raw.SQLITE_DONE) break;
                                if (rc == SQLitePCL.raw.SQLITE_BUSY || rc == SQLitePCL.raw.SQLITE_LOCKED)
                                {
                                    Thread.Sleep(10);
                                    continue;
                                }
                                if (rc != SQLitePCL.raw.SQLITE_OK)
                                {
                                    SqliteException.ThrowExceptionForRC(rc, memConn.Handle);
                                }

                                int pageCount = SQLitePCL.raw.sqlite3_backup_pagecount(backup);
                                if (pageCount > 0)
                                {
                                    int remaining = SQLitePCL.raw.sqlite3_backup_remaining(backup);
                                    int pct = (int)(((long)(pageCount - remaining) * 100) / pageCount);
                                    if (pct != lastPct)
                                    {
                                        lastPct = pct;
                                        progress?.Report($"Loading {sizeStr} database into RAM... ({pct}%)");
                                    }
                                }
                            }

                            lock (_memConnLock)
                            {
                                if (Volatile.Read(ref _disposed) != 0 || linkedToken.IsCancellationRequested)
                                {
                                    memConn.Close();
                                    memConn.Dispose();
                                    linkedToken.ThrowIfCancellationRequested();
                                    return;
                                }
                                _keepAliveMemConn = memConn;
                            }
                        }
                        catch
                        {
                            memConn.Dispose();
                            throw;
                        }
                    }, linkedToken).ConfigureAwait(false);
                }
                finally
                {
                    _ramLoadLock.Release();
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref _ramLoadUsers) == 0 && Volatile.Read(ref _disposed) != 0)
                {
                    TryDisposeRamLoadResources();
                }
            }
        }

        #endregion

        #region Public API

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

        public async Task<string> GetLevelDescriptionAsync(long levelId, CancellationToken token = default)
        {
            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);
            if (_colDesc == "NULL") return "No description provided.";
            
            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);
            using var cmd = new SqliteCommand($"SELECT {_colDesc} FROM slot WHERE id = @id", conn);
            cmd.Parameters.AddWithValue("@id", levelId);
            
            var result = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
            return result == null || result is DBNull ? "No description provided." : (string)result;
        }

        // Lazy loads heavy un-indexed level details individually (saves upwards of 20MB of GC pressure during bulk loading)
        public async Task FetchLevelDetailsAsync(LevelItem level, CancellationToken token = default, bool includeObjectOrigin = false)
        {
            bool needDetails = level.Hash == null || level.Description == null;
            bool needOrigin = includeObjectOrigin && !level.IsObjectOrigin.HasValue;
            if (!needDetails && !needOrigin) return;

            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);
            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

            string originExpr = (needOrigin && _hasObjectOriginsTable) ? "EXISTS(SELECT 1 FROM object_origins WHERE origin_slot_id = @id)" : "0";
            string q = $"SELECT {_colHash}, {_colIcon}, {_colLabels}, {_colTags}, {_colCommunityLabels}, {_colDesc}, {originExpr} FROM slot WHERE id = @id";
            using var cmd = new SqliteCommand(q, conn);
            cmd.Parameters.AddWithValue("@id", level.Id);

            using var r = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (await r.ReadAsync(token).ConfigureAwait(false))
            {
                level.Hash ??= r.IsDBNull(0) ? "" : (r.GetFieldType(0) == typeof(byte[]) ? Convert.ToHexStringLower(r.GetFieldValue<byte[]>(0)) : r.GetString(0));
                level.IconHash ??= r.IsDBNull(1) ? "" : (r.GetFieldType(1) == typeof(byte[]) ? Convert.ToHexStringLower(r.GetFieldValue<byte[]>(1)) : r.GetString(1));
                level.LabelsBlob ??= r.IsDBNull(2) ? null : r.GetFieldValue<byte[]>(2);
                level.TagsBlob ??= r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3);
                level.CommunityLabelsBlob ??= _colCommunityLabels != "NULL" && !r.IsDBNull(4) ? r.GetFieldValue<byte[]>(4) : null;
                if (level.Description == null)
                {
                    level.Description = _colDesc != "NULL" && !r.IsDBNull(5) ? r.GetString(5) : "";
                }
                if (needOrigin)
                {
                    level.IsObjectOrigin = !r.IsDBNull(6) && r.GetBoolean(6);
                }
            }
        }

        private async Task EnsureHashIndexCreatedAsync(IProgress<string>? progress, CancellationToken token)
        {
            try
            {
                progress?.Report("Building hash index (this will take a few seconds for the first time)...");

                bool useMemDb;
                lock (_memConnLock)
                {
                    useMemDb = LbpArchiveToolkit.Configuration.ConfigManager.LoadDbIntoRam && _keepAliveMemConn != null;
                }

                if (!useMemDb)
                {
                    SqliteConnection.ClearAllPools();
                }

                string writeConnString = useMemDb
                    ? _memConnString
                    : new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ConnectionString;

                using var indexConn = new SqliteConnection(writeConnString);
                await indexConn.OpenAsync(token).ConfigureAwait(false);
                ApplyConnectionOptimizations(indexConn, isInMemory: useMemDb);
                using var cmdIndex = new SqliteCommand($"CREATE INDEX IF NOT EXISTS idx_slot_hash ON slot({_colHash})", indexConn);
                await cmdIndex.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                _hasHashIndex = true;
                progress?.Report("Hash index built successfully. Searching...");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall back gracefully if the DB file is restricted (read-only)
                LbpArchiveToolkit.LogManager.Log("DatabaseService.SearchLevelsAsync (Build Hash Index)", ex);
                progress?.Report("Failed to build hash index. Falling back to slow scan...");
            }
        }

        public async IAsyncEnumerable<LevelItem> SearchLevelsAsync(string keyword, bool exact, bool searchDesc, int gameFilter, string? genreFilter, string? limitFilter, HashSet<long> savedLevels, HashSet<long> heartedLevels, HashSet<long> playlistLevels, AdvancedSearchCriteria advanced, IProgress<string>? progress = null, bool searchContributions = false, bool searchObjects = false, bool searchById = false, bool searchByHash = false, bool randomSingle = false, [EnumeratorCancellation] CancellationToken token = default)
        {
            if (!File.Exists(_dbPath)) throw new FileNotFoundException($"Could not find '{_dbPath}'");

            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);

            // Copy disk database into RAM if requested
            if (LbpArchiveToolkit.Configuration.ConfigManager.LoadDbIntoRam)
            {
                await EnsureRamDbLoadedAsync(progress, token).ConfigureAwait(false);
            }

            bool hasKeyword = !string.IsNullOrWhiteSpace(keyword);
            long searchIdVal = 0;
            bool isIdSearch = searchById && hasKeyword && long.TryParse(keyword.Trim(), out searchIdVal);
            bool isHashSearch = searchByHash && hasKeyword;

            if (isHashSearch && _colHash != "NULL" && !_hasHashIndex)
            {
                await EnsureHashIndexCreatedAsync(progress, token).ConfigureAwait(false);
            }

            // Route standard SQL queries to whichever database source was resolved
            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

            long reqL0 = 0, reqL1 = 0;
            var labelTags = LabelParser.GetTags();
            foreach (var reqLabel in advanced.RequiredLabels)
            {
                for (int i = 0; i < labelTags.Count; i++)
                {
                    if (labelTags[i] == reqLabel)
                    {
                        if (i < 64) reqL0 |= (1L << i); else reqL1 |= (1L << (i - 64));
                        break;
                    }
                }
            }

            long reqT0 = 0, reqT1 = 0;
            foreach (var reqTag in advanced.RequiredTags)
            {
                int i = GetTagIndex(reqTag);
                if (i >= 0)
                {
                    if (i < 64) reqT0 |= (1L << i); else reqT1 |= (1L << (i - 64));
                }
            }

            var queryBuilder = new StringBuilder();
            var parameters = new List<SqliteParameter>();

            bool hasTagsFilter = advanced.RequiredLabels.Count > 0 || advanced.RequiredTags.Count > 0 || advanced.IsTeamPick;
            bool useFtsForTags = hasTagsFilter && _hasTagsFtsTable && !hasKeyword;
            bool searchContribsActive = searchContributions && hasKeyword && !isIdSearch && !isHashSearch;
            bool searchObjectsActive = searchObjects && hasKeyword && !isIdSearch && !isHashSearch;
            bool isFtsContext = (_hasFtsTable && ((hasKeyword && !isIdSearch && !isHashSearch) || useFtsForTags)) || searchContribsActive || searchObjectsActive;
            string pfx = isFtsContext ? "s." : "";
            string SafeCol(string col) => col == "NULL" ? "NULL" : $"{pfx}{col}";

            queryBuilder.Append("SELECT ")
                        .Append(pfx).Append("id, ")
                        .Append(pfx).Append("npHandle, ")
                        .Append(pfx).Append("name, ")
                        .Append(SafeCol(_colGame)).Append(", ")
                        .Append(SafeCol(_colDate)).Append(", ")
                        .Append(SafeCol(_colPlay)).Append(", ")
                        .Append(SafeCol(_colCompletion)).Append(", ")
                        .Append(SafeCol(_colHeart)).Append(", ")
                        .Append(SafeCol(_colGenre)).Append(", ")
                        .Append(SafeCol(_colHash)).Append(", ")
                        .Append(SafeCol(_colIcon)).Append(", ")
                        .Append(SafeCol(_colMmPick)).Append(", ")
                        .Append(SafeCol(_colLabels)).Append(", ")
                        .Append(SafeCol(_colTags)).Append(", ")
                        .Append(SafeCol(_colCommunityLabels)).Append(", ")
                        .Append(SafeCol(_colInitiallyLocked)).Append(", ")
                        .Append(SafeCol(_colIsSubLevel)).Append(", ")
                        .Append(SafeCol(_colShareable)).Append(", ")
                        .Append(SafeCol(_colYays));

            queryBuilder.Append(" FROM slot ");

            if (isFtsContext)
            {
                queryBuilder.Append("s ");

                if (hasKeyword && !searchContribsActive && !searchObjectsActive)
                    queryBuilder.Append("INNER JOIN slot_fts f ON s.id = f.id ");


                if (useFtsForTags)
                    queryBuilder.Append("INNER JOIN slot_tags_fts tf ON s.id = tf.rowid ");

                queryBuilder.Append("WHERE 1=1 ");

                if (hasKeyword)
                {
                    queryBuilder.Append("AND ");
                    if (isIdSearch)
                    {
                        queryBuilder.Append($"s.id = @searchIdVal ");
                        parameters.Add(new SqliteParameter("@searchIdVal", searchIdVal));
                    }
                    else if (isHashSearch && _colHash != "NULL")
                    {
                        string hexStr = keyword.Trim();
                        byte[]? hashBytes = null;
                        try { if (hexStr.Length == 40) hashBytes = Convert.FromHexString(hexStr); } catch { }

                        if (hashBytes != null)
                        {
                            queryBuilder.Append($"(s.{_colHash} = @searchHashVal OR s.{_colHash} = @searchHashStr) ");
                            parameters.Add(new SqliteParameter("@searchHashVal", hashBytes));
                            parameters.Add(new SqliteParameter("@searchHashStr", hexStr.ToLowerInvariant()));
                        }
                        else
                        {
                            queryBuilder.Append($"s.{_colHash} = @searchHashVal ");
                            parameters.Add(new SqliteParameter("@searchHashVal", hexStr.ToLowerInvariant()));
                        }
                    }
                    else if (searchContribsActive)
                    {
                        if (_hasContribFtsTable)
                            BuildContribFtsSearchCondition(queryBuilder, parameters, keyword, exact);
                        else if (_hasContribsTable)
                            BuildContribSearchCondition(queryBuilder, parameters, keyword, exact);
                        else
                            queryBuilder.Append("1=0 "); // Fallback if no tables exist
                    }
                    else if (searchObjectsActive)
                    {
                        if (_hasObjectContribFtsTable)
                            BuildObjectFtsSearchCondition(queryBuilder, parameters, keyword, exact);
                        else if (_hasObjectContribsTable)
                            BuildObjectSearchCondition(queryBuilder, parameters, keyword, exact);
                        else
                            queryBuilder.Append("1=0 "); // Fallback if no tables exist
                    }
                    else
                    {
                        BuildFtsSearchCondition(queryBuilder, parameters, keyword, exact, searchDesc);
                    }
                }

                if (useFtsForTags)
                {
                    List<string> tagTokens = [with(capacity: advanced.RequiredLabels.Count + advanced.RequiredTags.Count + 1)];
                    foreach (var l in advanced.RequiredLabels)
                    {
                        // 'l' is already the raw tag at this point (e.g. "LABEL_SINGLE_PLAYER")
                        string ftsTag = l.Replace("LABEL_", "").Replace("_", "");
                        if (advanced.LabelMatchMode == 1)
                            tagTokens.Add($"\"LBL_{ftsTag}\"");
                        else if (advanced.LabelMatchMode == 2)
                            tagTokens.Add($"\"COMM_LBL_{ftsTag}\"");
                        else
                            tagTokens.Add($"(\"LBL_{ftsTag}\" OR \"COMM_LBL_{ftsTag}\")");
                    }
                    foreach (var t in advanced.RequiredTags) tagTokens.Add($"\"TAG_{t.Replace(" ", "")}\"");
                    if (advanced.IsTeamPick) tagTokens.Add("\"MM_PICK\"");

                    queryBuilder.Append(" AND slot_tags_fts MATCH @tagMatch");
                    parameters.Add(new SqliteParameter("@tagMatch", string.Join(" AND ", tagTokens)));
                }
            }
            else
            {
                queryBuilder.Append("WHERE 1=1 ");
                if (isIdSearch)
                {
                    queryBuilder.Append($"AND {pfx}id = @searchIdVal ");
                    parameters.Add(new SqliteParameter("@searchIdVal", searchIdVal));
                }
                else if (isHashSearch && _colHash != "NULL")
                {
                    string hexStr = keyword.Trim();
                    byte[]? hashBytes = null;
                    try { if (hexStr.Length == 40) hashBytes = Convert.FromHexString(hexStr); } catch { }

                    if (hashBytes != null)
                    {
                        queryBuilder.Append($"AND ({pfx}{_colHash} = @searchHashVal OR {pfx}{_colHash} = @searchHashStr) ");
                        parameters.Add(new SqliteParameter("@searchHashVal", hashBytes));
                        parameters.Add(new SqliteParameter("@searchHashStr", hexStr.ToLowerInvariant()));
                    }
                    else
                    {
                        queryBuilder.Append($"AND {pfx}{_colHash} = @searchHashVal ");
                        parameters.Add(new SqliteParameter("@searchHashVal", hexStr.ToLowerInvariant()));
                    }
                }
                else if (hasKeyword)
                {
                    queryBuilder.Append("AND ");
                    BuildSearchCondition(queryBuilder, parameters, keyword, exact, searchDesc);
                }
            }

            BuildFilters(queryBuilder, parameters, gameFilter, genreFilter, pfx, advanced, reqL0, reqL1, reqT0, reqT1, useFtsForTags);

            if (!string.IsNullOrWhiteSpace(advanced.ExcludedCreators))
            {
                var creators = advanced.ExcludedCreators.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (creators.Length > 0)
                {
                    var creatorParams = new List<string>();
                    for (int i = 0; i < creators.Length; i++)
                    {
                        string paramName = $"@excr{i}";
                        creatorParams.Add(paramName);
                        parameters.Add(new SqliteParameter(paramName, creators[i]));
                    }
                    queryBuilder.Append($" AND {pfx}npHandle NOT IN ({string.Join(", ", creatorParams)})");
                }
            }

            if (_hasContribsTable && !string.IsNullOrWhiteSpace(advanced.ExcludedContributors))
            {
                var contribs = advanced.ExcludedContributors.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (contribs.Length > 0)
                {
                    var contribParams = new List<string>();
                    for (int i = 0; i < contribs.Length; i++)
                    {
                        string paramName = $"@excontrib{i}";
                        contribParams.Add(paramName);
                        parameters.Add(new SqliteParameter(paramName, contribs[i]));
                    }
                    queryBuilder.Append($" AND NOT EXISTS (SELECT 1 FROM level_contributors c WHERE c.slot_id = {pfx}id AND c.npHandle IN ({string.Join(", ", contribParams)}))");
                }
            }

            if (_hasObjectContribsTable && !string.IsNullOrWhiteSpace(advanced.ExcludedObjectContributors))
            {
                var objContribs = advanced.ExcludedObjectContributors.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (objContribs.Length > 0)
                {
                    var objContribParams = new List<string>();
                    for (int i = 0; i < objContribs.Length; i++)
                    {
                        string paramName = $"@exobjcontrib{i}";
                        objContribParams.Add(paramName);
                        parameters.Add(new SqliteParameter(paramName, objContribs[i]));
                    }
                    queryBuilder.Append($" AND NOT EXISTS (SELECT 1 FROM object_contributors oc WHERE oc.slot_id = {pfx}id AND oc.npHandle IN ({string.Join(", ", objContribParams)}))");
                }
            }

            long exL0 = 0, exL1 = 0;
            foreach (var reqLabel in advanced.ExcludedLabels)
            {
                for (int i = 0; i < labelTags.Count; i++)
                {
                    if (labelTags[i] == reqLabel)
                    {
                        if (i < 64) exL0 |= (1L << i); else exL1 |= (1L << (i - 64));
                        break;
                    }
                }
            }

            long exT0 = 0, exT1 = 0;
            foreach (var reqTag in advanced.ExcludedTags)
            {
                int i = GetTagIndex(reqTag);
                if (i >= 0)
                {
                    if (i < 64) exT0 |= (1L << i); else exT1 |= (1L << (i - 64));
                }
            }

            bool needsCSharpExclusionFiltering = exL0 != 0 || exL1 != 0 || exT0 != 0 || exT1 != 0 || advanced.PublishedAfter.HasValue || advanced.PublishedBefore.HasValue || advanced.ExcludeTeamPick;

            bool isAllLimit = (limitFilter == "All" || string.IsNullOrEmpty(limitFilter));
            bool needsCSharpFiltering = (!useFtsForTags && (reqL0 != 0 || reqL1 != 0 || reqT0 != 0 || reqT1 != 0)) || needsCSharpExclusionFiltering;
            int parsedLimit = int.MaxValue;

            if (randomSingle)
            {
                if (!needsCSharpFiltering)
                {
                    // Fast subquery: Grab a huge pool of 20,000 matches instantly, then let SQLite pick 1 at random.
                    string baseQuery = queryBuilder.ToString();
                    string limitClause = "";

                    if (_hasFtsTable && hasKeyword && !searchContribsActive && !searchObjectsActive && !isIdSearch && !isHashSearch)
                        limitClause = " ORDER BY f.rank LIMIT 20000";
                    else if (_colHeart != "NULL")
                        limitClause = $" ORDER BY {SafeCol(_colHeart)} DESC LIMIT 20000";
                    else
                        limitClause = " LIMIT 20000";

                    queryBuilder.Clear();
                    queryBuilder.Append($"SELECT * FROM ({baseQuery}{limitClause}) ORDER BY RANDOM() LIMIT 1");
                }
                else
                {
                    // If C# filtering is needed, we must pass the 20k pool back to C# to be randomized there.
                    if (_hasFtsTable && hasKeyword && !searchContribsActive && !searchObjectsActive && !isIdSearch && !isHashSearch)
                        queryBuilder.Append(" ORDER BY f.rank LIMIT 20000");
                    else if (_colHeart != "NULL")
                        queryBuilder.Append($" ORDER BY {SafeCol(_colHeart)} DESC LIMIT 20000");
                    else
                        queryBuilder.Append(" LIMIT 20000");
                }
            }
            else
            {
                if (_hasFtsTable && hasKeyword && !searchContribsActive && !searchObjectsActive && !isIdSearch && !isHashSearch)
                {
                    if (isAllLimit)
                    {
                        queryBuilder.Append(" ORDER BY f.rank");
                    }
                    else if (_colHeart != "NULL")
                    {
                        queryBuilder.Append($" ORDER BY {SafeCol(_colHeart)} DESC");
                    }
                    else
                    {
                        queryBuilder.Append(" ORDER BY f.rank");
                    }
                }
                else if (_colHeart != "NULL")
                {
                    queryBuilder.Append($" ORDER BY {SafeCol(_colHeart)} DESC");
                }

                if (isHashSearch || isIdSearch)
                {
                    parsedLimit = 1;
                    if (!needsCSharpFiltering)
                    {
                        queryBuilder.Append(" LIMIT 1");
                    }
                }
                else if (!isAllLimit && int.TryParse(limitFilter, out parsedLimit))
                {
                    if (!needsCSharpFiltering)
                    {
                        queryBuilder.Append($" LIMIT {parsedLimit}");
                    }
                }
            }

            using var cmd = new SqliteCommand(queryBuilder.ToString(), conn);

            foreach (var param in parameters)
            {
                cmd.Parameters.Add(param);
            }

            // String pooling buffers
            var creatorCache = new Dictionary<string, string>();
            var dateCache = new Dictionary<string, string>();
            var nameCache = new Dictionary<string, string>();

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            
            byte[] sharedBlobBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256);
            try
            {
                void ReadBitmask(int colIndex, out long mask0, out long mask1)
                {
                    mask0 = 0; mask1 = 0;
                    if (!reader.IsDBNull(colIndex))
                    {
                        long bytesRead = reader.GetBytes(colIndex, 0, sharedBlobBuffer, 0, 256);
                        int len = (int)bytesRead;
                        if (len >= 8)
                        {
                            mask0 = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(sharedBlobBuffer.AsSpan(len - 8, 8));
                            int remaining = len - 8;
                            if (remaining > 0)
                            {
                                Span<byte> temp = stackalloc byte[8];
                                sharedBlobBuffer.AsSpan(0, remaining).CopyTo(temp.Slice(8 - remaining));
                                mask1 = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(temp);
                            }
                        }
                        else if (len > 0)
                        {
                            Span<byte> temp = stackalloc byte[8];
                            sharedBlobBuffer.AsSpan(0, len).CopyTo(temp.Slice(8 - len));
                            mask0 = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(temp);
                        }
                    }
                }

                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    long id = reader.GetInt64(0);

                    if (needsCSharpFiltering)
                    {
                        if (reqL0 != 0 || reqL1 != 0)
                        {
                            ReadBitmask(12, out long l0, out long l1);
                            
                            long cL0 = 0, cL1 = 0;
                            if (_colCommunityLabels != "NULL")
                            {
                                ReadBitmask(14, out cL0, out cL1);
                            }

                            long combinedL0 = 0, combinedL1 = 0;
                            if (advanced.LabelMatchMode == 1) { combinedL0 = l0; combinedL1 = l1; }
                            else if (advanced.LabelMatchMode == 2) { combinedL0 = cL0; combinedL1 = cL1; }
                            else { combinedL0 = l0 | cL0; combinedL1 = l1 | cL1; }

                            if ((combinedL0 & reqL0) != reqL0 || (combinedL1 & reqL1) != reqL1)
                            {
                                continue;
                            }
                        }

                        if ((reqT0 != 0 || reqT1 != 0) && _colTags != "NULL")
                        {
                            ReadBitmask(13, out long t0, out long t1);
                            if ((t0 & reqT0) != reqT0 || (t1 & reqT1) != reqT1)
                            {
                                continue;
                            }
                        }

                        if (exL0 != 0 || exL1 != 0)
                        {
                            ReadBitmask(12, out long l0, out long l1);
                            
                            long cL0 = 0, cL1 = 0;
                            if (_colCommunityLabels != "NULL")
                            {
                                ReadBitmask(14, out cL0, out cL1);
                            }

                            long combinedL0 = 0, combinedL1 = 0;
                            if (advanced.LabelMatchMode == 1) { combinedL0 = l0; combinedL1 = l1; }
                            else if (advanced.LabelMatchMode == 2) { combinedL0 = cL0; combinedL1 = cL1; }
                            else { combinedL0 = l0 | cL0; combinedL1 = l1 | cL1; }

                            if ((combinedL0 & exL0) != 0 || (combinedL1 & exL1) != 0)
                            {
                                continue;
                            }
                        }

                        if ((exT0 != 0 || exT1 != 0) && _colTags != "NULL")
                        {
                            ReadBitmask(13, out long t0, out long t1);
                            if ((t0 & exT0) != 0 || (t1 & exT1) != 0)
                            {
                                continue;
                            }
                        }

                        if (advanced.PublishedAfter.HasValue || advanced.PublishedBefore.HasValue)
                        {
                            if (!reader.IsDBNull(4))
                            {
                                string? rawDate = FormatDate(reader.GetValue(4));
                                if (DateTime.TryParse(rawDate, out DateTime parsedDate))
                                {
                                    if (advanced.PublishedAfter.HasValue && parsedDate < advanced.PublishedAfter.Value) continue;
                                    if (advanced.PublishedBefore.HasValue && parsedDate > advanced.PublishedBefore.Value) continue;
                                }
                            }
                        }

                        if (advanced.ExcludeTeamPick && !reader.IsDBNull(11) && reader.GetBoolean(11))
                        {
                            continue;
                        }
                    }

                bool isSaved = savedLevels.Contains(id);
                bool isHearted = heartedLevels.Contains(id);
                bool isPlaylisted = playlistLevels.Contains(id);

                string savedStr = "";
                if (isSaved) savedStr += "✓";
                if (isHearted) savedStr += (savedStr.Length > 0 ? " ♥" : "♥");
                if (isPlaylisted) savedStr += (savedStr.Length > 0 ? " ▶" : "▶");

                string creator = "Unknown";
                if (!reader.IsDBNull(1))
                {
                    int len = (int)reader.GetChars(1, 0, null, 0, 0);
                    char[] buffer = System.Buffers.ArrayPool<char>.Shared.Rent(len);
                    try
                    {
                        reader.GetChars(1, 0, buffer, 0, len);
                        var span = buffer.AsSpan(0, len);

                        var altCache = creatorCache.GetAlternateLookup<ReadOnlySpan<char>>();
                        if (altCache.TryGetValue(span, out var cachedCreator) && cachedCreator != null)
                        {
                            creator = cachedCreator;
                        }
                        else
                        {
                            creator = new string(span);
                            creatorCache[creator] = creator;
                        }
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<char>.Shared.Return(buffer);
                    }
                }

                string levelName = "Unknown";
                if (!reader.IsDBNull(2))
                {
                    int len = (int)reader.GetChars(2, 0, null, 0, 0);
                    char[] buffer = System.Buffers.ArrayPool<char>.Shared.Rent(len);
                    try
                    {
                        reader.GetChars(2, 0, buffer, 0, len);
                        var span = buffer.AsSpan(0, len);

                        var altCache = nameCache.GetAlternateLookup<ReadOnlySpan<char>>();
                        if (altCache.TryGetValue(span, out var cachedName) && cachedName != null)
                        {
                            levelName = cachedName;
                        }
                        else
                        {
                            levelName = new string(span);
                            nameCache[levelName] = levelName;
                        }
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<char>.Shared.Return(buffer);
                    }
                }

                int gameInt = reader.IsDBNull(3) ? -1 : reader.GetInt32(3);
                string gameStr = gameInt switch
                {
                    0 => "LBP1",
                    1 => "LBP2",
                    2 => "LBP3",
                    _ => "Unk"
                };

                string date = "Unknown";
                if (!reader.IsDBNull(4))
                {
                    string? raw = FormatDate(reader.GetValue(4));
                    if (raw != null)
                    {
                        if (dateCache.TryGetValue(raw, out var cachedDate) && cachedDate != null)
                        {
                            date = cachedDate;
                        }
                        else
                        {
                            dateCache[raw] = raw;
                            date = raw;
                        }
                    }
                }

                // Data Virtualization Approach:
                // We construct the core visual bindings, but drastically drop the GC payload by 
                // deferring Hash and Blob (256+ bytes EACH) extraction entirely until the user clicks a row.
                var levelItem = new LevelItem
                {
                    Id = id,
                    Saved = savedStr,
                    Creator = creator,
                    LevelName = levelName,
                    Game = gameStr,
                    Date = date,
                    Description = null, 
                    Plays = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                    Clears = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                    Hearts = reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                    Genre = reader.IsDBNull(8) ? "Unknown" : (reader.GetFieldType(8) == typeof(long) ? _intToGenreMap.GetValueOrDefault(reader.GetInt32(8), "Unknown") : MapGenreToString(reader.GetValue(8))),
                    Hash = null,
                    IconHash = null,
                    IsMmPick = reader.IsDBNull(11) ? false : reader.GetBoolean(11),
                    LabelsBlob = null,
                    TagsBlob = null,
                    CommunityLabelsBlob = null,
                    IsLocked = !reader.IsDBNull(15) && reader.GetBoolean(15),
                    IsSubLevel = !reader.IsDBNull(16) && reader.GetBoolean(16),
                    IsShareable = reader.IsDBNull(17) || reader.GetBoolean(17),
                    Yays = reader.FieldCount > 18 ? (reader.IsDBNull(18) ? 0 : reader.GetInt32(18)) : 0
                };

                yield return levelItem;

		if (randomSingle && !needsCSharpFiltering)
		{
    		    break; 
		}

                if (needsCSharpFiltering && !randomSingle)
                {
                    parsedLimit--;
                    if (parsedLimit <= 0) break;
                }
            }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(sharedBlobBuffer);
            }
        }

        public async Task<List<UserItem>> SearchUsersAsync(string keyword, bool exact, string? limitFilter, bool randomSingle = false, CancellationToken token = default)
        {
            return await Task.Run(async () =>
            {
                var items = new List<UserItem>();
                if (!File.Exists(_dbPath)) throw new FileNotFoundException($"Could not find '{_dbPath}'");

                EnsureSchemaResolved();

                if (LbpArchiveToolkit.Configuration.ConfigManager.LoadDbIntoRam)
                {
                    await EnsureRamDbLoadedAsync(null, token).ConfigureAwait(false);
                }

                using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

                var queryBuilder = new StringBuilder();
                var parameters = new List<SqliteParameter>();

                queryBuilder.Append("SELECT npHandle, icon, heartCount, lbp1UsedSlots, lbp2UsedSlots, lbp3UsedSlots FROM user WHERE 1=1 ");

                bool hasKeyword = !string.IsNullOrWhiteSpace(keyword);
                if (hasKeyword)
                {
                    queryBuilder.Append("AND ");
                    if (exact)
                    {
                        queryBuilder.Append("npHandle LIKE @k");
                        parameters.Add(new SqliteParameter("@k", $"%{keyword}%"));
                    }
                    else
                    {
                        var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var conds = new List<string>();
                        for (int i = 0; i < words.Length; i++)
                        {
                            conds.Add("npHandle LIKE @w" + i);
                            parameters.Add(new SqliteParameter("@w" + i, $"%{words[i]}%"));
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

                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {

                    items.Add(new UserItem
                    {
                        NpHandle = reader.IsDBNull(0) ? "Unknown" : reader.GetString(0),
                        IconHash = reader.IsDBNull(1) ? "" : GetHashString(reader.GetValue(1)),
                        HeartCount = reader.IsDBNull(2) ? 0 : reader.GetInt64(2),
                        Lbp1UsedSlots = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                        Lbp2UsedSlots = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                        Lbp3UsedSlots = reader.IsDBNull(5) ? 0 : reader.GetInt32(5)
                    });
                }
                return items;
            });
        }

        private static readonly FrozenSet<string> _actualGenres = [
            with(StringComparer.OrdinalIgnoreCase),
            "Arcade", "Cinematic", "Driving", "Fighter", "FirstOrThirdPerson",
            "Gallery", "MiniGames", "Multiplayer", "Platform", "PlatformerRaces",
            "PlatformShooter", "Puzzle", "RPG", "Shooter", "Social", "Sports",
            "Story", "Strategy", "SurvivalChallenge", "TOP_DOWN", "Tutorial",
            "UniquePlatformer", "VehicleShooter"
        ];

        public async ValueTask GetAutocompleteSuggestionsAsync(string prefix, bool isUserSearch, List<AutoCompleteResult> buffer, CancellationToken token = default)
        {
            buffer.Clear();
            if (string.IsNullOrWhiteSpace(prefix) || prefix.Length < 2) return;

            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);

            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

            string query;
            if (isUserSearch)
            {
                query = "SELECT npHandle FROM user WHERE npHandle LIKE @prefix GROUP BY npHandle ORDER BY MAX(heartCount) DESC LIMIT 10";
            }
            else
            {
                // Prefer sorting by Hearts, fallback to Plays if Hearts aren't mapped
                string orderBy = "";
                if (_colHeart != "NULL") orderBy = $"ORDER BY MAX(s.{_colHeart}) DESC";
                else if (_colPlay != "NULL") orderBy = $"ORDER BY MAX(s.{_colPlay}) DESC";

                if (_hasFtsTable)
                {
                    // FTS5 prefix matching reduces the pool instantly, allowing the ORDER BY clause 
                    // to sort a tiny subset in memory without any performance penalty.
                    query = $"SELECT MIN(s.id), s.name, s.npHandle FROM slot s INNER JOIN slot_fts f ON s.id = f.id WHERE f.name MATCH '^\"' || @safePrefix || '\"*' GROUP BY s.name, s.npHandle {orderBy} LIMIT 10";
                }
                else
                {
                    query = $"SELECT MIN(s.id), s.name, s.npHandle FROM slot s WHERE s.name LIKE @prefix GROUP BY s.name, s.npHandle {orderBy} LIMIT 10";
                }
            }

            using var cmd = new SqliteCommand(query, conn);
            cmd.Parameters.AddWithValue("@prefix", prefix + "%");
            cmd.Parameters.AddWithValue("@safePrefix", SanitizeFts(prefix));

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (isUserSearch)
                {
                    if (!reader.IsDBNull(0))
                    {
                        string name = reader.GetString(0);
                        buffer.Add(new AutoCompleteResult(name, name, 1));
                    }
                }
                else
                {
                    long id = reader.GetInt64(0);
                    string name = reader.IsDBNull(1) ? "Unknown" : reader.GetString(1);
                    string creator = reader.IsDBNull(2) ? "Unknown" : reader.GetString(2);
                    
                    // 4 is the SearchTypeIndex for "Level ID"
                    buffer.Add(new AutoCompleteResult($"{name} (by {creator})", id.ToString(), 4));
                }
            }
        }

        public async Task<List<string>> GetContributorsAsync(long slotId, CancellationToken token = default)
        {
            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);
            var list = new List<string>();
            if (!_hasContribsTable) return list;

            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

            using var cmd = new SqliteCommand("SELECT npHandle FROM level_contributors WHERE slot_id = @id ORDER BY npHandle ASC", conn);
            cmd.Parameters.AddWithValue("@id", slotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(reader.GetString(0));
            }
            return list;
        }

        public async Task<List<string>> GetObjectContributorsAsync(long slotId, CancellationToken token = default)
        {
            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);
            var list = new List<string>();
            if (!_hasObjectContribsTable) return list;

            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

            using var cmd = new SqliteCommand("SELECT npHandle FROM object_contributors WHERE slot_id = @id ORDER BY npHandle ASC", conn);
            cmd.Parameters.AddWithValue("@id", slotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(reader.GetString(0));
            }
            return list;
        }

        public async Task<List<(long id, string name)>> GetLevelsUsingObjectsFromAsync(long originSlotId, CancellationToken token = default)
        {
            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);
            var list = new List<(long id, string name)>();
            if (!_hasObjectOriginsTable) return list;

            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

            // Limit to 500 to prevent massive text rendering from crashing the UI
            using var cmd = new SqliteCommand("SELECT s.id, s.name FROM object_origins oo JOIN slot s ON oo.slot_id = s.id WHERE oo.origin_slot_id = @id ORDER BY oo.object_count DESC LIMIT 500", conn);
            cmd.Parameters.AddWithValue("@id", originSlotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add((reader.GetInt64(0), reader.IsDBNull(1) ? "Unknown" : reader.GetString(1)));
            }
            return list;
        }

        public async Task<List<(long id, string name)>> GetObjectOriginsAsync(long slotId, CancellationToken token = default)
        {
            await Task.Run(() => EnsureSchemaResolved()).ConfigureAwait(false);
            var list = new List<(long id, string name)>();
            if (!_hasObjectOriginsTable) return list;

            using var conn = await OpenConnectionAsync(token).ConfigureAwait(false);

            using var cmd = new SqliteCommand("SELECT s.id, s.name FROM object_origins oo JOIN slot s ON oo.origin_slot_id = s.id WHERE oo.slot_id = @id ORDER BY oo.object_count DESC", conn);
            cmd.Parameters.AddWithValue("@id", slotId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add((reader.GetInt64(0), reader.IsDBNull(1) ? "Unknown" : reader.GetString(1)));
            }
            return list;
        }

        public Task<HashSet<string>> GetGenresAsync()
        {
            // Instantly return the statically known genres to avoid the 1-2 second startup delay
            return Task.FromResult(new HashSet<string>(_actualGenres));
        }

        #endregion

        #region SQL Query Builders

        private static readonly System.Buffers.SearchValues<char> _ftsBadChars = System.Buffers.SearchValues.Create("^*()[]{}:;+'\"");

        private static string SanitizeFts(string input)
        {
            // Fast path: No bad chars? Return the exact same string reference.
            if (input.AsSpan().IndexOfAny(_ftsBadChars) == -1) 
                return input;

            int badCount = 0;
            foreach (char c in input) 
                if (_ftsBadChars.Contains(c)) badCount++;

            // Zero-allocation string creation
            return string.Create(input.Length - badCount, input, (span, state) => {
                int i = 0;
                foreach (char c in state) 
                    if (!_ftsBadChars.Contains(c)) span[i++] = c;
            });
        }

        private void BuildSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string keyword, bool exact, bool searchDesc)
        {
            bool hasDesc = searchDesc && _colDesc != "NULL";

            if (exact)
            {
                string cond = hasDesc ? $"(name LIKE @k OR npHandle LIKE @k OR {_colDesc} LIKE @k)" : "(name LIKE @k OR npHandle LIKE @k)";
                query.Append(cond);
                parameters.Add(new SqliteParameter("@k", $"%{keyword}%"));
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var conds = new List<string>();

                for (int i = 0; i < words.Length; i++)
                {
                    conds.Add(hasDesc ? $"(name LIKE @w{i} OR npHandle LIKE @w{i} OR {_colDesc} LIKE @w{i})" : $"(name LIKE @w{i} OR npHandle LIKE @w{i})");
                    parameters.Add(new SqliteParameter($"@w{i}", $"%{words[i]}%"));
                }

                query.Append(string.Join(" AND ", conds));
            }
        }

        private void BuildFtsSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string keyword, bool exact, bool searchDesc)
        {
            string matchTerm = "";
            string Sanitize(string s) => SanitizeFts(s);

            if (exact)
            {
                matchTerm = $"\"{Sanitize(keyword)}\"*";
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var safeWords = new List<string>();

                foreach (var w in words) safeWords.Add($"\"{Sanitize(w)}\"*");

                matchTerm = string.Join(" AND ", safeWords);
            }

            if (!searchDesc)
            {
                matchTerm = $"{{name npHandle}} : ({matchTerm})";
            }

            query.Append("slot_fts MATCH @match");
            parameters.Add(new SqliteParameter("@match", matchTerm));
        }

        private void BuildContribFtsSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string keyword, bool exact)
        {
            string matchTerm = "";
            string Sanitize(string s) => SanitizeFts(s);

            if (exact)
            {
                matchTerm = $"\"{Sanitize(keyword)}\"*";
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var safeWords = new List<string>();
                foreach (var w in words) safeWords.Add($"\"{Sanitize(w)}\"*");
                matchTerm = string.Join(" AND ", safeWords);
            }

            query.Append("s.id IN (SELECT slot_id FROM level_contributors_fts WHERE level_contributors_fts MATCH @matchContrib) ");
            parameters.Add(new SqliteParameter("@matchContrib", matchTerm));
        }

        private void BuildContribSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string keyword, bool exact)
        {
            if (exact)
            {
                query.Append("s.id IN (SELECT slot_id FROM level_contributors WHERE npHandle LIKE @kContrib) ");
                parameters.Add(new SqliteParameter("@kContrib", $"%{keyword}%"));
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var conds = new List<string>();
                for (int i = 0; i < words.Length; i++)
                {
                    conds.Add($"npHandle LIKE @wContrib{i}");
                    parameters.Add(new SqliteParameter($"@wContrib{i}", $"%{words[i]}%"));
                }
                query.Append("s.id IN (SELECT slot_id FROM level_contributors WHERE " + string.Join(" AND ", conds) + ") ");
            }
        }

        private void BuildObjectFtsSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string keyword, bool exact)
        {
            string matchTerm = "";
            string Sanitize(string s) => SanitizeFts(s);

            if (exact)
            {
                matchTerm = $"\"{Sanitize(keyword)}\"*";
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var safeWords = new List<string>();
                foreach (var w in words) safeWords.Add($"\"{Sanitize(w)}\"*");
                matchTerm = string.Join(" AND ", safeWords);
            }

            query.Append("s.id IN (SELECT slot_id FROM object_contributors_fts WHERE object_contributors_fts MATCH @matchObjContrib) ");
            parameters.Add(new SqliteParameter("@matchObjContrib", matchTerm));
        }

        private void BuildObjectSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string keyword, bool exact)
        {
            if (exact)
            {
                query.Append("s.id IN (SELECT slot_id FROM object_contributors WHERE npHandle LIKE @kObjContrib) ");
                parameters.Add(new SqliteParameter("@kObjContrib", $"%{keyword}%"));
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var conds = new List<string>();
                for (int i = 0; i < words.Length; i++)
                {
                    conds.Add($"npHandle LIKE @wObjContrib{i}");
                    parameters.Add(new SqliteParameter($"@wObjContrib{i}", $"%{words[i]}%"));
                }
                query.Append("s.id IN (SELECT slot_id FROM object_contributors WHERE " + string.Join(" AND ", conds) + ") ");
            }
        }

        private void BuildFilters(StringBuilder query, List<SqliteParameter> parameters, int gameFilter, string? genreFilter, string pfx, AdvancedSearchCriteria advanced, long reqL0, long reqL1, long reqT0, long reqT1, bool useFtsForTags)
        {
            if (gameFilter > 0 && _colGame != "NULL")
            {
                query.Append($" AND {pfx}{_colGame} = @game");
                parameters.Add(new SqliteParameter("@game", gameFilter - 1));
            }

            if (genreFilter != "All Genres" && !string.IsNullOrEmpty(genreFilter) && _colGenre != "NULL")
            {
                int genreId = MapGenreToInt(genreFilter);
                if (genreId != 0)
                {
                    query.Append($" AND ({pfx}{_colGenre} = @genreInt OR {pfx}{_colGenre} = @genreStr)");
                    parameters.Add(new SqliteParameter("@genreInt", genreId));
                    parameters.Add(new SqliteParameter("@genreStr", genreFilter));
                }
                else
                {
                    query.Append($" AND {pfx}{_colGenre} = @genreStr");
                    parameters.Add(new SqliteParameter("@genreStr", genreFilter));
                }
            }

            if (advanced.MinPlays > 0 && _colPlay != "NULL")
            {
                query.Append($" AND {pfx}{_colPlay} >= @minPlays");
                parameters.Add(new SqliteParameter("@minPlays", advanced.MinPlays));
            }

            if (advanced.MinHeartPercentage > 0 && _colHeart != "NULL" && _colPlay != "NULL")
            {
                query.Append($" AND {pfx}{_colPlay} > 0 AND {pfx}{_colHeart} >= ({pfx}{_colPlay} * @heartRatio)");
                parameters.Add(new SqliteParameter("@heartRatio", advanced.MinHeartPercentage / 100.0));
            }

            if (advanced.MinYayPercentage > 0 && _colYays != "NULL" && _colPlay != "NULL")
            {
                query.Append($" AND {pfx}{_colPlay} > 0 AND {pfx}{_colYays} >= ({pfx}{_colPlay} * @yayRatio)");
                parameters.Add(new SqliteParameter("@yayRatio", advanced.MinYayPercentage / 100.0));
            }

            if (advanced.MinClearPercentage > 0 && _colCompletion != "NULL" && _colPlay != "NULL")
            {
                query.Append($" AND {pfx}{_colPlay} > 0 AND {pfx}{_colCompletion} >= ({pfx}{_colPlay} * @minClearRatio)");
                parameters.Add(new SqliteParameter("@minClearRatio", advanced.MinClearPercentage / 100.0));
            }

            if (advanced.MaxClearPercentage < 100 && _colCompletion != "NULL" && _colPlay != "NULL")
            {
                query.Append($" AND ({pfx}{_colPlay} = 0 OR {pfx}{_colCompletion} <= ({pfx}{_colPlay} * @maxClearRatio))");
                parameters.Add(new SqliteParameter("@maxClearRatio", advanced.MaxClearPercentage / 100.0));
            }

            if (advanced.MinHearts > 0 && _colHeart != "NULL")
            {
                query.Append($" AND {pfx}{_colHeart} >= @minHearts");
                parameters.Add(new SqliteParameter("@minHearts", advanced.MinHearts));
            }

            if (advanced.MaxHearts > 0 && _colHeart != "NULL")
            {
                query.Append($" AND {pfx}{_colHeart} <= @maxHearts");
                parameters.Add(new SqliteParameter("@maxHearts", advanced.MaxHearts));
            }

            if (advanced.MaxPlays > 0 && _colPlay != "NULL")
            {
                query.Append($" AND {pfx}{_colPlay} <= @maxPlays");
                parameters.Add(new SqliteParameter("@maxPlays", advanced.MaxPlays));
            }

            if (advanced.IsTeamPick && !useFtsForTags && _colMmPick != "NULL")
            {
                query.Append($" AND {pfx}{_colMmPick} = 1");
            }

            if (advanced.RequireLocked && _colInitiallyLocked != "NULL")
            {
                query.Append($" AND {pfx}{_colInitiallyLocked} = 1");
            }

            if (advanced.RequireSubLevel && _colIsSubLevel != "NULL")
            {
                query.Append($" AND {pfx}{_colIsSubLevel} = 1");
            }

            if (advanced.RequireShareable && _colShareable != "NULL")
            {
                query.Append($" AND {pfx}{_colShareable} = 1");
            }

            if (advanced.ExcludeTeamPick)
            {
                if (_colMmPick != "NULL")
                {
                    query.Append($" AND ({pfx}{_colMmPick} = 0 OR {pfx}{_colMmPick} IS NULL)");
                }
                else if (_hasTagsFtsTable)
                {
                    query.Append($" AND {pfx}id NOT IN (SELECT rowid FROM slot_tags_fts WHERE slot_tags_fts MATCH '\"MM_PICK\"')");
                }
            }

            if (advanced.ExcludeLocked && _colInitiallyLocked != "NULL")
            {
                query.Append($" AND {pfx}{_colInitiallyLocked} = 0");
            }

            if (advanced.ExcludeSubLevels && _colIsSubLevel != "NULL")
            {
                query.Append($" AND {pfx}{_colIsSubLevel} = 0");
            }

            if (advanced.ExcludeShareable && _colShareable != "NULL")
            {
                query.Append($" AND {pfx}{_colShareable} = 0");
            }
        }

        #endregion

        #region Schema Resolution & Utilities

        private void EnsureSchemaResolved()
        {
            if (_isSchemaResolved) return;

            if (!File.Exists(_dbPath)) return;

            lock (_schemaLock)
            {
                if (_isSchemaResolved) return;

                if (!File.Exists(_dbPath)) return;

                SqliteConnection schemaConn;
                try
                {
                    var rwBuilder = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false };
                    schemaConn = new SqliteConnection(rwBuilder.ConnectionString);
                    schemaConn.Open();
                    try
                    {
                        using var cmdWal = new SqliteCommand("PRAGMA journal_mode = WAL;", schemaConn);
                        cmdWal.ExecuteNonQuery();
                    }
                    catch { }
                }
                catch
                {
                    var roBuilder = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
                    schemaConn = new SqliteConnection(roBuilder.ConnectionString);
                    schemaConn.Open();
                }

                using var conn = schemaConn;
                ApplyConnectionOptimizations(conn);

                var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var cmdInfo = new SqliteCommand("PRAGMA table_info(slot)", conn))
                using (var readerInfo = cmdInfo.ExecuteReader())
                {
                    while (readerInfo.Read()) columns.Add(readerInfo.GetString(1));
                }

                using (var cmdTables = new SqliteCommand("SELECT name FROM sqlite_master WHERE type='table' AND name IN ('slot_fts', 'slot_tags_fts', 'level_contributors', 'level_contributors_fts', 'object_contributors', 'object_contributors_fts', 'object_origins')", conn))
                using (var reader = cmdTables.ExecuteReader())
                {
                    var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    while (reader.Read()) tables.Add(reader.GetString(0));

                    _hasFtsTable = tables.Contains("slot_fts");
                    _hasTagsFtsTable = tables.Contains("slot_tags_fts");
                    _hasContribsTable = tables.Contains("level_contributors");
                    _hasContribFtsTable = tables.Contains("level_contributors_fts");
                    _hasObjectContribsTable = tables.Contains("object_contributors");
                    _hasObjectContribFtsTable = tables.Contains("object_contributors_fts");
                    _hasObjectOriginsTable = tables.Contains("object_origins");
                }

                _colGame = GetDbColumn(columns, "gameVersion", "game");
                _colDate = GetDbColumn(columns, "timestamp", "publishDate", "firstPublished", "timeCreated");
                _colDesc = GetDbColumn(columns, "description", "desc");
                _colPlay = GetDbColumn(columns, "playCount", "plays", "play_count");
                _colCompletion = GetDbColumn(columns, "completionCount", "completions");
                _colHeart = GetDbColumn(columns, "heartCount", "hearts", "heart_count");
                _colYays = GetDbColumn(columns, "yayCount", "yays", "thumbsUp", "thumbs_up", "upvotes");
                _colGenre = GetDbColumn(columns, "genre", "levelGenre", "level_genre");
                _colHash = GetDbColumn(columns, "rootLevel", "root_level", "rootLevelHash", "hash");
                _colIcon = GetDbColumn(columns, "icon", "iconHash");
                _colLabels = GetDbColumn(columns, "authorLabels");
                _colCommunityLabels = GetDbColumn(columns, "labels", "communityLabels");
                _colTags = GetDbColumn(columns, "tags");
                _colMmPick = GetDbColumn(columns, "mmpick", "mmPick", "mm_pick", "teamPick", "teampick", "isMmPick");
                _colInitiallyLocked = GetDbColumn(columns, "initiallyLocked", "locked");
                _colIsSubLevel = GetDbColumn(columns, "isSubLevel", "subLevel");
                _colShareable = GetDbColumn(columns, "shareable");

                using (var cmdIndex = new SqliteCommand("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='idx_slot_hash'", conn))
                {
                    _hasHashIndex = Convert.ToInt32(cmdIndex.ExecuteScalar()) > 0;
                }

                _isSchemaResolved = true;
            }
        }

        private static string GetDbColumn(HashSet<string> columns, params ReadOnlySpan<string> candidates)
        {
            foreach (var c in candidates)
            {
                if (columns.Contains(c)) return c;
            }
            return "NULL";
        }

        private static string FormatDate(object val)
        {
            if (val == null || val is DBNull) return "Unknown";
            try
            {
                if (val is string strVal) return strVal.Length <= 10 ? strVal : strVal.Substring(0, 10);
                long v = Convert.ToInt64(val);
                if (v > 9999999999) v /= 1000;
                return DateTimeOffset.FromUnixTimeSeconds(v).ToString("yyyy-MM-dd");
            }
            catch (Exception ex)
            {
                LbpArchiveToolkit.LogManager.Log("DatabaseService.FormatDate", ex);
                return "Unknown";
            }
        }

        private static string GetHashString(object val)
        {
            if (val is byte[] bytes) return Convert.ToHexStringLower(bytes);
            return val?.ToString() ?? string.Empty;
        }

        private static int MapGenreToInt(string genreName)
        {
            return _genreToIntMap.TryGetValue(genreName, out int id) ? id : 0;
        }

        private static string MapGenreToString(object val)
        {
            if (val == null || val is DBNull) return "Unknown";
            int id = -1;

            if (val is long l) id = (int)l;
            else if (val is string s)
            {
                if (int.TryParse(s, out int i)) id = i;
                else return s;
            }

            return _intToGenreMap.TryGetValue(id, out string? name) ? name : "Unknown";
        }

        private static readonly FrozenDictionary<string, int> _tagToIndexMap = TagParser.GetNames()
            .Select((name, index) => new { name, index })
            .ToFrozenDictionary(x => x.name, x => x.index, StringComparer.OrdinalIgnoreCase);

        private static int GetTagIndex(string tagName) => 
            _tagToIndexMap.TryGetValue(tagName, out int index) ? index : -1;

        private void TryDisposeRamLoadResources()
        {
            if (Interlocked.Exchange(ref _locksDisposed, 1) == 0)
            {
                _ramLoadLock.Dispose();
                _disposeCts.Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            if (Volatile.Read(ref _locksDisposed) == 0)
            {
                try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
            }

            SqliteConnection? connToDispose;
            lock (_memConnLock)
            {
                connToDispose = _keepAliveMemConn;
                _keepAliveMemConn = null;
            }

            if (connToDispose != null)
            {
                try
                {
                    connToDispose.Close();
                    connToDispose.Dispose();
                }
                catch { }
            }

            if (Volatile.Read(ref _ramLoadUsers) == 0)
            {
                TryDisposeRamLoadResources();
            }

            try
            {
                SqliteConnection.ClearAllPools();
            }
            catch { }
        }

        #endregion
    }
}
