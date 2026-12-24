using System.Text;
using System.Xml;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Runtime;
using Hypera.Runtime.Database;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Runtime;

/// <summary>
/// End-to-end compiler and runtime regression tests for the database-agnostic <c>IDatabaseBackend</c>
/// protocol (custom non-SQL DSLs, legacy vs. modern reader polarity, anti-XXE XML import, lazy initialization,
/// missing-factory error handling) and no-focus timed input instructions
/// (<c>TINPUTNF</c>, <c>TINPUTSNF</c>, <c>TONEINPUTNF</c>, <c>TONEINPUTSNF</c>).
/// SQLite-specific tests live in <c>Hypera.Database.Sqlite.Tests</c>.
/// </summary>
public sealed class EeSqlAndTimedInputTests
{
    [Fact]
    public void CustomNonSqlDslBackend_OpaqueCommandsParametersAndCursor_WorksEndToEnd()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("plugins/custom_map.xml", """
            <map>
            <p><k>alpha</k><v>one</v></p>
            <p><k> </k><v> </v></p>
            <p><k>escaped &amp; &lt;tag&gt;</k><v>ok &gt; 0</v></p>
            <p><k>empty_val</k><v/></p>
            </map>
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            #DIM R1
            #DIM ROWS
            SQL_CONNECT "CATALOG", "dsl://in-memory-catalog"
            SQL_P_EXECUTE_NONQUERY "CATALOG", "STORE @0|@1|@2", "item_a", "ABC", 100
            SQL_P_EXECUTE_NONQUERY "CATALOG", "STORE @0|@1|@2", "item_b", "XYZ", 250
            SQL_P_EXECUTE_NONQUERY "CATALOG", "STORE @0|@1|@2", "item_c", "ABC", 50

            ; Opaque non-SQL DSL query with positional parameter @0
            R1 = SQL_P_EXECUTE_READER("CATALOG", "GIVE ME SOME DATA WHERE COLUMN_A=@0", "ABC")
            ROWS = 0
            WHILE SQL_READER_READ(R1)
                IF ROWS == 0
                    STR:0 '= SQL_READER_GET_STRING(R1, 0)
                    A:0 = SQL_READER_GET_LONG(R1, 2)
                ELSEIF ROWS == 1
                    STR:1 '= SQL_READER_GET_STRING(R1, 0)
                    A:1 = SQL_READER_GET_LONG(R1, 2)
                ENDIF
                ROWS += 1
            WEND
            A:2 = ROWS
            A:3 = SQL_READER_CLOSE(R1)

            ; Opaque scalar DSL commands
            A:4 = SQL_P_EXECUTE_SCALAR_LONG("CATALOG", "COUNT WHERE COLUMN_A=@0", "ABC")
            STR:2 '= SQL_P_EXECUTE_SCALAR_STRING("CATALOG", "FIRST NAME WHERE COLUMN_A=@0", "XYZ")

            ; XML map streaming forwarded as clean KeyValuePair<string, string> pairs
            A:5 = SQL_IMPORT_MAP_XML("CATALOG", "DICT", "plugins/custom_map.xml")
            STR:3 '= SQL_P_EXECUTE_SCALAR_STRING("CATALOG", "LOOKUP DICT @0", "escaped & <tag>")
            STR:4 '= SQL_P_EXECUTE_SCALAR_STRING("CATALOG", "LOOKUP DICT @0", " ")
            STR:5 '= SQL_P_EXECUTE_SCALAR_STRING("CATALOG", "LOOKUP DICT @0", "empty_val")

            A:6 = SQL_DISCONNECT("CATALOG")
            """);

        var factory = new CustomDslDatabaseBackendFactory();
        CompilationResult res = CompileErb(vfs);
        using var engine = CreateEngine(res, vfs, factory);
        var vars = (VariableStore)engine.Variables!;

        Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res));

        Assert.Equal("item_a", GetStr(vars, "STR", 0));
        Assert.Equal(100L, GetInt(vars, "A", 0));
        Assert.Equal("item_c", GetStr(vars, "STR", 1));
        Assert.Equal(50L, GetInt(vars, "A", 1));
        Assert.Equal(2L, GetInt(vars, "A", 2));
        Assert.Equal(1L, GetInt(vars, "A", 3));
        Assert.Equal(2L, GetInt(vars, "A", 4));
        Assert.Equal("item_b", GetStr(vars, "STR", 2));
        Assert.Equal(4L, GetInt(vars, "A", 5));
        Assert.Equal("ok > 0", GetStr(vars, "STR", 3));
        Assert.Equal(" ", GetStr(vars, "STR", 4));
        Assert.Equal(string.Empty, GetStr(vars, "STR", 5));
        Assert.Equal(1L, GetInt(vars, "A", 6));

        CustomDslDatabaseBackend backend = Assert.IsType<CustomDslDatabaseBackend>(engine.DatabaseBackend);
        Assert.Contains("GIVE ME SOME DATA WHERE COLUMN_A=@0", backend.ReceivedCommands);
    }

    [Fact]
    public void DatabaseSessionBridge_LegacyVsModernPolarity_NullOobReuseAndClose_HandledInCore()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/DB.ERH", """
            #DIM LEGACY_RID
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            #DIM MOD_RID
            #DIM L_ROWS
            #DIM M_ROWS

            ; Legacy default connection: SQL_READER_READ returns 0 for has-row and 1 for EOF
            SQL_CONNECTION_OPEN "legacy_store"
            SQL_EXECUTE_NONQUERY "STORE row1|L|10"
            SQL_EXECUTE_NONQUERY "STORE <NULL>|L|20"
            SQL_EXECUTE_READER LEGACY_RID, "GIVE ME SOME DATA WHERE COLUMN_A=L"
            L_ROWS = 0
            SQL_READER_READ LEGACY_RID
            WHILE RESULT == 0
                L_ROWS += 1
                IF L_ROWS == 1
                    STR:0 '= SQL_READER_GET_STRING(LEGACY_RID, 0)
                    A:0 = SQL_READER_IS_NULL(LEGACY_RID, 0)
                    A:1 = SQL_READER_IS_NULL(LEGACY_RID, 99)
                    A:2 = SQL_READER_GET_LONG(LEGACY_RID, 99)
                ELSEIF L_ROWS == 2
                    A:3 = SQL_READER_IS_NULL(LEGACY_RID, 0)
                    STR:1 '= SQL_READER_GET_STRING(LEGACY_RID, 0)
                    A:4 = SQL_READER_GET_LONG(LEGACY_RID, 2)
                ENDIF
                SQL_READER_READ LEGACY_RID
            WEND
            A:5 = L_ROWS
            A:6 = RESULT

            ; Re-executing on same legacy reader ID cleanly replaces and disposes the prior cursor
            SQL_EXECUTE_READER LEGACY_RID, "GIVE ME SOME DATA WHERE COLUMN_A=NONE"
            SQL_READER_READ LEGACY_RID
            A:7 = RESULT
            A:8 = SQL_EXECUTE_SCALAR_LONG("COUNT WHERE COLUMN_A=L")
            STR:2 '= SQL_EXECUTE_SCALAR_STRING("FIRST NAME WHERE COLUMN_A=L")

            ; Modern named connection: SQL_READER_READ returns 1 for has-row and 0 for EOF
            SQL_CONNECT "MOD", "dsl://modern"
            SQL_EXECUTE_NONQUERY "MOD", "STORE m1|M|77"
            MOD_RID = SQL_EXECUTE_READER("MOD", "GIVE ME SOME DATA WHERE COLUMN_A=M")
            M_ROWS = 0
            WHILE SQL_READER_READ(MOD_RID)
                M_ROWS += 1
                STR:3 '= SQL_READER_GET_STRING(MOD_RID, 0)
                A:9 = SQL_READER_GET_LONG(MOD_RID, 2)
            WEND
            A:10 = M_ROWS
            ; Leave MOD_RID open until SQL_DISCONNECT to confirm bridge closes readers on disconnect
            A:11 = SQL_DISCONNECT("MOD")
            A:12 = SQL_CLOSE()
            """);

        var factory = new CustomDslDatabaseBackendFactory();
        CompilationResult res = CompileErb(vfs);
        using var engine = CreateEngine(res, vfs, factory);
        var vars = (VariableStore)engine.Variables!;

        Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res));

        Assert.Equal("row1", GetStr(vars, "STR", 0));
        Assert.Equal(0L, GetInt(vars, "A", 0));   // non-null
        Assert.Equal(1L, GetInt(vars, "A", 1));   // out-of-range -> IS_NULL == 1
        Assert.Equal(0L, GetInt(vars, "A", 2));   // out-of-range -> GET_LONG == 0
        Assert.Equal(1L, GetInt(vars, "A", 3));   // null col -> IS_NULL == 1
        Assert.Equal(string.Empty, GetStr(vars, "STR", 1));
        Assert.Equal(20L, GetInt(vars, "A", 4));
        Assert.Equal(2L, GetInt(vars, "A", 5));   // 2 rows iterated in legacy loop
        Assert.Equal(1L, GetInt(vars, "A", 6));   // legacy EOF == 1
        Assert.Equal(1L, GetInt(vars, "A", 7));   // empty reused legacy reader EOF == 1
        Assert.Equal(2L, GetInt(vars, "A", 8));   // 1-arg default scalar long
        Assert.Equal("row1", GetStr(vars, "STR", 2));
        Assert.Equal("m1", GetStr(vars, "STR", 3));
        Assert.Equal(77L, GetInt(vars, "A", 9));
        Assert.Equal(1L, GetInt(vars, "A", 10));
        Assert.Equal(1L, GetInt(vars, "A", 11));
        Assert.Equal(1L, GetInt(vars, "A", 12));

        Assert.Equal(0, engine.DatabaseSession!.ActiveReaderCount);
        CustomDslDatabaseBackend backend = Assert.IsType<CustomDslDatabaseBackend>(engine.DatabaseBackend);
        Assert.Equal(backend.CreatedReaders, backend.DisposedReaders);
    }

    [Fact]
    public void XmlImport_AntiXxe_RejectsDtdAndUnsafePaths_AndSupportsWritableStorageFallback()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("plugins/xxe.xml", """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE map [
              <!ENTITY xxe SYSTEM "file:///etc/passwd">
            ]>
            <map><p><k>secret</k><v>&xxe;</v></p></map>
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @XXE_ATTACK
            SQL_CONNECT "DB"
            A:0 = SQL_IMPORT_MAP_XML("DB", "T", "plugins/xxe.xml")

            @TRAVERSAL_ATTACK
            SQL_CONNECT "DB"
            A:0 = SQL_IMPORT_MAP_XML("DB", "T", "../outside.xml")

            @FROM_WRITABLE
            SQL_CONNECT "DB"
            A:0 = SQL_IMPORT_MAP_XML("DB", "T", "user/runtime_map.xml")
            STR:0 '= SQL_P_EXECUTE_SCALAR_STRING("DB", "LOOKUP T @0", "user_key")
            """);

        CompilationResult res = CompileErb(vfs);

        // 1. XXE DTD must be rejected with XmlException before any pair is imported
        var factory1 = new CustomDslDatabaseBackendFactory();
        using (var engine = CreateEngine(res, vfs, factory1))
        {
            Assert.Equal(EngineStepStatus.Faulted, RunToCompletion(engine, res, "XXE_ATTACK"));
            Assert.IsType<XmlException>(engine.FaultException);
            CustomDslDatabaseBackend backend = Assert.IsType<CustomDslDatabaseBackend>(engine.DatabaseBackend);
            Assert.Equal(0, backend.ImportedPairCount);
        }

        // 2. Traversal path must be rejected with UnauthorizedAccessException
        var factory2 = new CustomDslDatabaseBackendFactory();
        using (var engine = CreateEngine(res, vfs, factory2))
        {
            Assert.Equal(EngineStepStatus.Faulted, RunToCompletion(engine, res, "TRAVERSAL_ATTACK"));
            Assert.IsType<UnauthorizedAccessException>(engine.FaultException);
        }

        // 3. Direct DatabasePathValidator checks for colon, drive letter, null byte, and control chars
        Assert.Throws<UnauthorizedAccessException>(() => DatabasePathValidator.ValidateConfinedRelativePath("/abs/a.xml"));
        Assert.Throws<UnauthorizedAccessException>(() => DatabasePathValidator.ValidateConfinedRelativePath(@"C:\a.xml"));
        Assert.Throws<UnauthorizedAccessException>(() => DatabasePathValidator.ValidateConfinedRelativePath("file:a.xml"));
        Assert.Throws<UnauthorizedAccessException>(() => DatabasePathValidator.ValidateConfinedRelativePath("sub/a.xml\0.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => DatabasePathValidator.ValidateConfinedRelativePath("sub/a\n.xml"));

        // 4. WritableStorage fallback works cleanly for runtime-generated XML maps
        var storage = new InMemoryWritableStorage();
        storage.SeedFile("user/runtime_map.xml", Encoding.UTF8.GetBytes("<map><p><k>user_key</k><v>user_val</v></p></map>"));
        var factory3 = new CustomDslDatabaseBackendFactory();
        using (var engine = CreateEngine(res, vfs, factory3))
        {
            engine.ConfigureWritableStorage(storage);
            var vars = (VariableStore)engine.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res, "FROM_WRITABLE"));
            Assert.Equal(1L, GetInt(vars, "A", 0));
            Assert.Equal("user_val", GetStr(vars, "STR", 0));
        }
    }

    [Fact]
    public void MissingDatabaseBackendFactory_ThrowsClearInvalidOperationException_AndLazyInitPreserved()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @NO_SQL
            A:0 = 20 + 22

            @USE_SQL
            SQL_CONNECT "MEM"
            A:1 = SQL_EXECUTE_SCALAR_LONG("MEM", "COUNT WHERE COLUMN_A=X")
            """);

        CompilationResult res = CompileErb(vfs);

        // 1. Without a factory, non-SQL scripts run cleanly and FlushDatabaseStorage is a safe no-op
        using (var engine = CreateEngine(res, vfs, factory: null))
        {
            var vars = (VariableStore)engine.Variables!;
            Assert.Equal(EngineStepStatus.Completed, RunToCompletion(engine, res, "NO_SQL"));
            Assert.Equal(42L, GetInt(vars, "A", 0));
            Assert.Null(engine.DatabaseBackend);
            engine.FlushDatabaseStorage(); // must not throw or create session

            // Invoking SQL_* without a registered factory must throw a clear InvalidOperationException
            Assert.Equal(EngineStepStatus.Faulted, RunToCompletion(engine, res, "USE_SQL"));
            InvalidOperationException ex = Assert.IsType<InvalidOperationException>(engine.FaultException);
            Assert.Contains("IDatabaseBackendFactory", ex.Message, StringComparison.Ordinal);
        }

        // 2. With a factory configured via HyperaGameLoadOptions, backend stays lazy until SQL_* runs and Flush delegates
        var factory = new CustomDslDatabaseBackendFactory();
        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(
                   vfs,
                   ownsVfs: false,
                   options: new HyperaGameLoadOptions
                   {
                       DatabaseBackendFactory = factory,
                       CompilerOptionsOverride = CompilerOptions.Default with { IgnoreUncalledFunction = false },
                   }))
        {
            Assert.Equal(0, factory.CreateCount);
            Assert.Null(host.Engine.DatabaseBackend);

            host.Engine.FlushDatabaseStorage();
            Assert.Equal(0, factory.CreateCount);

            host.Engine.PushEntryFrame(host.Module.Functions.First(f => f.Name.Equals("NO_SQL", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step(100_000));
            Assert.Equal(0, factory.CreateCount);

            host.Engine.PushEntryFrame(host.Module.Functions.First(f => f.Name.Equals("USE_SQL", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step(100_000));
            Assert.Equal(1, factory.CreateCount);

            CustomDslDatabaseBackend backend = Assert.IsType<CustomDslDatabaseBackend>(host.Engine.DatabaseBackend);
            Assert.Equal(0, backend.FlushCount);
            host.Engine.FlushDatabaseStorage();
            Assert.Equal(1, backend.FlushCount);
        }

        Assert.True(factory.LastBackend!.IsDisposed);
    }

    [Fact]
    public void TimedInputNoFocusFamily_CompilesAndHandlesTimeoutSubmitAndOptionalArgs()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            TINPUT 1000, 9, 0, "std_timeout"
            A:0 = RESULT
            TINPUTNF 20000, 2, 0, "nf_int_timeout"
            A:1 = RESULT
            TINPUTSNF 2000, "UPDATE", 0, "", 1
            STR:0 '= RESULTS
            TONEINPUTNF 1500, 7, 1, "nf_one_int"
            A:2 = RESULT
            TONEINPUTSNF 3000, "Z", 0, "nf_one_str", 1, 0
            STR:1 '= RESULTS
            """);

        CompilationResult res = CompileErb(vfs);

        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TINPUTNF);
        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TINPUTSNF);
        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TONEINPUTNF);
        Assert.Contains(res.Module.Instructions, i => i.Op == OpCode.BuiltinInstruction && i.Immediate == (int)BuiltinInstructionKind.TONEINPUTSNF);

        using var engine = CreateEngine(res, vfs);
        var vars = (VariableStore)engine.Variables!;
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));

        // 1. Standard TINPUT -> NoFocus == false, submit user value 42
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req0 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.IntValue, req0.Kind);
        Assert.False(req0.NoFocus);
        engine.SubmitInput(new InputResponse(req0.GenerationId, IntValue: 42));

        // 2. TINPUTNF -> NoFocus == true, trigger timeout -> default 2
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req1 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.IntValue, req1.Kind);
        Assert.True(req1.NoFocus);
        Assert.Equal(20000L, req1.TimeoutMilliseconds);
        Assert.Equal("nf_int_timeout", req1.TimeoutMessage);
        Assert.False(req1.DisplayTime);
        engine.SubmitInput(new InputResponse(req1.GenerationId, IsTimeout: true));

        // 3. TINPUTSNF (5 args) -> NoFocus == true, trigger timeout -> default "UPDATE"
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req2 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.StringValue, req2.Kind);
        Assert.True(req2.NoFocus);
        Assert.Equal(2000L, req2.TimeoutMilliseconds);
        engine.SubmitInput(new InputResponse(req2.GenerationId, IsTimeout: true));

        // 4. TONEINPUTNF -> NoFocus == true, DisplayTime == true, submit user value 5
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req3 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.OneInt, req3.Kind);
        Assert.True(req3.NoFocus);
        Assert.True(req3.DisplayTime);
        engine.SubmitInput(new InputResponse(req3.GenerationId, IntValue: 5));

        // 5. TONEINPUTSNF (6 args) -> NoFocus == true, submit user string "K"
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(100_000));
        InputRequest req4 = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.OneString, req4.Kind);
        Assert.True(req4.NoFocus);
        Assert.Equal(3000L, req4.TimeoutMilliseconds);
        Assert.Equal("nf_one_str", req4.TimeoutMessage);
        engine.SubmitInput(new InputResponse(req4.GenerationId, StringValue: "K"));

        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        Assert.Equal(42L, GetInt(vars, "A", 0));
        Assert.Equal(2L, GetInt(vars, "A", 1));
        Assert.Equal("UPDATE", GetStr(vars, "STR", 0));
        Assert.Equal(5L, GetInt(vars, "A", 2));
        Assert.Equal("K", GetStr(vars, "STR", 1));
    }

    private static CompilationResult CompileErb(CompilerMemoryVfs vfs)
    {
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        var ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);
        return CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            ext,
            throwOnError: true);
    }

    private static EmueraEngine CreateEngine(
        CompilationResult res,
        IVirtualFileSystem vfs,
        IDatabaseBackendFactory? factory = null)
    {
        var engine = new EmueraEngine(res.Module, vfs, RuntimeOptions.Default, databaseBackendFactory: factory) { Language = "en" };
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

    private sealed class CustomDslDatabaseBackendFactory : IDatabaseBackendFactory
    {
        public int CreateCount { get; private set; }
        public CustomDslDatabaseBackend? LastBackend { get; private set; }

        public IDatabaseBackend Create(DatabaseBackendContext context)
        {
            CreateCount++;
            LastBackend = new CustomDslDatabaseBackend(context);
            return LastBackend;
        }
    }

    /// <summary>
    /// Pure in-memory non-SQL query DSL backend proving <c>Hypera.Core</c> makes zero SQLite or SQL syntax assumptions.
    /// </summary>
    private sealed class CustomDslDatabaseBackend : IDatabaseBackend
    {
        private readonly Dictionary<string, DslStore> _stores;

        public CustomDslDatabaseBackend(DatabaseBackendContext context)
        {
            StringComparer cmp = context.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            _stores = new Dictionary<string, DslStore>(cmp);
        }

        public List<string> ReceivedCommands { get; } = [];
        public int CreatedReaders { get; private set; }
        public int DisposedReaders { get; private set; }
        public int ImportedPairCount { get; private set; }
        public int FlushCount { get; private set; }
        public bool IsDisposed { get; private set; }

        public long OpenDefaultConnection(string dbName)
        {
            _stores[DatabaseSessionBridge.DefaultConnectionAlias] = new DslStore();
            return 1L;
        }

        public long Connect(string dbName, string? connectionString)
        {
            string alias = dbName ?? string.Empty;
            if (!_stores.ContainsKey(alias))
            {
                _stores[alias] = new DslStore();
            }

            return 1L;
        }

        public long CloseConnection(string? dbName) =>
            _stores.Remove(dbName ?? DatabaseSessionBridge.DefaultConnectionAlias) ? 1L : 0L;

        public long ExecuteNonQuery(string dbName, string commandText, ReadOnlySpan<object?> parameters)
        {
            ReceivedCommands.Add(commandText);
            DslStore store = RequireStore(dbName);
            string resolved = ExpandParams(commandText, parameters);
            if (!resolved.StartsWith("STORE ", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unsupported DSL command: '{resolved}'.");
            }

            string[] parts = resolved["STORE ".Length..].Split('|');
            string? name = parts[0] == "<NULL>" ? null : parts[0];
            string colA = parts[1];
            long score = long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
            store.Rows.Add((name, colA, score));
            return 1L;
        }

        public long ExecuteScalarLong(string dbName, string commandText, ReadOnlySpan<object?> parameters)
        {
            ReceivedCommands.Add(commandText);
            DslStore store = RequireStore(dbName);
            string resolved = ExpandParams(commandText, parameters);
            const string prefix = "COUNT WHERE COLUMN_A=";
            if (resolved.StartsWith(prefix, StringComparison.Ordinal))
            {
                string filter = resolved[prefix.Length..];
                return store.Rows.Count(r => string.Equals(r.ColumnA, filter, StringComparison.Ordinal));
            }

            return 0L;
        }

        public string ExecuteScalarString(string dbName, string commandText, ReadOnlySpan<object?> parameters)
        {
            ReceivedCommands.Add(commandText);
            DslStore store = RequireStore(dbName);
            string resolved = ExpandParams(commandText, parameters);

            const string firstPrefix = "FIRST NAME WHERE COLUMN_A=";
            if (resolved.StartsWith(firstPrefix, StringComparison.Ordinal))
            {
                string filter = resolved[firstPrefix.Length..];
                var match = store.Rows.FirstOrDefault(r => string.Equals(r.ColumnA, filter, StringComparison.Ordinal));
                return match.Name ?? string.Empty;
            }

            if (commandText.StartsWith("LOOKUP ", StringComparison.Ordinal))
            {
                string[] header = commandText.Split(' ', 3);
                string mapName = header[1];
                string key = parameters.Length > 0 ? Convert.ToString(parameters[0]) ?? string.Empty : string.Empty;
                return store.Maps.TryGetValue(mapName, out Dictionary<string, string>? dict) &&
                       dict.TryGetValue(key, out string? val)
                    ? val
                    : string.Empty;
            }

            return string.Empty;
        }

        public IDatabaseReader ExecuteReader(string dbName, string commandText, ReadOnlySpan<object?> parameters)
        {
            ReceivedCommands.Add(commandText);
            DslStore store = RequireStore(dbName);
            string resolved = ExpandParams(commandText, parameters);
            const string prefix = "GIVE ME SOME DATA WHERE COLUMN_A=";
            if (!resolved.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unsupported DSL query: '{resolved}'.");
            }

            string filter = resolved[prefix.Length..];
            List<(string? Name, string ColumnA, long Score)> rows = store.Rows
                .Where(r => string.Equals(r.ColumnA, filter, StringComparison.Ordinal))
                .ToList();

            CreatedReaders++;
            return new DslReader(rows, () => DisposedReaders++);
        }

        public long ImportKeyValuePairs(string dbName, string targetName, IEnumerable<KeyValuePair<string, string>> pairs)
        {
            DslStore store = RequireStore(dbName);
            if (!store.Maps.TryGetValue(targetName, out Dictionary<string, string>? dict))
            {
                dict = new Dictionary<string, string>(StringComparer.Ordinal);
                store.Maps[targetName] = dict;
            }

            long count = 0;
            foreach (KeyValuePair<string, string> kv in pairs)
            {
                dict[kv.Key] = kv.Value;
                count++;
                ImportedPairCount++;
            }

            return count;
        }

        public void FlushToWritableStorage() => FlushCount++;

        public void Dispose()
        {
            IsDisposed = true;
            _stores.Clear();
        }

        private DslStore RequireStore(string dbName) =>
            _stores.TryGetValue(dbName ?? string.Empty, out DslStore? store)
                ? store
                : throw new InvalidOperationException($"Connection '{dbName}' is not open.");

        private static string ExpandParams(string commandText, ReadOnlySpan<object?> parameters)
        {
            string result = commandText;
            for (int i = parameters.Length - 1; i >= 0; i--)
            {
                result = result.Replace($"@{i}", Convert.ToString(parameters[i], System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
            }

            return result;
        }

        private sealed class DslStore
        {
            public List<(string? Name, string ColumnA, long Score)> Rows { get; } = [];
            public Dictionary<string, Dictionary<string, string>> Maps { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class DslReader : IDatabaseReader
        {
            private readonly List<(string? Name, string ColumnA, long Score)> _rows;
            private readonly Action _onDispose;
            private int _index = -1;
            private bool _disposed;

            public DslReader(List<(string? Name, string ColumnA, long Score)> rows, Action onDispose)
            {
                _rows = rows;
                _onDispose = onDispose;
            }

            public int FieldCount => 3;

            public bool Read()
            {
                if (_disposed || _index + 1 >= _rows.Count)
                {
                    return false;
                }

                _index++;
                return true;
            }

            public bool IsNull(int ordinal) => ordinal switch
            {
                0 => _rows[_index].Name is null,
                1 => false,
                2 => false,
                _ => true,
            };

            public long GetInt64(int ordinal) => ordinal == 2 ? _rows[_index].Score : 0L;

            public string GetString(int ordinal) => ordinal switch
            {
                0 => _rows[_index].Name ?? string.Empty,
                1 => _rows[_index].ColumnA,
                2 => _rows[_index].Score.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => string.Empty,
            };

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _onDispose();
            }
        }
    }
}
