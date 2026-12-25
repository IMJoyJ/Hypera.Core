using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

/// <summary>
/// One load's use of an <see cref="ICompileCache"/>. What decides a compilation is what the loaders and the compiler
/// ask the file system, so those questions are recorded with their answers. A manifest lists the compiler's questions;
/// asking them again gives the key of the compiled game.
/// </summary>
internal sealed class CompileCacheSession
{
    private const uint Magic = 0x31434348;

    private readonly ICompileCache _cache;
    private readonly Guid _engineBuild;
    private readonly IVirtualFileSystem _files;
    private readonly BytecodeReadOptions _limits;
    private readonly CancellationToken _cancellation;
    private readonly Recorder _data;
    private Recorder? _compiler;
    private string _manifestKey = "";

    private CompileCacheSession(
        ICompileCache cache,
        Guid engineBuild,
        IVirtualFileSystem files,
        BytecodeReadOptions limits,
        CancellationToken cancellation)
    {
        _cache = cache;
        _engineBuild = engineBuild;
        _files = files;
        _limits = limits;
        _cancellation = cancellation;
        _data = new Recorder(files);
    }

    /// <summary>
    /// Null when the host set no cache, or when this build of the engine cannot be told from another one.
    /// </summary>
    public static CompileCacheSession? Open(HyperaGameLoadOptions options, IVirtualFileSystem files, CancellationToken cancellation)
    {
        if (options.CompileCache is not { } cache)
        {
            return null;
        }

        Guid build = options.EngineBuild ?? typeof(CompileCacheSession).Assembly.ManifestModule.ModuleVersionId;
        return build == Guid.Empty
            ? null
            : new CompileCacheSession(cache, build, files, options.BytecodeReadOptions ?? BytecodeReadOptions.Default, cancellation);
    }

    public IVirtualFileSystem DataFiles => _data;

    public IVirtualFileSystem CompilerFiles => _compiler ??= new Recorder(_files);

    public bool TryLoad(
        CompilerOptions options,
        bool isDebugMode,
        ImmutableArray<PluginInstruction> provided,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BytecodeModule? module,
        out ImmutableArray<Diagnostic> diagnostics)
    {
        module = null;
        diagnostics = [];
        _manifestKey = ManifestKey(options, isDebugMode, provided);
        try
        {
            if (!TryReadEnvelope(_manifestKey, out ArraySegment<byte> manifest))
            {
                return false;
            }

            string key = ContentKey(Replay(ReadManifest(manifest)));
            if (!TryReadEnvelope(key, out ArraySegment<byte> entry))
            {
                return false;
            }

            using var input = new MemoryStream(entry.Array!, entry.Offset, entry.Count, writable: false);
            using var reader = new BinaryReader(input, Encoding.UTF8);
            int length = reader.ReadInt32();
            if (length < 0 || length > entry.Count - sizeof(int))
            {
                return false;
            }

            var heb = new MemoryStream(entry.Array!, entry.Offset + sizeof(int), length, writable: false);
            BytecodeModule read = BytecodeSerializer.Deserialize(
                heb, _limits, verify: _limits.VerifyBytecode, cancellationToken: _cancellation);
            input.Position += length;
            diagnostics = ReadDiagnostics(reader);
            read.RestoreCompilerOptions(options);
            module = read;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_cancellation.IsCancellationRequested)
        {
            diagnostics = [];
            return false;
        }
    }

    public void Store(CompilationResult compilation)
    {
        try
        {
            if (_compiler is not { Repeatable: true } compiler || !_data.Repeatable)
            {
                return;
            }

            byte[] heb = BytecodeSerializer.Serialize(compilation.Module, _limits, roundTripVerify: false);
            compilation.Module.SetGameFingerprint(new Lazy<string>(Convert.ToHexStringLower(SHA256.HashData(heb))));

            KeyValuePair<Question, string>[] answers = compiler.Answers();
            WriteEnvelope(ContentKey(answers), writer =>
            {
                writer.Write(heb.Length);
                writer.Write(heb);
                WriteDiagnostics(writer, compilation.Diagnostics);
            });
            WriteEnvelope(_manifestKey, writer =>
            {
                writer.Write(answers.Length);
                foreach ((Question question, _) in answers)
                {
                    writer.Write((byte)question.Kind);
                    writer.Write(question.Path);
                    writer.Write(question.Pattern);
                    writer.Write(question.Recursive);
                }
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_cancellation.IsCancellationRequested)
        {
        }
    }

    private string ManifestKey(CompilerOptions options, bool isDebugMode, ImmutableArray<PluginInstruction> provided) => Hash(writer =>
    {
        writer.Write(Magic);
        writer.Write(_engineBuild.ToByteArray());
        writer.Write(Environment.Version.ToString());
        writer.Write((int)RuntimeInformation.ProcessArchitecture);
        writer.Write(CultureInfo.CurrentCulture.Name);
        writer.Write(EngineText.Language ?? HyperaLocalizer.Default.CurrentLocale);
        writer.Write(options.ToString());
        writer.Write(_limits.ToString());
        writer.Write(string.Join('\n', _limits.SupportedFeatures.Order(StringComparer.Ordinal)));
        writer.Write(isDebugMode);
        writer.Write(provided.Length);
        foreach (PluginInstruction instruction in provided)
        {
            writer.Write(new ExtensionDeclaration(instruction.Signature, instruction.IsForm, default, null).DeclaredForm);
        }

        WriteAnswers(writer, _data.Answers());
    });

    private string ContentKey(KeyValuePair<Question, string>[] compilerAnswers) => Hash(writer =>
    {
        writer.Write(_manifestKey);
        WriteAnswers(writer, compilerAnswers);
    });

    private static string Hash(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            write(writer);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static void WriteAnswers(BinaryWriter writer, KeyValuePair<Question, string>[] answers)
    {
        writer.Write(answers.Length);
        foreach ((Question question, string answer) in answers)
        {
            writer.Write((byte)question.Kind);
            writer.Write(question.Path);
            writer.Write(question.Pattern);
            writer.Write(question.Recursive);
            writer.Write(answer);
        }
    }

    private static Question[] ReadManifest(ArraySegment<byte> payload)
    {
        using var reader = new BinaryReader(
            new MemoryStream(payload.Array!, payload.Offset, payload.Count, writable: false), Encoding.UTF8);
        var questions = new Question[ReadCount(reader)];
        for (int i = 0; i < questions.Length; i++)
        {
            questions[i] = new Question(
                (QuestionKind)reader.ReadByte(), reader.ReadString(), reader.ReadString(), reader.ReadBoolean());
        }

        return questions;
    }

    private KeyValuePair<Question, string>[] Replay(Question[] questions)
    {
        var answers = new KeyValuePair<Question, string>[questions.Length];
        void Ask(int i) => answers[i] = new(questions[i], Answer(_files, questions[i]));

        int threads = _files.GetType() == typeof(PhysicalDirectoryVfs) ? _limits.ResolveDecodeParallelism() : 1;
        if (threads > 1)
        {
            Parallel.For(0, questions.Length, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = _cancellation }, Ask);
        }
        else
        {
            for (int i = 0; i < questions.Length; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                Ask(i);
            }
        }

        return answers;
    }

    private static string Answer(IVirtualFileSystem files, Question question) => question.Kind switch
    {
        QuestionKind.FileExists => Answer(files.FileExists(question.Path)),
        QuestionKind.DirectoryExists => Answer(files.DirectoryExists(question.Path)),
        QuestionKind.Text => Answer(files.ReadAllText(question.Path)),
        QuestionKind.Bytes => Answer(files.ReadAllBytes(question.Path)),
        QuestionKind.Files => AnswerFiles([.. files.EnumerateFiles(question.Path, question.Pattern, question.Recursive)]),
        _ => throw new InvalidDataException(),
    };

    private static string Answer(bool exists) => exists ? "1" : "0";

    private static string Answer(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));

    private static string Answer(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string AnswerFiles(string[] paths) => Answer(string.Join('\0', paths));

    private bool TryReadEnvelope(string key, out ArraySegment<byte> payload)
    {
        payload = default;
        if (!_cache.TryRead(key, out byte[]? bytes))
        {
            return false;
        }

        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
        if (reader.ReadUInt32() != Magic || reader.ReadString() != key)
        {
            return false;
        }

        int start = (int)reader.BaseStream.Position;
        int length = bytes.Length - start - SHA256.HashSizeInBytes;
        if (length < 0 || !SHA256.HashData(bytes.AsSpan(start, length)).AsSpan().SequenceEqual(bytes.AsSpan(start + length)))
        {
            return false;
        }

        payload = new ArraySegment<byte>(bytes, start, length);
        return true;
    }

    private void WriteEnvelope(string key, Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8);
        writer.Write(Magic);
        writer.Write(key);
        writer.Flush();
        int start = (int)buffer.Length;
        write(writer);
        writer.Flush();
        writer.Write(SHA256.HashData(buffer.GetBuffer().AsSpan(start, (int)buffer.Length - start)));
        writer.Flush();
        _cache.Write(key, buffer.ToArray());
    }

    private static void WriteDiagnostics(BinaryWriter writer, ImmutableArray<Diagnostic> diagnostics)
    {
        writer.Write(diagnostics.Length);
        foreach (Diagnostic d in diagnostics)
        {
            writer.Write(d.Code);
            writer.Write((byte)d.Severity);
            writer.Write(d.Message);
            writer.Write(d.Span.FileId);
            writer.Write(d.Span.StartLine);
            writer.Write(d.Span.StartColumn);
            writer.Write(d.Span.EndLine);
            writer.Write(d.Span.EndColumn);
            WriteOptional(writer, d.FilePath);
            WriteOptional(writer, d.RawLineText);
            WriteOptional(writer, d.MessageKey);
            writer.Write(d.Arguments.Length);
            foreach (string argument in d.Arguments)
            {
                WriteOptional(writer, argument);
            }
        }
    }

    private static ImmutableArray<Diagnostic> ReadDiagnostics(BinaryReader reader)
    {
        var diagnostics = new Diagnostic[ReadCount(reader)];
        for (int i = 0; i < diagnostics.Length; i++)
        {
            string code = reader.ReadString();
            var severity = (DiagnosticSeverity)reader.ReadByte();
            string message = reader.ReadString();
            var span = new SourceSpan(
                reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
            string? filePath = ReadOptional(reader);
            string? rawLineText = ReadOptional(reader);
            string? messageKey = ReadOptional(reader);
            var arguments = new string[ReadCount(reader)];
            for (int a = 0; a < arguments.Length; a++)
            {
                arguments[a] = ReadOptional(reader)!;
            }

            diagnostics[i] = new Diagnostic(
                code, severity, message, span, filePath, rawLineText, ImmutableArray.Create(arguments), messageKey);
        }

        return ImmutableArray.Create(diagnostics);
    }

    private static int ReadCount(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        return count >= 0 && count <= reader.BaseStream.Length - reader.BaseStream.Position
            ? count
            : throw new InvalidDataException();
    }

    private static void WriteOptional(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null)
        {
            writer.Write(value);
        }
    }

    private static string? ReadOptional(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;

    private enum QuestionKind : byte
    {
        FileExists,
        DirectoryExists,
        Text,
        Bytes,
        Files,
    }

    private readonly record struct Question(QuestionKind Kind, string Path, string Pattern = "", bool Recursive = false);

    private sealed class Recorder(IVirtualFileSystem inner) : IVirtualFileSystem
    {
        private readonly Dictionary<Question, string> _answers = [];
        private readonly Lock _sync = new();
        private bool _unrepeatable;

        public bool Repeatable
        {
            get { lock (_sync) { return !_unrepeatable; } }
        }

        public KeyValuePair<Question, string>[] Answers()
        {
            lock (_sync)
            {
                return
                [
                    .. _answers
                        .OrderBy(static a => a.Key.Kind)
                        .ThenBy(static a => a.Key.Path, StringComparer.Ordinal)
                        .ThenBy(static a => a.Key.Pattern, StringComparer.Ordinal)
                        .ThenBy(static a => a.Key.Recursive),
                ];
            }
        }

        public string RootDescription => inner.RootDescription;

        public bool FileExists(string virtualPath)
        {
            bool exists = inner.FileExists(virtualPath);
            Note(new Question(QuestionKind.FileExists, virtualPath), Answer(exists));
            return exists;
        }

        public bool DirectoryExists(string virtualPath)
        {
            bool exists = inner.DirectoryExists(virtualPath);
            Note(new Question(QuestionKind.DirectoryExists, virtualPath), Answer(exists));
            return exists;
        }

        public Stream OpenRead(string virtualPath) => new MemoryStream(ReadAllBytes(virtualPath), writable: false);

        public byte[] ReadAllBytes(string virtualPath)
        {
            byte[] bytes = inner.ReadAllBytes(virtualPath);
            Note(new Question(QuestionKind.Bytes, virtualPath), Answer(bytes));
            return bytes;
        }

        public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null)
        {
            string text = inner.ReadAllText(virtualPath, overrideEncoding);
            if (overrideEncoding is null)
            {
                Note(new Question(QuestionKind.Text, virtualPath), Answer(text));
            }
            else
            {
                lock (_sync)
                {
                    _unrepeatable = true;
                }
            }

            return text;
        }

        public IEnumerable<string> EnumerateFiles(
            string directoryVirtualPath = "",
            string searchPattern = "*",
            bool recursive = true)
        {
            string[] paths = [.. inner.EnumerateFiles(directoryVirtualPath, searchPattern, recursive)];
            Note(new Question(QuestionKind.Files, directoryVirtualPath, searchPattern, recursive), AnswerFiles(paths));
            return paths;
        }

        public void Dispose()
        {
        }

        private void Note(Question question, string answer)
        {
            lock (_sync)
            {
                if (!_answers.TryAdd(question, answer) && _answers[question] != answer)
                {
                    _unrepeatable = true;
                }
            }
        }
    }
}
