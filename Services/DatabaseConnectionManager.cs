using LbpArchiveToolkit.Configuration;
using Microsoft.Data.Sqlite;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace LbpArchiveToolkit.Services
{
    internal sealed class DatabaseConnectionManager : IDisposable
    {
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
        private volatile bool _isSchemaResolved;

        public string DbPath => _dbPath;
        public DatabaseSchemaInfo Schema { get; } = new();

        public DatabaseConnectionManager(string dbPath)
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

        public void EnsureSchemaResolved()
        {
            if (_isSchemaResolved || !File.Exists(_dbPath)) return;

            lock (_schemaLock)
            {
                if (_isSchemaResolved || !File.Exists(_dbPath)) return;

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
                    catch (Exception ex)
                    {
                        LogManager.Log("DatabaseConnectionManager.EnableWal", ex);
                    }
                }
                catch
                {
                    var roBuilder = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
                    schemaConn = new SqliteConnection(roBuilder.ConnectionString);
                    schemaConn.Open();
                }

                using var conn = schemaConn;
                ApplyConnectionOptimizations(conn);
                Schema.Resolve(conn);
                _isSchemaResolved = true;
            }
        }

        public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            SqliteConnection conn;
            lock (_memConnLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new OperationCanceledException(token);

                if (ConfigManager.LoadDbIntoRam && _keepAliveMemConn != null)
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

            // Prevent SQLite from silently opening an anonymous temp database on an empty
            // Data Source= string or failing with a generic SqliteException (Error 14) when the
            // database file is missing or deleted mid-session.
            if (string.IsNullOrWhiteSpace(_dbPath) || !File.Exists(_dbPath))
                throw new FileNotFoundException($"Could not find '{_dbPath}'");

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

        public async Task EnsureRamDbLoadedAsync(IProgress<string>? progress, CancellationToken token = default)
        {
            if (!ConfigManager.LoadDbIntoRam) return;

            lock (_memConnLock)
            {
                if (_keepAliveMemConn != null && Volatile.Read(ref _disposed) == 0) return;
            }

            // Check before touching _disposeCts so an already-cancelled caller can bail out
            // early without registering a callback on this CTS.
            token.ThrowIfCancellationRequested();

            Interlocked.Increment(ref _ramLoadUsers);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new OperationCanceledException(token);

                // Defensive: bail out before CreateLinkedTokenSource registers a callback on the
                // caller's token. (CreateLinkedTokenSource throws ObjectDisposedException if the
                // caller CTS was disposed while this call was being entered.)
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
                        catch (Exception ex)
                        {
                            LogManager.Log("DatabaseConnectionManager.EnsureRamDbLoadedAsync.Size", ex);
                        }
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

        public async Task EnsureHashIndexCreatedAsync(IProgress<string>? progress, CancellationToken token)
        {
            try
            {
                progress?.Report("Building hash index (this will take a few seconds for the first time)...");

                bool useMemDb;
                lock (_memConnLock)
                {
                    useMemDb = ConfigManager.LoadDbIntoRam && _keepAliveMemConn != null;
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
                using var cmdIndex = new SqliteCommand($"CREATE INDEX IF NOT EXISTS idx_slot_hash ON slot({Schema.ColHash})", indexConn);
                await cmdIndex.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                Schema.HasHashIndex = true;
                progress?.Report("Hash index built successfully. Searching...");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall back gracefully if the DB file is restricted (read-only)
                LogManager.Log("DatabaseConnectionManager.EnsureHashIndexCreatedAsync", ex);
                progress?.Report("Failed to build hash index. Falling back to slow scan...");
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
                if (!isInMemory && ConfigManager.UseMemoryMappedIO)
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
                LogManager.Log("DatabaseConnectionManager.ApplyConnectionOptimizations", ex);
            }
        }

        public void InvalidateSchemaAndRamCache()
        {
            lock (_schemaLock)
            {
                _isSchemaResolved = false;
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
                catch (Exception ex)
                {
                    LogManager.Log("DatabaseConnectionManager.InvalidateSchemaAndRamCache", ex);
                }
            }

            try
            {
                SqliteConnection.ClearAllPools();
            }
            catch (Exception ex)
            {
                LogManager.Log("DatabaseConnectionManager.ClearPools", ex);
            }
        }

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
                catch (Exception ex)
                {
                    LogManager.Log("DatabaseConnectionManager.Dispose", ex);
                }
            }

            if (Volatile.Read(ref _ramLoadUsers) == 0)
            {
                TryDisposeRamLoadResources();
            }

            try
            {
                SqliteConnection.ClearAllPools();
            }
            catch (Exception ex)
            {
                LogManager.Log("DatabaseConnectionManager.ClearPools", ex);
            }
        }
    }
}
