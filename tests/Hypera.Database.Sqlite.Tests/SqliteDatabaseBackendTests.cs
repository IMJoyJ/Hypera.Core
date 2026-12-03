using System.Text;
using System.Xml;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Database.Sqlite;
using Hypera.Runtime;
using Hypera.Runtime.Database;
using Hypera.VirtualFs;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hypera.Database.Sqlite.Tests;

/// <summary>
/// Comprehensive end-to-end tests for <see cref="SqliteDatabaseBackendFactory"/> and
/// <see cref="SqliteDatabaseBackend"/>: EE <c>SQL_*</c> legacy and modern dialects,
/// security hardening (ATTACH/DETACH/load_extension/PRAGMA allowlist/path confinement),
/// VFS seeding, <see cref="WritableSaveDirectory"/> persistence, and
/// <see cref="IWritableUserStorage"/> mid-session &amp; post-dispose online-backup writeback.
/// </summary>
public sealed class SqliteDatabaseBackendTests
{
    static SqliteDatabaseBackendTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void LegacyDialect_ConnectionOpen_ReaderReuse_ZeroPolarity_NullAndOutOfRangeColumns_WorksEndToEnd()
    {
        string tempSaveDir = CreateTempDir("legacy");
        try
        {
            var vfs = new TestMemoryVfs();
            vfs.AddFile("ERB/DB_LEGACY.ERH", """
                #DIMS SAVEDATA DB_NAME
                #DIM READERID
                #DIM CONST FALSE = 0
                #DIM CONST TRUE = 1
                """);
            vfs.AddFile("ERB/MAIN.ERB", """
                @MAIN
                #DIM COUNT_ROWS
                #DIM SUM_VAL
                DB_NAME '= "session_legacy"
                SQL_CONNECTION_OPEN DB_NAME
                SQL_EXECUTE_NONQUERY "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT, score INTEGER)"
                SQL_EXECUTE_NONQUERY "INSERT INTO items (id, name, score) VALUES (1, 'alpha', 100)"
                SQL_EXECUTE_NONQUERY "INSERT INTO items (id, name, score) VALUES (2, NULL, 250)"
                SQL_EXECUTE_NONQUERY "INSERT INTO items (id, name, score) VALUES (3, 'gamma', 50)"

                SQL_EXECUTE_READER READERID, "SELECT id, name, score FROM items ORDER BY id"
                COUNT_ROWS = 0
                SUM_VAL = 0
                SQL_READER_READ READERID
                WHILE RESULT == 0
                    COUNT_ROWS += 1
                    SUM_VAL += SQL_READER_GET_LONG(READERID, 2)
                    IF COUNT_ROWS == 1
                        STR:0 '= SQL_READER_GET_STRING(READERID, 1)
                        A:3 = SQL_READER_IS_NULL(READERID, 1)
                        A:4 = SQL_READER_IS_NULL(READERID, 50)
                        STR:3 '= SQL_READER_GET_STRING(READERID, 0)
                    ELSEIF COUNT_ROWS == 2
                        A:5 = SQL_READER_IS_NULL(READERID, 1)
                        STR:1 '= SQL_READER_GET_STRING(READERID, 1)
                    ENDIF
                    SQL_READER_READ READERID
                WEND
                A:0 = COUNT_ROWS
                A:1 = SUM_VAL
                A:2 = RESULT

                SQL_EXECUTE_READER READERID, "SELECT score FROM items WHERE id = 999"
                SQL_READER_READ READERID
                A:6 = RESULT

                A:7 = SQL_EXECUTE_SCALAR_LONG("SELECT COUNT(*) FROM items")
                STR:2 '= SQL_EXECUTE_SCALAR_STRING("SELECT name FROM items WHERE id = 3")
                A:8 = SQL_CLOSE()
                """);

            CompilationResult res = CompileErb(vfs);
            using var engine = CreateEngine(res, vfs);
            engine.ConfigureSaveDirectory(new WritableSaveDirectory(tempSaveDir, RuntimeOptions.Default.ValidExtensions));
            var vars = (VariableStore)engine.Variables!;

            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res));

            Assert.Equal(3L, GetInt(vars, "A", 0));
            Assert.Equal(400L, GetInt(vars, "A", 1));
            Assert.Equal(1L, GetInt(vars, "A", 2));
            Assert.Equal(0L, GetInt(vars, "A", 3));
            Assert.Equal(1L, GetInt(vars, "A", 4));
            Assert.Equal(1L, GetInt(vars, "A", 5));
            Assert.Equal(1L, GetInt(vars, "A", 6));
            Assert.Equal(3L, GetInt(vars, "A", 7));
            Assert.Equal(1L, GetInt(vars, "A", 8));

            Assert.Equal("alpha", GetStr(vars, "STR", 0));
            Assert.Equal(string.Empty, GetStr(vars, "STR", 1));
            Assert.Equal("gamma", GetStr(vars, "STR", 2));
            Assert.Equal("1", GetStr(vars, "STR", 3));

            Assert.True(File.Exists(Path.Combine(tempSaveDir, "session_legacy.db")));
        }
        finally
        {
            TryDeleteDirectory(tempSaveDir);
        }
    }

    [Fact]
    public void ModernDialect_NamedConnect_Parameterized14Args_Scalars_ReaderVacuumAndClose_WorksEndToEnd()
    {
        string tempSaveDir = CreateTempDir("modern");
        try
        {
            var vfs = new TestMemoryVfs();
            vfs.AddFile("ERB/MAIN.ERB", """
                @MAIN
                #DIM R1
                #DIM R2
                #DIM ROWS
                SQL_CONNECT "MEM_DB"
                SQL_CONNECT "FILE_DB", "Data Source=plugins/app_cache.db"
                SQL_EXECUTE_NONQUERY "FILE_DB", "CREATE TABLE IF NOT EXISTS records (c0 INTEGER PRIMARY KEY, c1 TEXT, c2 INTEGER, c3 INTEGER, c4 INTEGER, c5 INTEGER, c6 TEXT, c7 INTEGER, c8 INTEGER, c9 INTEGER, c10 INTEGER, c11 TEXT, c12 INTEGER, c13 TEXT)"
                SQL_EXECUTE_NONQUERY "FILE_DB", "BEGIN TRANSACTION"

                SQL_P_EXECUTE_NONQUERY "FILE_DB", "INSERT OR REPLACE INTO records VALUES (@0, @1, @2, @3, @4, @5, @6, @7, @8, @9, @10, @11, @12, @13)", 101, "entry_one", 10, 20, 30, 40, "tagA", 1, 2, 3, 4, "note_one", 99, "tail_one"
                SQL_P_EXECUTE_NONQUERY "FILE_DB", "INSERT OR REPLACE INTO records VALUES (@0, @1, @2, @3, @4, @5, @6, @7, @8, @9, @10, @11, @12, @13)", "102", "entry_two", "11", "21", "31", "41", "tagB", "5", "6", "7", "8", "", "0", "tail_two"
                SQL_P_EXECUTE_NONQUERY "FILE_DB", "INSERT OR REPLACE INTO records (c0, c1, c2, c13) VALUES (103, NULL, 77, 'tail_three')"
                SQL_EXECUTE_NONQUERY "FILE_DB", "COMMIT"
                SQL_EXECUTE_NONQUERY "FILE_DB", "VACUUM"

                ; Idempotent reconnect must preserve existing connection and tables
                SQL_CONNECT "FILE_DB", "Data Source=plugins/app_cache.db"

                A:0 = SQL_EXECUTE_SCALAR_LONG("FILE_DB", "SELECT COUNT(*) FROM records")
                A:1 = SQL_P_EXECUTE_SCALAR_LONG("FILE_DB", "SELECT c12 FROM records WHERE c0 = @0 AND c1 = @1", TOSTR(101), "entry_one")
                A:2 = SQL_P_EXECUTE_SCALAR_LONG("FILE_DB", "SELECT c12 FROM records WHERE c0 = @0", 9999)
                STR:0 '= SQL_P_EXECUTE_SCALAR_STRING("FILE_DB", "SELECT c13 FROM records WHERE c0 = @0", "102")
                STR:1 '= SQL_P_EXECUTE_SCALAR_STRING("FILE_DB", "SELECT c12 FROM records WHERE c0 = @0", 101)
                STR:2 '= SQL_EXECUTE_SCALAR_STRING("FILE_DB", "SELECT c1 FROM records WHERE c0 = 9999")

                R1 = SQL_EXECUTE_READER("FILE_DB", "SELECT c0, c1, c2 FROM records ORDER BY c0")
                ROWS = 0
                WHILE SQL_READER_READ(R1)
                    ROWS += 1
                    IF SQL_READER_GET_LONG(R1, 0) == 103
                        A:3 = SQL_READER_ISNULL(R1, 1)
                        A:4 = SQL_READER_ISNULL(R1, 2)
                        A:5 = SQL_READER_GET_LONG(R1, 2)
                    ENDIF
                WEND
                A:6 = SQL_READER_CLOSE(R1)
                A:7 = ROWS

                R2 = SQL_P_EXECUTE_READER("FILE_DB", "SELECT c1, c13 FROM records WHERE c2 >= @0 ORDER BY c0", 11)
                WHILE SQL_READER_READ(R2)
                    IF A:8 == 0
                        STR:3 '= SQL_READER_GET_STRING(R2, 0)
                        STR:4 '= SQL_READER_GET_STRING(R2, 1)
                    ENDIF
                    A:8 += 1
                WEND
                SQL_READER_CLOSE R2

                A:9 = SQL_DISCONNECT("FILE_DB")
                A:10 = SQL_DISCONNECT("MEM_DB")
                """);

            CompilationResult res = CompileErb(vfs);
            using var engine = CreateEngine(res, vfs);
            engine.ConfigureSaveDirectory(new WritableSaveDirectory(tempSaveDir, RuntimeOptions.Default.ValidExtensions));
            var vars = (VariableStore)engine.Variables!;

            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res));

            Assert.Equal(3L, GetInt(vars, "A", 0));
            Assert.Equal(99L, GetInt(vars, "A", 1));
            Assert.Equal(0L, GetInt(vars, "A", 2));
            Assert.Equal(1L, GetInt(vars, "A", 3));
            Assert.Equal(0L, GetInt(vars, "A", 4));
            Assert.Equal(77L, GetInt(vars, "A", 5));
            Assert.Equal(1L, GetInt(vars, "A", 6));
            Assert.Equal(3L, GetInt(vars, "A", 7));
            Assert.Equal(2L, GetInt(vars, "A", 8));
            Assert.Equal(1L, GetInt(vars, "A", 9));
            Assert.Equal(1L, GetInt(vars, "A", 10));

            Assert.Equal("tail_two", GetStr(vars, "STR", 0));
            Assert.Equal("99", GetStr(vars, "STR", 1));
            Assert.Equal(string.Empty, GetStr(vars, "STR", 2));
            Assert.Equal("entry_two", GetStr(vars, "STR", 3));
            Assert.Equal("tail_two", GetStr(vars, "STR", 4));

            Assert.True(File.Exists(Path.Combine(tempSaveDir, "plugins", "app_cache.db")));
            SqliteDatabaseBackend backend = Assert.IsType<SqliteDatabaseBackend>(engine.DatabaseBackend);
            Assert.Equal(0, backend.ConnectionCount);
            Assert.Equal(0, backend.ActiveReaderCount);
            Assert.Equal(0, engine.DatabaseSession!.ActiveReaderCount);
        }
        finally
        {
            TryDeleteDirectory(tempSaveDir);
        }
    }

    [Fact]
    public void SqlImportMapXml_ReadsStrictlyViaVfs_PreservesWhitespaceUpsertsAndRejectsXxe()
    {
        var vfs = new TestMemoryVfs();
        vfs.AddFile("plugins/sample_map.xml", """
            <map>
            <p><k>hello</k><v>world</v></p>
            <p><k>dup_key</k><v>old_val</v></p>
            <p><k>dup_key</k><v>new_val</v></p>
            <p><k> </k><v> </v></p>
            <p><k></k><v>empty_key_val</v></p>
            <p><k>escaped &amp; &lt;tag&gt;</k><v>ok &gt; 0</v></p>
            <p><k>self_closed</k><v/></p>
            </map>
            """);
        vfs.AddFile("plugins/evil_xxe.xml", """
            <!DOCTYPE map [<!ENTITY x SYSTEM "file:///etc/passwd">]>
            <map><p><k>k</k><v>&x;</v></p></map>
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            SQL_CONNECT "DICT_DB"
            A:0 = SQL_IMPORT_MAP_XML("DICT_DB", "CSV_MAP", "plugins/sample_map.xml")
            A:1 = SQL_EXECUTE_SCALAR_LONG("DICT_DB", "SELECT COUNT(*) FROM CSV_MAP")
            STR:0 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "hello")
            STR:1 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "dup_key")
            STR:2 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", " ")
            STR:3 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "")
            STR:4 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "escaped & <tag>")
            STR:5 '= SQL_P_EXECUTE_SCALAR_STRING("DICT_DB", "SELECT v FROM CSV_MAP WHERE k = @0", "self_closed")

            @XXE
            SQL_CONNECT "DICT_DB"
            A:0 = SQL_IMPORT_MAP_XML("DICT_DB", "CSV_MAP", "plugins/evil_xxe.xml")
            """);

        CompilationResult res = CompileErb(vfs);
        using (var engine = CreateEngine(res, vfs))
        {
            var vars = (VariableStore)engine.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res, "MAIN"));
            Assert.Equal(7L, GetInt(vars, "A", 0));
            Assert.Equal(6L, GetInt(vars, "A", 1));
            Assert.Equal("world", GetStr(vars, "STR", 0));
            Assert.Equal("new_val", GetStr(vars, "STR", 1));
            Assert.Equal(" ", GetStr(vars, "STR", 2));
            Assert.Equal("empty_key_val", GetStr(vars, "STR", 3));
            Assert.Equal("ok > 0", GetStr(vars, "STR", 4));
            Assert.Equal(string.Empty, GetStr(vars, "STR", 5));
        }

        using (var xxeEngine = CreateEngine(res, vfs))
        {
            Assert.Equal(EngineStepStatus.Faulted, RunToCompletion(xxeEngine, res, "XXE"));
            Assert.IsType<XmlException>(xxeEngine.FaultException);
        }
    }

    [Fact]
    public void SecurityHardening_RejectsAttachDatabase_Detach_LoadExtension_AndDangerousPragmas_AllowsSafePragmas()
    {
        var vfs = new TestMemoryVfs();
        var ctx = new DatabaseBackendContext(vfs, writableStorage: null, saveDirectory: null, ignoreCase: true);
        using var backend = new SqliteDatabaseBackend(ctx);

        backend.Connect("SEC", null);
        backend.ExecuteNonQuery("SEC", "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)", []);

        // 1. ATTACH DATABASE & VACUUM INTO escape attempts MUST be rejected (absolute, relative, empty, in-memory)
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "ATTACH DATABASE '/tmp/escape.db' AS x", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "ATTACH DATABASE 'other.db' AS x", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "ATTACH DATABASE ':memory:' AS x", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "ATTACH DATABASE '' AS x", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "VACUUM INTO '/tmp/escape_vac.db'", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "VACUUM; ATTACH DATABASE '/tmp/escape.db' AS x", []));

        // Bare VACUUM works safely AND immediately restores strict SQLITE_LIMIT_ATTACHED = 0 afterward
        backend.ExecuteNonQuery("SEC", "VACUUM", []);
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "ATTACH DATABASE '' AS x", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "ATTACH DATABASE '/tmp/escape.db' AS x", []));

        // 2. DETACH DATABASE MUST be rejected
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "DETACH DATABASE main", []));

        // 3. load_extension MUST be rejected via both authorizer and disabled extensions
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteScalarString("SEC", "SELECT load_extension('evil_extension')", []));

        // 4. Dangerous / filesystem-leaking PRAGMAs MUST be rejected
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "PRAGMA writable_schema = ON", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteScalarString("SEC", "PRAGMA database_list", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "PRAGMA temp_store_directory = '/tmp'", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "PRAGMA trusted_schema = ON", []));
        Assert.Throws<SqliteException>(() =>
            backend.ExecuteNonQuery("SEC", "PRAGMA defensive = OFF", []));

        // 5. Safe tuning & metadata PRAGMAs MUST succeed
        Assert.Equal(5000L, backend.ExecuteScalarLong("SEC", "PRAGMA busy_timeout", []));
        backend.ExecuteNonQuery("SEC", "PRAGMA foreign_keys = ON", []);
        Assert.Equal(1L, backend.ExecuteScalarLong("SEC", "PRAGMA foreign_keys", []));
        backend.ExecuteNonQuery("SEC", "PRAGMA user_version = 77", []);
        Assert.Equal(77L, backend.ExecuteScalarLong("SEC", "PRAGMA user_version", []));
        backend.ExecuteNonQuery("SEC", "PRAGMA synchronous = NORMAL", []);
        backend.ExecuteNonQuery("SEC", "PRAGMA cache_size = -2000", []);
        backend.ExecuteNonQuery("SEC", "PRAGMA temp_store = MEMORY", []);
        string jmode = backend.ExecuteScalarString("SEC", "PRAGMA journal_mode", []);
        Assert.False(string.IsNullOrWhiteSpace(jmode));

        using IDatabaseReader tableInfo = backend.ExecuteReader("SEC", "PRAGMA table_info('t')", []);
        int colCount = 0;
        while (tableInfo.Read())
        {
            colCount++;
        }

        Assert.Equal(2, colCount);
    }

    [Fact]
    public void SecurityHardening_ScriptAttachAndLoadExtension_FaultCleanlyInVm()
    {
        var vfs = new TestMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @TRY_ATTACH
            SQL_CONNECT "DB"
            SQL_EXECUTE_NONQUERY "DB", "ATTACH DATABASE '/tmp/escape.db' AS x"

            @TRY_LOAD_EXT
            SQL_CONNECT "DB"
            STR:0 '= SQL_EXECUTE_SCALAR_STRING("DB", "SELECT load_extension('evil.so')")
            """);

        CompilationResult res = CompileErb(vfs);

        using (var eng1 = CreateEngine(res, vfs))
        {
            Assert.Equal(EngineStepStatus.Faulted, RunToCompletion(eng1, res, "TRY_ATTACH"));
            Assert.IsType<SqliteException>(eng1.FaultException);
        }

        using (var eng2 = CreateEngine(res, vfs))
        {
            Assert.Equal(EngineStepStatus.Faulted, RunToCompletion(eng2, res, "TRY_LOAD_EXT"));
            Assert.IsType<SqliteException>(eng2.FaultException);
        }
    }

    [Theory]
    [InlineData("../escape.db")]
    [InlineData("sub/../../escape.db")]
    [InlineData("/tmp/escape.db")]
    [InlineData(@"\tmp\escape.db")]
    [InlineData(@"C:\escape.db")]
    [InlineData("C:escape.db")]
    [InlineData("file:escape.db")]
    [InlineData("file::memory:?cache=shared")]
    [InlineData("foo.db:ads")]
    [InlineData(@"\\server\share\escape.db")]
    [InlineData("bad\0name.db")]
    [InlineData("bad\nname.db")]
    [InlineData("bad\tname.db")]
    public void SecurityHardening_StrictRelativePathValidation_RejectsEscapeVectors(string badPath)
    {
        var vfs = new TestMemoryVfs();
        var ctx = new DatabaseBackendContext(vfs, writableStorage: null, saveDirectory: null, ignoreCase: true);
        using var backend = new SqliteDatabaseBackend(ctx);

        Assert.Throws<UnauthorizedAccessException>(() => backend.Connect("BAD", $"Data Source={badPath}"));
        Assert.Throws<UnauthorizedAccessException>(() => backend.OpenDefaultConnection(badPath));
    }

    [Fact]
    public void WritableStorageWriteback_MidSessionFlush_NoRedundantWrites_AndPostDisposeReloadRoundtrip()
    {
        var storage = new InMemoryWritableStorage();
        var vfs = new TestMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @TURN1
            ; Legacy default file DB (must materialize & write back to WritableStorage, NOT drop to :memory:)
            SQL_CONNECTION_OPEN "save"
            SQL_EXECUTE_NONQUERY "CREATE TABLE legacy_kv (k TEXT PRIMARY KEY, v TEXT)"
            SQL_EXECUTE_NONQUERY "INSERT INTO legacy_kv VALUES ('turn1', 'hello_legacy')"

            ; Modern named file DB
            SQL_CONNECT "GAME", "Data Source=plugins/game.db"
            SQL_EXECUTE_NONQUERY "GAME", "CREATE TABLE events (id INTEGER PRIMARY KEY, label TEXT)"
            SQL_P_EXECUTE_NONQUERY "GAME", "INSERT INTO events VALUES (@0, @1)", 1, "turn1_event"

            @READ_ONLY_TURN
            A:0 = SQL_EXECUTE_SCALAR_LONG("SELECT COUNT(*) FROM legacy_kv")
            A:1 = SQL_EXECUTE_SCALAR_LONG("GAME", "SELECT COUNT(*) FROM events")
            ; No-op update changes 0 rows -> DB bytes identical -> must NOT emit redundant writeback
            SQL_EXECUTE_NONQUERY "GAME", "UPDATE events SET label = label WHERE id = -999"

            @TURN2
            SQL_EXECUTE_NONQUERY "INSERT INTO legacy_kv VALUES ('turn2', 'world_legacy')"
            SQL_P_EXECUTE_NONQUERY "GAME", "INSERT INTO events VALUES (@0, @1)", 2, "turn2_event"

            @RELOAD_VERIFY
            SQL_CONNECTION_OPEN "save"
            STR:0 '= SQL_EXECUTE_SCALAR_STRING("SELECT v FROM legacy_kv WHERE k = 'turn1'")
            STR:1 '= SQL_EXECUTE_SCALAR_STRING("SELECT v FROM legacy_kv WHERE k = 'turn2'")
            A:0 = SQL_EXECUTE_SCALAR_LONG("SELECT COUNT(*) FROM legacy_kv")

            SQL_CONNECT "GAME", "Data Source=plugins/game.db"
            STR:2 '= SQL_P_EXECUTE_SCALAR_STRING("GAME", "SELECT label FROM events WHERE id = @0", 1)
            STR:3 '= SQL_P_EXECUTE_SCALAR_STRING("GAME", "SELECT label FROM events WHERE id = @0", 2)
            A:1 = SQL_EXECUTE_SCALAR_LONG("GAME", "SELECT COUNT(*) FROM events")
            """);

        CompilationResult res = CompileErb(vfs);
        string? ephemeralDir;

        // Session 1: write Turn 1, flush mid-session, verify no redundant writes, write Turn 2, dispose
        using (var engine1 = CreateEngine(res, vfs))
        {
            engine1.ConfigureWritableStorage(storage);
            Assert.Null(engine1.SaveDirectory);

            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine1, res, "TURN1"));

            SqliteDatabaseBackend backend1 = Assert.IsType<SqliteDatabaseBackend>(engine1.DatabaseBackend);
            ephemeralDir = backend1.EphemeralTempDirectory;
            Assert.False(string.IsNullOrWhiteSpace(ephemeralDir));
            Assert.True(Directory.Exists(ephemeralDir));

            // Mid-session flush while connections remain open!
            engine1.FlushDatabaseStorage();
            Assert.True(storage.FileExists("save.db"));
            Assert.True(storage.FileExists("plugins/game.db"));

            var dirtyAfterTurn1 = storage.DrainDirtyChanges();
            Assert.Equal(2, dirtyAfterTurn1.Count);
            Assert.Contains(dirtyAfterTurn1, d => d.RelativePath == "save.db" && d.DataOrNullIfDeleted is { Length: > 0 });
            Assert.Contains(dirtyAfterTurn1, d => d.RelativePath == "plugins/game.db" && d.DataOrNullIfDeleted is { Length: > 0 });

            // Immediate repeat flush with no writes -> ZERO redundant writes
            engine1.FlushDatabaseStorage();
            Assert.Empty(storage.DrainDirtyChanges());

            // Read-only queries + 0-row no-op update -> STILL ZERO redundant writes (SHA-256 unchanged!)
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine1, res, "READ_ONLY_TURN"));
            engine1.FlushDatabaseStorage();
            Assert.Empty(storage.DrainDirtyChanges());

            // Connections stayed open after mid-session flush -> Turn 2 writes cleanly, flushed on Dispose()
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine1, res, "TURN2"));
        }

        // Ephemeral temp dir MUST be deleted after Dispose()
        Assert.False(Directory.Exists(ephemeralDir));

        // Dispose() flushed Turn 2 updates into WritableStorage
        var dirtyAfterDispose = storage.DrainDirtyChanges();
        Assert.Equal(2, dirtyAfterDispose.Count);

        // Session 2: brand new engine with the SAME InMemoryWritableStorage reads ALL rows from Turn 1 & Turn 2!
        using (var engine2 = CreateEngine(res, vfs))
        {
            engine2.ConfigureWritableStorage(storage);
            var vars2 = (VariableStore)engine2.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine2, res, "RELOAD_VERIFY"));

            Assert.Equal("hello_legacy", GetStr(vars2, "STR", 0));
            Assert.Equal("world_legacy", GetStr(vars2, "STR", 1));
            Assert.Equal(2L, GetInt(vars2, "A", 0));
            Assert.Equal("turn1_event", GetStr(vars2, "STR", 2));
            Assert.Equal("turn2_event", GetStr(vars2, "STR", 3));
            Assert.Equal(2L, GetInt(vars2, "A", 1));
        }

        // Session 2 performed only reads -> zero dirty writes on Dispose!
        Assert.Empty(storage.DrainDirtyChanges());
    }

    [Fact]
    public void WritableStorageWriteback_WalMode_XmlImport_AndAliasSwitch_PersistAcrossReload()
    {
        var storage = new InMemoryWritableStorage();
        var vfs = new TestMemoryVfs();
        vfs.AddFile("plugins/dict.xml", "<map><p><k>sword</k><v>blade</v></p></map>");
        vfs.AddFile("ERB/MAIN.ERB", """
            @WRITE_SESSION
            SQL_CONNECT "SLOT", "Data Source=db/wal_game.db"
            STR:0 '= SQL_EXECUTE_SCALAR_STRING("SLOT", "PRAGMA journal_mode = WAL")
            SQL_EXECUTE_NONQUERY "SLOT", "CREATE TABLE log (id INTEGER PRIMARY KEY, msg TEXT)"
            SQL_P_EXECUTE_NONQUERY "SLOT", "INSERT INTO log VALUES (@0, @1)", 1, "wal_row_1"
            A:0 = SQL_IMPORT_MAP_XML("SLOT", "DICT", "plugins/dict.xml")

            ; Re-bind the SAME alias "SLOT" to a different DB file -> must flush db/wal_game.db first!
            SQL_CONNECT "SLOT", "Data Source=db/second.db"
            SQL_EXECUTE_NONQUERY "SLOT", "CREATE TABLE meta (k TEXT PRIMARY KEY, v TEXT)"
            SQL_EXECUTE_NONQUERY "SLOT", "INSERT INTO meta VALUES ('ver', '2')"

            @VERIFY_RELOAD
            SQL_CONNECT "W", "Data Source=db/wal_game.db"
            STR:0 '= SQL_EXECUTE_SCALAR_STRING("W", "SELECT msg FROM log WHERE id = 1")
            STR:1 '= SQL_EXECUTE_SCALAR_STRING("W", "SELECT v FROM DICT WHERE k = 'sword'")

            SQL_CONNECT "S", "Data Source=db/second.db"
            STR:2 '= SQL_EXECUTE_SCALAR_STRING("S", "SELECT v FROM meta WHERE k = 'ver'")
            """);

        CompilationResult res = CompileErb(vfs);

        using (var eng1 = CreateEngine(res, vfs))
        {
            eng1.ConfigureWritableStorage(storage);
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(eng1, res, "WRITE_SESSION"));
        }

        Assert.True(storage.FileExists("db/wal_game.db"));
        Assert.True(storage.FileExists("db/second.db"));

        using (var eng2 = CreateEngine(res, vfs))
        {
            eng2.ConfigureWritableStorage(storage);
            var vars2 = (VariableStore)eng2.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(eng2, res, "VERIFY_RELOAD"));
            Assert.Equal("wal_row_1", GetStr(vars2, "STR", 0));
            Assert.Equal("blade", GetStr(vars2, "STR", 1));
            Assert.Equal("2", GetStr(vars2, "STR", 2));
        }
    }

    [Fact]
    public void PreShippedVfsDatabase_SeedsIntoEphemeralAndWritableStorage_ReadOnlyDoesNotDirtyWriteback()
    {
        byte[] seedBytes = BuildSampleSqliteDbBytes(
            "CREATE TABLE preloaded (id INTEGER PRIMARY KEY, label TEXT); INSERT INTO preloaded VALUES (42, 'from_vfs');");

        var baseVfs = new TestMemoryVfs();
        baseVfs.AddFile("ERB/MAIN.ERB", """
            @READ_SEED
            SQL_CONNECT "SEED", "Data Source=plugins/preloaded.db"
            STR:0 '= SQL_P_EXECUTE_SCALAR_STRING("SEED", "SELECT label FROM preloaded WHERE id = @0", 42)
            A:0 = SQL_EXECUTE_SCALAR_LONG("SEED", "SELECT COUNT(*) FROM preloaded")

            @MUTATE_SEED
            SQL_CONNECT "SEED", "Data Source=plugins/preloaded.db"
            SQL_EXECUTE_NONQUERY "SEED", "INSERT INTO preloaded VALUES (99, 'added_by_user')"
            """);
        var vfs = new BinaryAssetOverlayVfs(baseVfs, "plugins/preloaded.db", seedBytes);
        CompilationResult res = CompileErb(baseVfs);

        // 1. No WritableStorage: seeds VFS asset into ephemeral temp file cleanly
        using (var engNoStorage = CreateEngine(res, vfs))
        {
            var vars = (VariableStore)engNoStorage.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engNoStorage, res, "READ_SEED"));
            Assert.Equal("from_vfs", GetStr(vars, "STR", 0));
            Assert.Equal(1L, GetInt(vars, "A", 0));
        }

        // 2. With WritableStorage: read-only access does NOT write the unmodified VFS file to WritableStorage
        var storage = new InMemoryWritableStorage();
        using (var engReadOnly = CreateEngine(res, vfs))
        {
            engReadOnly.ConfigureWritableStorage(storage);
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engReadOnly, res, "READ_SEED"));
            engReadOnly.FlushDatabaseStorage();
        }

        Assert.False(storage.FileExists("plugins/preloaded.db"));

        // 3. With WritableStorage: mutating the VFS-seeded DB writes back to WritableStorage and wins on next reload
        using (var engMutate = CreateEngine(res, vfs))
        {
            engMutate.ConfigureWritableStorage(storage);
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engMutate, res, "MUTATE_SEED"));
        }

        Assert.True(storage.FileExists("plugins/preloaded.db"));

        using (var engReload = CreateEngine(res, vfs))
        {
            engReload.ConfigureWritableStorage(storage);
            var vars = (VariableStore)engReload.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engReload, res, "READ_SEED"));
            Assert.Equal("from_vfs", GetStr(vars, "STR", 0));
            Assert.Equal(2L, GetInt(vars, "A", 0));
        }
    }

    [Fact]
    public void WritableSaveDirectory_SeedsFromVfsPersistsDirectlyAndRejectsEscape()
    {
        string saveDir = CreateTempDir("savedir");
        try
        {
            byte[] seedBytes = BuildSampleSqliteDbBytes(
                "CREATE TABLE cfg (k TEXT PRIMARY KEY, v TEXT); INSERT INTO cfg VALUES ('init', 'yes');");
            var baseVfs = new TestMemoryVfs();
            baseVfs.AddFile("ERB/MAIN.ERB", """
                @WRITE
                SQL_CONNECT "CFG", "Data Source=data/user.db"
                SQL_EXECUTE_NONQUERY "CFG", "INSERT INTO cfg VALUES ('extra', 'saved')"

                @READ
                SQL_CONNECT "CFG", "Data Source=data/user.db"
                STR:0 '= SQL_EXECUTE_SCALAR_STRING("CFG", "SELECT v FROM cfg WHERE k = 'init'")
                STR:1 '= SQL_EXECUTE_SCALAR_STRING("CFG", "SELECT v FROM cfg WHERE k = 'extra'")
                """);
            var vfs = new BinaryAssetOverlayVfs(baseVfs, "data/user.db", seedBytes);
            CompilationResult res = CompileErb(baseVfs);

            using (var eng1 = CreateEngine(res, vfs))
            {
                eng1.ConfigureSaveDirectory(new WritableSaveDirectory(saveDir, RuntimeOptions.Default.ValidExtensions));
                Assert.Equal(EngineStepStatus.Completed, RunToCompletion(eng1, res, "WRITE"));
            }

            string persistedFile = Path.Combine(saveDir, "data", "user.db");
            Assert.True(File.Exists(persistedFile));

            using (var eng2 = CreateEngine(res, vfs))
            {
                eng2.ConfigureSaveDirectory(new WritableSaveDirectory(saveDir, RuntimeOptions.Default.ValidExtensions));
                var vars = (VariableStore)eng2.Variables!;
                Assert.Equal(EngineStepStatus.Completed, RunToCompletion(eng2, res, "READ"));
                Assert.Equal("yes", GetStr(vars, "STR", 0));
                Assert.Equal("saved", GetStr(vars, "STR", 1));
            }
        }
        finally
        {
            TryDeleteDirectory(saveDir);
        }
    }

    [Fact]
    public async Task MultiInstanceIsolation_ConcurrentEnginesWithSameAliasAndDbName_DoNotCollide()
    {
        var vfsIso = new TestMemoryVfs();
        vfsIso.AddFile("ERB/MAIN.ERB", """
            @MAIN_A
            CALL WORKER(111, "instance_alpha")

            @MAIN_B
            CALL WORKER(222, "instance_beta")

            @WORKER(VAL_ID, TAG_STR)
            #DIM VAL_ID
            #DIMS TAG_STR
            SQL_CONNECT "SHARED_MEM"
            SQL_EXECUTE_NONQUERY "SHARED_MEM", "CREATE TABLE kv (k TEXT PRIMARY KEY, v TEXT, n INTEGER)"
            SQL_P_EXECUTE_NONQUERY "SHARED_MEM", "INSERT INTO kv VALUES ('only', @0, @1)", TAG_STR, VAL_ID

            SQL_CONNECT "SHARED_FILE", "Data Source=plugins/isolated.db"
            SQL_EXECUTE_NONQUERY "SHARED_FILE", "CREATE TABLE kv (k TEXT PRIMARY KEY, v TEXT, n INTEGER)"
            SQL_P_EXECUTE_NONQUERY "SHARED_FILE", "INSERT INTO kv VALUES ('only', @0, @1)", TAG_STR, VAL_ID

            STR:0 '= SQL_EXECUTE_SCALAR_STRING("SHARED_MEM", "SELECT v FROM kv WHERE k = 'only'")
            A:0 = SQL_EXECUTE_SCALAR_LONG("SHARED_MEM", "SELECT n FROM kv WHERE k = 'only'")
            STR:1 '= SQL_EXECUTE_SCALAR_STRING("SHARED_FILE", "SELECT v FROM kv WHERE k = 'only'")
            A:1 = SQL_EXECUTE_SCALAR_LONG("SHARED_FILE", "SELECT n FROM kv WHERE k = 'only'")
            """);

        CompilationResult isoRes = CompileErb(vfsIso);

        Task<(string MemStr, long MemInt, string FileStr, long FileInt)> RunEntry(string entryName) => Task.Run(() =>
        {
            using var engine = CreateEngine(isoRes, vfsIso);
            var vars = (VariableStore)engine.Variables!;
            engine.PushEntryFrame(isoRes.Module.Functions.First(f => f.Name.Equals(entryName, StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
            return (GetStr(vars, "STR", 0), GetInt(vars, "A", 0), GetStr(vars, "STR", 1), GetInt(vars, "A", 1));
        });

        var tA = RunEntry("MAIN_A");
        var tB = RunEntry("MAIN_B");
        var resA = await tA;
        var resB = await tB;

        Assert.Equal(("instance_alpha", 111L, "instance_alpha", 111L), resA);
        Assert.Equal(("instance_beta", 222L, "instance_beta", 222L), resB);
    }

    [Fact]
    public void LazyInitialization_EngineWithoutSqlCalls_KeepsDatabaseBackendNull()
    {
        var vfs = new TestMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @NO_SQL
            A:0 = 12 + 30
            DT_CREATE "PLAIN_DT"
            A:1 = DT_EXIST("PLAIN_DT")

            @WITH_SQL
            SQL_CONNECT "LAZY_DB"
            A:2 = SQL_EXECUTE_SCALAR_LONG("LAZY_DB", "SELECT 7 * 6")
            """);

        CompilationResult res = CompileErb(vfs);
        using var engine = CreateEngine(res, vfs);
        var vars = (VariableStore)engine.Variables!;

        Assert.Null(engine.DatabaseBackend);

        Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res, "NO_SQL"));
        Assert.Equal(42L, GetInt(vars, "A", 0));
        Assert.Equal(1L, GetInt(vars, "A", 1));
        Assert.Null(engine.DatabaseBackend);

        Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res, "WITH_SQL"));
        Assert.Equal(42L, GetInt(vars, "A", 2));
        SqliteDatabaseBackend backend = Assert.IsType<SqliteDatabaseBackend>(engine.DatabaseBackend);
        Assert.Equal(1, backend.ConnectionCount);
    }

    [Fact]
    public void ReconnectSameAliasWithDifferentOpenMode_ReopensWithRequestedModeAndPreservesWriteback()
    {
        var storage = new InMemoryWritableStorage();
        byte[] seedBytes = BuildSampleSqliteDbBytes(
            "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO items VALUES (1, 'initial');");
        storage.SeedFile("mode_switch.db", seedBytes);

        var vfs = new TestMemoryVfs();
        var ctx = new DatabaseBackendContext(vfs, storage, saveDirectory: null, ignoreCase: true);

        using (var backend = new SqliteDatabaseBackend(ctx))
        {
            // 1. Open read-only first: SELECT succeeds, INSERT fails
            backend.Connect("DB", "Data Source=mode_switch.db;Mode=ReadOnly");
            Assert.Equal("initial", backend.ExecuteScalarString("DB", "SELECT name FROM items WHERE id = 1", []));
            Assert.Throws<SqliteException>(() =>
                backend.ExecuteNonQuery("DB", "INSERT INTO items VALUES (2, 'blocked')", []));

            // 2. Reconnect SAME alias + SAME file with ReadWriteCreate WITHOUT closing first -> must reopen writable!
            backend.Connect("DB", "Data Source=mode_switch.db;Mode=ReadWriteCreate");
            backend.ExecuteNonQuery("DB", "INSERT INTO items VALUES (2, 'writable_now')", []);
            Assert.Equal("writable_now", backend.ExecuteScalarString("DB", "SELECT name FROM items WHERE id = 2", []));

            // 3. Reconnect SAME alias + SAME file back to ReadOnly -> must flush dirty writes first, then enforce ReadOnly!
            backend.Connect("DB", "Data Source=mode_switch.db;Mode=ReadOnly");
            Assert.Equal("writable_now", backend.ExecuteScalarString("DB", "SELECT name FROM items WHERE id = 2", []));
            Assert.Throws<SqliteException>(() =>
                backend.ExecuteNonQuery("DB", "INSERT INTO items VALUES (3, 'blocked_again')", []));
        }

        // 4. Reload in a brand new backend from WritableStorage to confirm row 2 persisted
        using (var backend2 = new SqliteDatabaseBackend(ctx))
        {
            backend2.Connect("DB", "Data Source=mode_switch.db;Mode=ReadOnly");
            Assert.Equal(2L, backend2.ExecuteScalarLong("DB", "SELECT COUNT(*) FROM items", []));
            Assert.Equal("writable_now", backend2.ExecuteScalarString("DB", "SELECT name FROM items WHERE id = 2", []));
        }
    }

    private static byte[] BuildSampleSqliteDbBytes(string initSql)
    {
        string seedFile = Path.Combine(Path.GetTempPath(), "hypera-seed-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            SQLitePCL.Batteries_V2.Init();
            using (var conn = new SqliteConnection($"Data Source={seedFile};Pooling=False"))
            {
                conn.Open();
                using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = initSql;
                cmd.ExecuteNonQuery();
            }

            return File.ReadAllBytes(seedFile);
        }
        finally
        {
            if (File.Exists(seedFile))
            {
                File.Delete(seedFile);
            }
        }
    }

    private static CompilationResult CompileErb(IVirtualFileSystem vfs)
    {
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        var ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);
        var compiler = new ErbProjectCompiler(
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            ext);
        return compiler.CompileProject(vfs, throwOnError: true);
    }

    private static EmueraEngine CreateEngine(CompilationResult res, IVirtualFileSystem vfs)
    {
        var engine = new EmueraEngine(
            res.Module,
            vfs,
            RuntimeOptions.Default,
            databaseBackendFactory: SqliteDatabaseBackendFactory.Default);
        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);
        new RuntimeDynamicCompiler(res.Module, res.Symbols).AttachTo(engine);
        return engine;
    }

    private static EngineStepStatus RunToCompletion(EmueraEngine engine, CompilationResult res, string entryName = "MAIN")
    {
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals(entryName, StringComparison.OrdinalIgnoreCase)));
        return engine.Step(200_000);
    }

    private static long GetInt(VariableStore vars, string name, int index) =>
        vars.TryResolveSlot(name, out int slot)
            ? vars.GetInt(slot, [index])
            : throw new KeyNotFoundException($"Slot '{name}' not found.");

    private static string GetStr(VariableStore vars, string name, int index) =>
        vars.TryResolveSlot(name, out int slot)
            ? vars.GetStr(slot, [index])
            : throw new KeyNotFoundException($"Slot '{name}' not found.");

    private static string CreateTempDir(string suffix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"hypera-sqlite-test-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class TestMemoryVfs : IVirtualFileSystem
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public string RootDescription => "memory://sqlite-tests";

        public TestMemoryVfs AddFile(string virtualPath, string utf8Content)
        {
            _files[Normalize(virtualPath)] = Encoding.UTF8.GetBytes(utf8Content);
            return this;
        }

        public bool FileExists(string virtualPath) => _files.ContainsKey(Normalize(virtualPath));

        public bool DirectoryExists(string virtualPath)
        {
            string prefix = Normalize(virtualPath).TrimEnd('/');
            if (prefix.Length == 0) return true;
            prefix += "/";
            return _files.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        public Stream OpenRead(string virtualPath) => new MemoryStream(ReadAllBytes(virtualPath), writable: false);

        public byte[] ReadAllBytes(string virtualPath) =>
            _files.TryGetValue(Normalize(virtualPath), out byte[]? bytes)
                ? bytes
                : throw new FileNotFoundException($"Missing VFS file: {virtualPath}");

        public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null) =>
            (overrideEncoding ?? Encoding.UTF8).GetString(ReadAllBytes(virtualPath));

        public IEnumerable<string> EnumerateFiles(
            string directoryVirtualPath = "",
            string searchPattern = "*",
            bool recursive = true)
        {
            string prefix = Normalize(directoryVirtualPath).Trim('/');
            string extFilter = searchPattern.StartsWith("*.", StringComparison.Ordinal) ? searchPattern[1..] : string.Empty;

            foreach (string key in _files.Keys)
            {
                if (prefix.Length > 0 && !key.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) continue;
                if (!recursive)
                {
                    string rel = prefix.Length > 0 ? key[(prefix.Length + 1)..] : key;
                    if (rel.Contains('/')) continue;
                }

                if (extFilter.Length > 0 && !key.EndsWith(extFilter, StringComparison.OrdinalIgnoreCase)) continue;
                yield return key;
            }
        }

        public void Dispose()
        {
        }

        private static string Normalize(string path) =>
            (path ?? string.Empty).Replace('\\', '/').TrimStart('/');
    }

    private sealed class BinaryAssetOverlayVfs : IVirtualFileSystem
    {
        private readonly IVirtualFileSystem _inner;
        private readonly string _assetPath;
        private readonly byte[] _assetBytes;

        public BinaryAssetOverlayVfs(IVirtualFileSystem inner, string assetPath, byte[] assetBytes)
        {
            _inner = inner;
            _assetPath = VfsPathNormalizer.Normalize(assetPath);
            _assetBytes = assetBytes;
        }

        public string RootDescription => _inner.RootDescription;

        public bool FileExists(string virtualPath) =>
            VfsPathNormalizer.EqualsIgnoreCase(virtualPath, _assetPath) || _inner.FileExists(virtualPath);

        public bool DirectoryExists(string virtualPath) => _inner.DirectoryExists(virtualPath);

        public Stream OpenRead(string virtualPath) =>
            VfsPathNormalizer.EqualsIgnoreCase(virtualPath, _assetPath)
                ? new MemoryStream(_assetBytes, writable: false)
                : _inner.OpenRead(virtualPath);

        public byte[] ReadAllBytes(string virtualPath) =>
            VfsPathNormalizer.EqualsIgnoreCase(virtualPath, _assetPath)
                ? _assetBytes.ToArray()
                : _inner.ReadAllBytes(virtualPath);

        public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null) =>
            _inner.ReadAllText(virtualPath, overrideEncoding);

        public IEnumerable<string> EnumerateFiles(string directoryVirtualPath = "", string searchPattern = "*", bool recursive = true) =>
            _inner.EnumerateFiles(directoryVirtualPath, searchPattern, recursive);

        public void Dispose() => _inner.Dispose();
    }
}
