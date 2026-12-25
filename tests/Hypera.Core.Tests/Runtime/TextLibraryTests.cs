using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hypera.Bytecode;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.Tests.Plugins;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class TextLibraryTests(TextLibraryTests.Scripts scripts) : IClassFixture<TextLibraryTests.Scripts>
{
    private const long Otherwise = -77;
    private const string Damaged = "The text is not valid JSON.";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public sealed class Scripts : IDisposable
    {
        private const string Header = "#DIMS JA\n#DIMS JB\n#DIMS JC\n#DIMS JD\n#DIMS JS\n#DIM JI\n#DIM JN\n";

        private static readonly (string Entry, string Line)[] Entries =
        [
            ("GET", "JN = HPR_JSON_GET(JA, JB, -77)"),
            ("GET0", "JN = HPR_JSON_GET(JA, JB)"),
            ("GETS", "JS '= HPR_JSON_GETS(JA, JB, \"?\")"),
            ("GETS0", "JS '= HPR_JSON_GETS(JA, JB)"),
            ("TYPE", "JN = HPR_JSON_TYPE(JA, JB)"),
            ("TYPE0", "JN = HPR_JSON_TYPE(JA)"),
            ("COUNT", "JN = HPR_JSON_COUNT(JA, JB)"),
            ("COUNT0", "JN = HPR_JSON_COUNT(JA)"),
            ("KEY", "JS '= HPR_JSON_KEY(JA, JB, JI)"),
            ("SET", "JS '= HPR_JSON_SET(JA, JB, JC)"),
            ("SETN", "JS '= HPR_JSON_SET(JA, JB, JI)"),
            ("SETX", "JS '= HPR_JSON_SET(JA, JB, JI + 1)"),
            ("PUT", "JS '= HPR_JSON_PUT(JA, JB, JC)"),
            ("REMOVE", "JS '= HPR_JSON_REMOVE(JA, JB)"),
            ("BASE64", "JS '= HPR_BASE64(JA)"),
            ("UNBASE64", "JS '= HPR_UNBASE64(JA)"),
            ("URLENCODE", "JS '= HPR_URLENCODE(JA)"),
            ("URLDECODE", "JS '= HPR_URLDECODE(JA)"),
            ("HASH", "JS '= HPR_HASH(JA, JB, JC)"),
            ("HASH0", "JS '= HPR_HASH(JA, JB)"),
            ("HMAC", "JS '= HPR_HMAC(JA, JD, JB, JC)"),
            ("HMAC0", "JS '= HPR_HMAC(JA, JD, JB)"),
            ("TURNS", "JS '= HPR_JSON_GETS(JA, JB, \"?\") + HPR_JSON_GETS(JC, JB, \"?\") + HPR_JSON_GETS(JC, JB, \"?\") + HPR_JSON_GETS(JA, JB, \"?\")"),
        ];

        private readonly HyperaGameHost _host = LinkerTestKit.Game(
            "@MAIN\nRETURN\n" + string.Concat(Entries.Select(e => $"@{e.Entry}\n{e.Line}\nRETURN\n")), Header);

        public (long Number, string Text, Exception? Fault) Call(
            string entry, string a, string b = "", string c = "", string d = "", long i = 0)
        {
            using var engine = new EmueraEngine(_host.Engine.Module, new CompilerMemoryVfs()) { Language = "en" };
            VariableStore variables = engine.FastVariables!;
            variables.SetStr("JA", a);
            variables.SetStr("JB", b);
            variables.SetStr("JC", c);
            variables.SetStr("JD", d);
            variables.SetInt("JI", i);
            engine.PushEntryFrame(engine.Module.Functions.First(f => f.Name == entry));
            EngineStepStatus status = engine.Step(2_000_000);
            Assert.Equal(engine.FaultException is null ? EngineStepStatus.Completed : EngineStepStatus.Faulted, status);
            return (variables.GetInt("JN"), variables.GetStr("JS"), engine.FaultException);
        }

        public void Dispose() => _host.Dispose();
    }

    private long Number(string entry, string a, string b = "", long i = 0)
    {
        (long number, _, Exception? fault) = scripts.Call(entry, a, b, i: i);
        Assert.Null(fault);
        return number;
    }

    private string Text(string entry, string a, string b = "", string c = "", string d = "", long i = 0)
    {
        (_, string text, Exception? fault) = scripts.Call(entry, a, b, c, d, i);
        Assert.Null(fault);
        return text;
    }

    private string Fault(string entry, string a, string b = "", string c = "", string d = "", long i = 0)
    {
        Exception? fault = scripts.Call(entry, a, b, c, d, i).Fault;
        Assert.NotNull(fault);
        return fault.Message;
    }

    private static string NoPlace(string path) => $"The JSON text has no place '{path}' for a value.";

    public static TheoryData<string> LargeDocuments => new()
    {
        "[" + string.Join(',', Enumerable.Range(0, 100).Select(static i => $"[{i},\"{i}\"]")) + "]",
        "{" + string.Join(',', Enumerable.Range(0, 100).Select(static i => $"\"k{i}\":{{\"x\":{i}}}")) + ",\"twice\":1,\"\\u0074wice\":2,\"\\ud800\":3}",
        "{\"a\":[" + string.Join(',', Enumerable.Range(0, 100)) + "],\"b\":[" + string.Join(',', Enumerable.Range(0, 100).Select(static i => $"{{\"0\":{i}}}")) + "]}",
        "{\"a\":[1,2,3]}",
        "\"text\"",
        "[1,",
        "",
    };

    [Theory]
    [MemberData(nameof(LargeDocuments))]
    public void ADocumentThatIsReadOften_GivesTheSameAnswersAsOneThatIsReadOnce(string json)
    {
        string[] paths = ["", "/", "/0", "/99", "/99/1", "/100", "/01", "/-", "/k7", "/k99/x", "/k100", "/twice", "/\uD800", "/a/50", "/b/50", "/b/50/0", "/a/50/0"];
        var often = new TextLibrary();
        for (int round = 0; round < 5; round++)
        {
            foreach (string path in paths)
            {
                var once = new TextLibrary();
                Assert.Equal(once.GetText(json, path, "?"), often.GetText(json, path, "?"));
                Assert.Equal(once.GetNumber(json, path, Otherwise), often.GetNumber(json, path, Otherwise));
                Assert.Equal(once.GetKind(json, path), often.GetKind(json, path));
                Assert.Equal(once.Count(json, path), often.Count(json, path));
                foreach (long index in new long[] { -1, 0, 50, 99, 102, 103 })
                {
                    Assert.Equal(once.GetKey(json, path, index), often.GetKey(json, path, index));
                }
            }
        }
    }

    [Fact]
    public void ALoopOverALongAnswer_TakesTimeByItsLength()
    {
        const int count = 150_000;
        string list = "[" + string.Join(',', Enumerable.Repeat("{\"a\":1}", count)) + "]";
        string members = "{" + string.Join(',', Enumerable.Range(0, count).Select(static i => $"\"k{i}\":{{\"a\":1}}")) + "}";
        var texts = new TextLibrary();
        var clock = Stopwatch.StartNew();
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += texts.GetNumber(list, $"/{i}/a", 0) + texts.GetNumber(members, $"/{texts.GetKey(members, "", i)}/a", 0);
        }

        Assert.Equal(2L * count, sum);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 20);
    }

    private static string Nested(int levels) => new string('[', levels) + new string(']', levels);

    private static string Expand(string marked) => marked switch
    {
        "<deep64>" => Nested(64),
        "<deep65>" => Nested(65),
        "<deep100000>" => new string('[', 100_000),
        "<deepobject>" => string.Concat(Enumerable.Repeat("{\"a\":", 65)) + "1" + new string('}', 65),
        _ => marked
            .Replace("<D800>", "\uD800", StringComparison.Ordinal)
            .Replace("<DC00>", "\uDC00", StringComparison.Ordinal)
            .Replace("<BOM>", "\uFEFF", StringComparison.Ordinal)
            .Replace("<NUL>", "\0", StringComparison.Ordinal),
    };

    [Theory]
    [InlineData("", "a")]
    [InlineData("/a/0/b", "7")]
    [InlineData("/s~1t", "1")]
    [InlineData("/m~0n", "2")]
    [InlineData("/~01", "3")]
    [InlineData("/", "4")]
    public void APointer_NamesItsPlace(string path, string expected)
    {
        const string Json = """{"a":[{"b":7}],"s/t":1,"m~n":2,"~1":3,"":4}""";

        Assert.Equal(path.Length == 0 ? Json : expected, Text("GETS", Json, path));
    }

    [Theory]
    [InlineData("01")]
    [InlineData("00")]
    [InlineData("+0")]
    [InlineData(" 0")]
    [InlineData("-1")]
    [InlineData("-")]
    [InlineData("99999999999999999999")]
    public void AnIndexThatRfc6901DoesNotAllow_NamesNothing(string index)
    {
        Assert.Equal("?", Text("GETS", "[10,11]", "/" + index));
        Assert.Equal(0, Number("TYPE", "[10,11]", "/" + index));
        Assert.Equal("[10,11]", Text("REMOVE", "[10,11]", "/" + index));
    }

    [Theory]
    [InlineData("01")]
    [InlineData("00")]
    public void AnIndexWithALeadingZero_IsNoPlaceToWrite(string index) =>
        Assert.Equal(NoPlace("/" + index), Fault("SET", "[10,11]", "/" + index, "x"));

    [Theory]
    [InlineData("GET")]
    [InlineData("GETS")]
    [InlineData("TYPE")]
    [InlineData("COUNT")]
    [InlineData("KEY")]
    [InlineData("SET")]
    [InlineData("PUT")]
    [InlineData("REMOVE")]
    public void APathWithoutASlash_FaultsAndIsNamed(string function)
    {
        foreach (string path in (string[])["a/b", "#/a"])
        {
            Assert.Contains($"'{path}' is not a path in JSON", Fault(function, """{"a":1}""", path, "1"));
        }
    }

    [Theory]
    [InlineData("TYPE", 0)]
    [InlineData("KEY", -1)]
    public void APathWithoutASlash_FaultsWhateverTheRestIs(string function, long index) =>
        Assert.Contains("'nope' is not a path in JSON", Fault(function, "damaged", "nope", i: index));

    [Theory]
    [InlineData("", -1, -1, -77, "?", 0, "")]
    [InlineData("   ", -1, -1, -77, "?", 0, "")]
    [InlineData("{", -1, -1, -77, "?", 0, "")]
    [InlineData("{\"a\":}", -1, -1, -77, "?", 0, "")]
    [InlineData("[1,]", -1, -1, -77, "?", 0, "")]
    [InlineData("{}{}", -1, -1, -77, "?", 0, "")]
    [InlineData("/*c*/{}", -1, -1, -77, "?", 0, "")]
    [InlineData("{\"a\":NaN}", -1, -1, -77, "?", 0, "")]
    [InlineData("<NUL>", -1, -1, -77, "?", 0, "")]
    [InlineData("<BOM>{}", -1, -1, -77, "?", 0, "")]
    [InlineData("<D800>", -1, -1, -77, "?", 0, "")]
    [InlineData("{\"a\":\"<D800>\"}", -1, -1, -77, "?", 0, "")]
    [InlineData("{\"<DC00>\":1}", -1, -1, -77, "?", 0, "")]
    [InlineData("<deep65>", -1, -1, -77, "?", 0, "")]
    [InlineData("<deep100000>", -1, -1, -77, "?", 0, "")]
    [InlineData("<deepobject>", -1, -1, -77, "?", 0, "")]
    [InlineData("<deep64>", 5, 0, -77, "?", 1, "")]
    [InlineData("{\"a\":\"\\ud800\"}", 6, 4, -77, "?", 1, "a")]
    [InlineData("{\"a\":\"x\\udc00y\"}", 6, 4, -77, "?", 1, "a")]
    [InlineData("{\"\\ud800\":1}", 6, 0, -77, "?", 1, "")]
    [InlineData("{\"\\ud800\":1,\"a\":2}", 6, 3, 2, "2", 2, "")]
    [InlineData("{\"a\":2,\"\\ud800\":1}", 6, 3, 2, "2", 2, "a")]
    [InlineData("{\"a\":{\"\\ud800\":1}}", 6, 6, -77, "{\"\\ud800\":1}", 1, "a")]
    [InlineData("{\"a\":1,\"a\":2}", 6, 3, 2, "2", 2, "a")]
    [InlineData("{\"a\":1e400}", 6, 3, -77, "1e400", 1, "a")]
    [InlineData("{\"a\":-9223372036854775809}", 6, 3, -77, "-9223372036854775809", 1, "a")]
    [InlineData("{\"a\":\"123456789012345678901234567890\"}", 6, 4, -77, "123456789012345678901234567890", 1, "a")]
    [InlineData("{\"a\":null}", 6, 1, -77, "?", 1, "a")]
    public void ReadingHostileText_NeverFaults(
        string marked, long type, long typeOfA, long number, string text, long count, string key)
    {
        string json = Expand(marked);

        Assert.Equal(type, Number("TYPE0", json));
        Assert.Equal(typeOfA, Number("TYPE", json, "/a"));
        Assert.Equal(number, Number("GET", json, "/a"));
        Assert.Equal(text, Text("GETS", json, "/a"));
        Assert.Equal(count, Number("COUNT0", json));
        Assert.Equal(key, Text("KEY", json));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("<D800>")]
    [InlineData("{\"a\":\"\\ud800\"}")]
    public void OneRun_ReadsGoodAndHostileTextInTurns(string marked) =>
        Assert.Equal("1??1", Text("TURNS", """{"a":1}""", "/a", Expand(marked)));

    [Theory]
    [InlineData("<D800>")]
    [InlineData("/<D800>")]
    [InlineData("/a/<DC00>")]
    public void ALoneSurrogateInThePath_FaultsOnlyWithoutASlash(string marked)
    {
        string path = Expand(marked);
        foreach (string function in (string[])["GET", "GETS", "TYPE", "COUNT", "KEY", "REMOVE"])
        {
            (_, _, Exception? fault) = scripts.Call(function, """{"a":{"b":1}}""", path);
            if (path[0] == '/')
            {
                Assert.Null(fault);
            }
            else
            {
                Assert.Contains("is not a path in JSON", fault!.Message);
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("\"a\"")]
    [InlineData("<D800>")]
    [InlineData("{\"a\":\"<D800>\"}")]
    [InlineData("<deep64>")]
    [InlineData("<deep65>")]
    [InlineData("<deep100000>")]
    [InlineData("<deepobject>")]
    [InlineData("{\"a\":\"\\ud800\"}")]
    [InlineData("{\"\\ud800\":1}")]
    [InlineData("{\"\\ud800\":1,\"a\":2}")]
    [InlineData("{\"a\":{\"\\ud800\":1}}")]
    [InlineData("[\"\\ud800\"]")]
    [InlineData("\"\\ud800\"")]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":{\"b\":1,\"b\":2}}")]
    [InlineData("[{\"a\":1,\"a\":2}]")]
    [InlineData("{\"a\":1e400}")]
    public void WritingHostileText_GivesReadableJsonOrAKnownFault(string marked)
    {
        string json = Expand(marked);
        foreach ((string function, string target, string path, string value) in new[]
        {
            ("SET", json, "", "1"),
            ("SET", json, "/z", "1"),
            ("SET", json, "/a", "1"),
            ("SET", json, "/a/b", "1"),
            ("SET", json, "/0", "1"),
            ("PUT", json, "/z", "1"),
            ("PUT", "{}", "/z", json),
            ("PUT", "{}", "", json),
            ("REMOVE", json, "", ""),
            ("REMOVE", json, "/z", ""),
            ("REMOVE", json, "/a", ""),
            ("REMOVE", json, "/a/b", ""),
            ("REMOVE", json, "/0", ""),
        })
        {
            (_, string text, Exception? fault) = scripts.Call(function, target, path, value);
            string call = $"{function} '{path}'";
            if (fault is null)
            {
                Assert.True(Number("TYPE0", text) >= 1, $"{call} wrote {text}");
            }
            else
            {
                Assert.True(fault.Message == Damaged || fault.Message == NoPlace(path), $"{call}: {fault.GetType().Name}: {fault.Message}");
            }
        }
    }

    [Theory]
    [InlineData("1.9", 1)]
    [InlineData("-1.9", -1)]
    [InlineData("-0.5", 0)]
    [InlineData("1.5e1", 15)]
    [InlineData("\"12\"", 12)]
    [InlineData("\"-1.9\"", -1)]
    [InlineData("\"1,5\"", -77)]
    [InlineData("\"12a\"", -77)]
    [InlineData("\"\"", -77)]
    [InlineData("true", 1)]
    [InlineData("false", 0)]
    [InlineData("null", -77)]
    [InlineData("[1]", -77)]
    [InlineData("{}", -77)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("-9223372036854775808", long.MinValue)]
    [InlineData("9223372036854775808", -77)]
    public void Get_GivesAWholeNumber(string value, long expected) => Assert.Equal(expected, Number("GET", value));

    [Fact]
    public void AnOmittedOtherwise_IsZeroOrEmpty()
    {
        Assert.Equal(0, Number("GET0", "damaged", "/a"));
        Assert.Equal("", Text("GETS0", "damaged", "/a"));
    }

    [Theory]
    [InlineData("12", "12")]
    [InlineData("1.50", "1.50")]
    [InlineData("true", "true")]
    [InlineData("{ \"b\" : [1] }", "{ \"b\" : [1] }")]
    [InlineData("null", "?")]
    public void Gets_GivesOtherValuesAsTheirJsonText(string value, string expected) =>
        Assert.Equal(expected, Text("GETS", $$"""{"a":{{value}}}""", "/a"));

    [Theory]
    [InlineData("", "/a", "1", "{\"a\":\"1\"}")]
    [InlineData("", "", "1", "\"1\"")]
    [InlineData("{}", "/a/b/c", "v", "{\"a\":{\"b\":{\"c\":\"v\"}}}")]
    [InlineData("{}", "/a/0", "v", "{\"a\":[\"v\"]}")]
    [InlineData("{}", "/a/-", "v", "{\"a\":[\"v\"]}")]
    [InlineData("{}", "/a/1", "v", "{\"a\":{\"1\":\"v\"}}")]
    [InlineData("[1]", "/-", "v", "[1,\"v\"]")]
    [InlineData("[1]", "/1", "v", "[1,\"v\"]")]
    [InlineData("[1]", "/0", "v", "[\"v\"]")]
    [InlineData("[]", "/-/a", "v", "[{\"a\":\"v\"}]")]
    [InlineData("{\"a\":null}", "/a/b", "v", "{\"a\":{\"b\":\"v\"}}")]
    public void Set_CreatesWhatIsMissing(string json, string path, string value, string expected) =>
        Assert.Equal(expected, Text("SET", json, path, value));

    [Theory]
    [InlineData("[1]", "/2")]
    [InlineData("{\"a\":[[]]}", "/a/0/1/5")]
    [InlineData("[1]", "/x")]
    [InlineData("[1]", "/2/a")]
    [InlineData("{\"a\":5}", "/a/b")]
    [InlineData("{\"a\":\"s\"}", "/a/b/c")]
    [InlineData("5", "/a")]
    [InlineData("null", "/a")]
    public void AnImpossiblePlace_Faults(string json, string path)
    {
        Assert.Equal(NoPlace(path), Fault("SET", json, path, "v"));
        Assert.Equal(NoPlace(path), Fault("PUT", json, path, "[]"));
    }

    [Theory]
    [InlineData("SET", "{", "1")]
    [InlineData("REMOVE", "{", "")]
    [InlineData("PUT", "{", "1")]
    [InlineData("PUT", "{}", "{")]
    [InlineData("PUT", "{}", "")]
    public void DamagedJson_FaultsAWriter(string function, string json, string value) =>
        Assert.Equal(Damaged, Fault(function, json, "/a", value));

    [Theory]
    [InlineData("SET", "/a", "{\"a\":\"1\"}")]
    [InlineData("PUT", "/a", "{\"a\":1}")]
    [InlineData("REMOVE", "/a", "{}")]
    public void AWriter_ReadsEmptyTextAsAnEmptyObject(string function, string path, string expected) =>
        Assert.Equal(expected, Text(function, "", path, "1"));

    [Theory]
    [InlineData("/z")]
    [InlineData("/a/z")]
    [InlineData("/a/0/z")]
    [InlineData("/b/1")]
    [InlineData("/b/x")]
    [InlineData("/z/z/z")]
    public void Remove_OfNothingThere_ChangesNothing(string path)
    {
        const string Json = """{"a":[1],"b":[2]}""";

        Assert.Equal(Json, Text("REMOVE", Json, path));
    }

    [Theory]
    [InlineData("/a", "{\"b\":[2,3]}")]
    [InlineData("/b/0", "{\"a\":1,\"b\":[3]}")]
    public void Remove_TakesOutWhatIsThere(string path, string expected) =>
        Assert.Equal(expected, Text("REMOVE", """{"a":1,"b":[2,3]}""", path));

    [Theory]
    [InlineData("")]
    [InlineData("\u65E5\u672C\u8A9E")]
    [InlineData("<a href='x'>&+</a>")]
    [InlineData("quote \" slash \\ / percent % brace {x}")]
    [InlineData("line\r\nnext\ttab<NUL>end")]
    [InlineData("\uD83D\uDE00")]
    [InlineData("\u2028\u007F<BOM>")]
    public void WhatSetWrote_IsReadBackUnchanged(string marked)
    {
        string value = Expand(marked);

        string json = Text("SET", "", "/k", value);

        Assert.Equal(value, Text("GETS", json, "/k"));
        string named = "/" + value.Replace("~", "~0").Replace("/", "~1");
        Assert.Equal(value, Text("GETS", Text("SET", "", named, value), named));
    }

    [Fact]
    public void Set_WritesJapaneseAndMarkupAsTheyAre() =>
        Assert.Equal("{\"\u65E5\":\"\u672C<&>'+\"}", Text("SET", "", "/\u65E5", "\u672C<&>'+"));

    [Theory]
    [InlineData("<D800>")]
    [InlineData("a<DC00>b")]
    public void ALoneSurrogateInWhatIsWritten_DoesNotFault(string marked)
    {
        string value = Expand(marked);

        string asValue = Text("SET", "", "/k", value);
        string asName = Text("SET", "", "/" + value, "v");

        Assert.Equal(4, Number("TYPE", asValue, "/k"));
        Assert.Equal(value.Replace('\uD800', '\uFFFD').Replace('\uDC00', '\uFFFD'), Text("GETS", asValue, "/k"));
        Assert.Equal(1, Number("COUNT0", asName));
    }

    [Theory]
    [InlineData("/<D800>")]
    [InlineData("/<DC00>/x")]
    public void ANameWithALoneSurrogate_IsWrittenOnce_AndStaysWritable(string marked)
    {
        string path = Expand(marked);

        string once = Text("SET", "", path, "v");
        string twice = Text("SET", once, path, "w");

        Assert.Equal(1, Number("COUNT0", twice));
        Assert.Equal(twice, Text("REMOVE", twice, "/absent"));
        Assert.Equal(once, Text("SET", twice, path, "v"));
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":\"\\ud800\"}")]
    [InlineData("{\"\\ud800\":1}")]
    [InlineData("{\"a\":\"<D800>\"}")]
    public void TextThatCannotBeRewritten_IsDamagedToEveryWriter(string marked)
    {
        string json = Expand(marked);

        Assert.Equal(Damaged, Fault("SET", json, "/z", "1"));
        Assert.Equal(Damaged, Fault("REMOVE", json, "/z"));
        Assert.Equal(Damaged, Fault("PUT", json, "/z", "1"));
        Assert.Equal(Damaged, Fault("PUT", "{}", "/z", json));
    }

    [Fact]
    public void Remove_WritesTheJsonCompact_EvenWhenNothingIsThere() =>
        Assert.Equal("{\"a\":1}", Text("REMOVE", "{ \"a\" : 1 }", "/z"));

    [Theory]
    [InlineData("SETN", 42, "{\"a\":42}")]
    [InlineData("SETN", long.MinValue, "{\"a\":-9223372036854775808}")]
    [InlineData("SETX", 41, "{\"a\":42}")]
    public void Set_WritesANumberAsANumber(string entry, long number, string expected) =>
        Assert.Equal(expected, Text(entry, "", "/a", i: number));

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    [InlineData(5000, false)]
    public void Set_DoesNotWriteWhatIsNestedTooDeepToRead(int steps, bool fits)
    {
        string path = string.Concat(Enumerable.Repeat("/a", steps));
        if (fits)
        {
            Assert.Equal("v", Text("GETS", Text("SET", "", path, "v"), path));
        }
        else
        {
            Assert.Equal(NoPlace(path), Fault("SET", "", path, "v"));
        }
    }

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, false)]
    public void Put_DoesNotWriteWhatIsNestedTooDeepToRead(int levels, bool fits)
    {
        if (fits)
        {
            Assert.Equal(6, Number("TYPE0", Text("PUT", "", "/a", Nested(levels))));
        }
        else
        {
            Assert.Equal(NoPlace("/a"), Fault("PUT", "", "/a", Nested(levels)));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text")]
    [InlineData("\u65E5\u672C\u8A9E \uD83D\uDE00")]
    [InlineData("a b+c%20d&e=f/g?h#i~j")]
    [InlineData("line\r\nnext<NUL>end")]
    public void Base64AndUrlEncoding_GiveBackWhatWentIn(string marked)
    {
        string value = Expand(marked);

        Assert.Equal(value, Text("UNBASE64", Text("BASE64", value)));
        Assert.Equal(value, Text("URLDECODE", Text("URLENCODE", value)));
    }

    [Fact]
    public void Base64AndUrlEncoding_TakeLongText()
    {
        string value = new string('\u65E5', 100_000);

        Assert.Equal(value, Text("UNBASE64", Text("BASE64", value)));
        Assert.Equal(value, Text("URLDECODE", Text("URLENCODE", value)));
    }

    [Theory]
    [InlineData("BASE64", "abc", "YWJj")]
    [InlineData("UNBASE64", "Pj4-Pz8_", ">>>???")]
    [InlineData("UNBASE64", "Pj4+Pz8/", ">>>???")]
    [InlineData("UNBASE64", "YQ", "a")]
    [InlineData("UNBASE64", "YWI", "ab")]
    [InlineData("UNBASE64", "Y\tW\r\nI", "ab")]
    [InlineData("UNBASE64", "YWJjZ", "")]
    [InlineData("BASE64", "<D800>", "77+9")]
    [InlineData("UNBASE64", "!!!", "")]
    [InlineData("UNBASE64", "abc", "")]
    [InlineData("UNBASE64", "YWJj=", "")]
    [InlineData("UNBASE64", "/w==", "")]
    [InlineData("UNBASE64", "7aCA", "")]
    [InlineData("UNBASE64", "wK8=", "")]
    [InlineData("UNBASE64", "<D800>", "")]
    [InlineData("URLENCODE", "a b+c", "a%20b%2Bc")]
    [InlineData("URLENCODE", "<D800>", "%EF%BF%BD")]
    [InlineData("URLDECODE", "a+b%20c", "a+b c")]
    [InlineData("URLDECODE", "%", "%")]
    [InlineData("URLDECODE", "%2", "%2")]
    [InlineData("URLDECODE", "%zz", "%zz")]
    [InlineData("URLDECODE", "%FF", "%FF")]
    [InlineData("URLDECODE", "%ED%A0%80", "%ED%A0%80")]
    public void Encoding_AnswersHostileText(string function, string input, string expected) =>
        Assert.Equal(expected, Text(function, Expand(input)));

    [Theory]
    [InlineData("sha1", "abc", "a9993e364706816aba3e25717850c26c9cd0d89d")]
    [InlineData("sha1", "", "da39a3ee5e6b4b0d3255bfef95601890afd80709")]
    [InlineData("Sha256", "abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("sha256", "", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("SHA384", "abc", "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7")]
    [InlineData("sha384", "", "38b060a751ac96384cd9327eb1b1e36a21fdb71114be07434c0cc7bf63f6e1da274edebfe76f65fbd51ad2f14898b95b")]
    [InlineData("sha512", "abc", "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f")]
    [InlineData("sha512", "", "cf83e1357eefb8bdf1542850d66d8007d620e4050b5715dc83f4a921d36ce9ce47d0d13c5d85f2b0ff8318d2877eec2f63b931bd47417a81a538327af927da3e")]
    public void Hash_GivesThePublishedDigest(string algorithm, string text, string hex)
    {
        Assert.Equal(hex, Text("HASH0", algorithm, text));
        Assert.Equal(hex, Text("HASH", algorithm, text, "HeX"));
        Assert.Equal(Convert.ToBase64String(Convert.FromHexString(hex)), Text("HASH", algorithm, text, "BASE64"));
    }

    [Theory]
    [InlineData("sha1", 1, "b617318655057264e28bc0b6fb378c8ef146be00")]
    [InlineData("sha1", 2, "effcdf6ae5eb2fa2d27416d5f184df9c259a7c79")]
    [InlineData("sha256", 1, "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7")]
    [InlineData("sha256", 2, "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843")]
    [InlineData("SHA384", 1, "afd03944d84895626b0825f4ab46907f15f9dadbe4101ec682aa034c7cebc59cfaea9ea9076ede7f4af152e8b2fa9cb6")]
    [InlineData("sha384", 2, "af45d2e376484031617f78d2b58a6b1b9c7ef464f5a01b47e42ec3736322445e8e2240ca5e69e2c78b3239ecfab21649")]
    [InlineData("sha512", 1, "87aa7cdea5ef619d4ff0b4241a1d6cb02379f4e2ce4ec2787ad0b30545e17cdedaa833b7d6b8a702038b274eaea3f4e4be9d914eeb61f1702e696c203a126854")]
    [InlineData("sha512", 2, "164b7a7bfcf819e2e395fbe73b56e0a387bd64222e831fd610270cd7ea2505549758bf75c05a994a6d034f65f8f0e6fdcaeab1a34d4a6b4b636e070a38bce737")]
    public void Hmac_GivesThePublishedDigest(string algorithm, int rfcCase, string hex)
    {
        (string key, string text) = rfcCase == 1
            ? (new string('\u000B', 20), "Hi There")
            : ("Jefe", "what do ya want for nothing?");

        Assert.Equal(hex, Text("HMAC0", algorithm, text, d: key));
        Assert.Equal(Convert.ToBase64String(Convert.FromHexString(hex)), Text("HMAC", algorithm, text, "Base64", key));
    }

    [Fact]
    public void Hmac_TakesAKeyLongerThanABlock_AndTextOutsideAscii()
    {
        string key = new('k', 200);
        const string Value = "\u65E5\u672C\u8A9E";
        byte[] block = new byte[64];
        SHA256.HashData(Encoding.UTF8.GetBytes(key)).CopyTo(block, 0);
        byte[] Keyed(byte pad, byte[] rest) => SHA256.HashData([.. block.Select(b => (byte)(b ^ pad)), .. rest]);
        byte[] expected = Keyed(0x5C, Keyed(0x36, Encoding.UTF8.GetBytes(Value)));

        Assert.Equal(Convert.ToHexStringLower(expected), Text("HMAC0", "sha256", Value, d: key));
    }

    [Theory]
    [InlineData("HASH", "md5", "hex", "'md5' is not a known hash")]
    [InlineData("HASH", "SHA-256", "hex", "'SHA-256' is not a known hash")]
    [InlineData("HASH", "", "hex", "'' is not a known hash")]
    [InlineData("HMAC", "sha3", "hex", "'sha3' is not a known hash")]
    [InlineData("HASH", "sha1", "b64", "'b64' is not a known form")]
    [InlineData("HASH", "sha1", "", "'' is not a known form")]
    [InlineData("HMAC", "sha1", "raw", "'raw' is not a known form")]
    public void AnUnknownHashOrForm_FaultsAndIsNamed(string function, string algorithm, string format, string expected) =>
        Assert.Contains(expected, Fault(function, algorithm, "abc", format, "key"));

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public void TheCultureOfTheThread_ChangesNothing(string culture)
    {
        (string Entry, string A, string B, string C, long I)[] calls =
        [
            ("GET", "{\"I\":1.5}", "/I", "", 0),
            ("GET", "\"1,5\"", "", "", 0),
            ("GET", "\"-1.5\"", "", "", 0),
            ("GETS", "{\"I\":-1.5}", "/I", "", 0),
            ("TYPE", "{\"i\":1}", "/I", "", 0),
            ("SETN", "[1,2]", "/1", "", -1234567),
            ("PUT", "{}", "/I", "[-1.5]", 0),
            ("REMOVE", "[1,2]", "/1", "", 0),
            ("BASE64", "I\u0130i\u0131", "", "", 0),
            ("URLENCODE", "I\u0130i\u0131", "", "", 0),
            ("HASH", "SHA1", "I", "HEX", 0),
            ("HASH", "SHA512", "I", "BASE64", 0),
            ("HMAC", "SHA256", "I", "HEX", 0),
            ("COUNT", "{\"I\":[1,2]}", "/I", "", 0),
            ("KEY", "{\"i\":1,\"I\":2}", "", "", 1),
            ("SET", "{\"i\":1}", "/I", "\u0130", 0),
            ("UNBASE64", "xLBpxLE=", "", "", 0),
            ("URLDECODE", "%C4%B0+I", "", "", 0),
        ];
        CultureInfo before = CultureInfo.CurrentCulture;
        (long, string, string?)[] Answers(CultureInfo used)
        {
            CultureInfo.CurrentCulture = used;
            return [.. calls.Select(c =>
            {
                (long number, string text, Exception? fault) = scripts.Call(c.Entry, c.A, c.B, c.C, i: c.I);
                return (number, text, fault?.Message);
            })];
        }

        try
        {
            (long, string, string?)[] expected = Answers(CultureInfo.InvariantCulture);
            Assert.All(expected, answer => Assert.Null(answer.Item3));
            Assert.Equal(expected, Answers(CultureInfo.GetCultureInfo(culture)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("JN = HPR_JSON_GET(\"1\", \"\")")]
    [InlineData("JS '= HPR_JSON_GETS(\"1\", \"\")")]
    [InlineData("JN = HPR_JSON_TYPE(\"1\")")]
    [InlineData("JN = HPR_JSON_COUNT(\"1\")")]
    [InlineData("JS '= HPR_JSON_KEY(\"1\", \"\", 0)")]
    [InlineData("JS '= HPR_JSON_SET(\"\", \"/a\", 1)")]
    [InlineData("JS '= HPR_JSON_PUT(\"\", \"/a\", \"1\")")]
    [InlineData("JS '= HPR_JSON_REMOVE(\"\", \"/a\")")]
    [InlineData("JS '= HPR_BASE64(\"a\")")]
    [InlineData("JS '= HPR_UNBASE64(\"YQ==\")")]
    [InlineData("JS '= HPR_URLENCODE(\"a\")")]
    [InlineData("JS '= HPR_URLDECODE(\"a\")")]
    [InlineData("JS '= HPR_HASH(\"sha1\", \"a\")")]
    [InlineData("JS '= HPR_HMAC(\"sha1\", \"k\", \"a\")")]
    [InlineData("HPR_BASE64 \"a\"")]
    [InlineData("PRINTFORML %HPR_URLENCODE(\"a\")%")]
    public void AGameThatUsesTheLibrary_RequiresTheFeature(string line)
    {
        using HyperaGameHost host = LinkerTestKit.Game($"@MAIN\n{line}\nRETURN\n", "#DIMS JS\n#DIM JN\n");

        Assert.Contains(BytecodeFeatures.TextLibrary, host.Engine.Module.RequiredFeatures);
        LinkerTestKit.Run(host);
    }

    [Fact]
    public void AGameThatDoesNotUseTheLibrary_DoesNotRequireTheFeature()
    {
        using HyperaGameHost host = LinkerTestKit.Game("@MAIN\nPRINTFORML {ABS(-1)} %TOSTR(2)%\nRETURN\n");

        Assert.DoesNotContain(BytecodeFeatures.TextLibrary, host.Engine.Module.RequiredFeatures);
    }

    [Fact]
    public void AScript_PrintsWhatTheLibraryAnswers()
    {
        using HyperaGameHost host = LinkerTestKit.Game(
            "@MAIN\n"
            + "PRINTFORML {HPR_JSON_GET(\"[5]\", \"/0\")} %HPR_JSON_SET(\"\", \"/a\", 2)%\n"
            + "HPR_BASE64 \"abc\"\nPRINTFORML %RESULTS%\n"
            + "PRINTFORML %HPR_URLDECODE(HPR_URLENCODE(\"a b+\"))%\n"
            + "RETURN\n");

        Assert.Equal("5 {\"a\":2}\nYWJj\na b+\n", LinkerTestKit.Run(host));
    }

    [Fact]
    public void APlugin_UsesTheLibrary_AndItsFaultNamesNoRawError()
    {
        using var kit = new LinkerTestKit();
        PluginPackage plugin = kit.Plugin(
            "alice.text",
            "@RUN\nPRINTFORML %HPR_JSON_SET(\"\", \"/a\", 1)%\nPRINTFORML %HPR_JSON_SET(\"{\", \"/a\", 1)%\n",
            ["GO()=RUN"]);
        using HyperaGameHost host = LinkerTestKit.Game("@MAIN\nGO\nQUIT\n", "#HPR_INSTR GO()", [plugin]);
        host.Engine.Language = "en";

        LinkerTestKit.Start(host);

        Assert.Contains("{\"a\":1}", LinkerTestKit.Output(host.Engine));
        Assert.Contains(Damaged, host.Engine.FaultException!.Message);
        Assert.Contains("alice.text", host.Engine.FaultException.Message);
    }

    private static readonly string[] Names = ["a", "b", "", "0", "-", "01", "a/b", "m~n", "~1", "\u65E5", "<&", "\"q\\"];
    private static readonly string[] Words = ["", "12", "-3", "x", "1.9", "-1.9", "\u65E5\u672C", "<&>'+", "a\"b\\c\nd"];
    private static readonly string[] Strangers = ["a", "0", "1", "2", "5", "-", "00", "01", "zz", ""];

    [Fact]
    public void RandomTrees_AreAnsweredAsASimpleModelAnswers()
    {
        var random = new Random(20261226);
        int faults = 0;
        for (int round = 0; round < 250; round++)
        {
            JsonNode? tree = Tree(random, 0);
            string json = Written(tree);
            string[] steps = Pointer(random, tree);
            string path = string.Concat(steps.Select(s => "/" + s.Replace("~", "~0").Replace("/", "~1")));
            bool found = Resolve(tree, steps, out JsonNode? at);
            long index = random.Next(-1, 5);
            string context = $"round {round}: {json} at '{path}'";

            (long, long, string, long, string) expected = (
                !found ? 0 : Kind(at),
                found ? Whole(at) : Otherwise,
                !found || at is null ? "?" : at.GetValueKind() == JsonValueKind.String ? at.GetValue<string>() : Written(at),
                found ? at switch { JsonArray items => items.Count, JsonObject members => members.Count, _ => 0 } : 0,
                found && at is JsonObject named && index >= 0 && index < named.Count ? named.ElementAt((int)index).Key : "");
            (long, long, string, long, string) actual = (
                Number("TYPE", json, path),
                Number("GET", json, path),
                Text("GETS", json, path),
                Number("COUNT", json, path),
                Text("KEY", json, path, i: index));
            Assert.True(expected == actual, $"{context}: expected {expected}, got {actual}");

            string word = Words[random.Next(Words.Length)];
            JsonNode? subtree = Tree(random, 2);
            foreach ((string entry, JsonNode? value, string given) in new[]
            {
                ("SET", (JsonNode?)JsonValue.Create(word), word),
                ("PUT", subtree, Written(subtree)),
            })
            {
                string? wanted = Set(tree, steps, value);
                if (wanted is not null)
                {
                    Assert.Equal(wanted, Text(entry, json, path, given));
                }
                else if (faults++ < 40)
                {
                    Assert.Equal(NoPlace(path), Fault(entry, json, path, given));
                }
            }

            Assert.Equal(Remove(tree, steps), Text("REMOVE", json, path));
        }

        Assert.True(faults > 0);
    }

    private static string Written(JsonNode? node) => node?.ToJsonString(Relaxed) ?? "null";

    private static JsonNode? Tree(Random random, int depth)
    {
        int choice = random.Next(depth == 0 ? 8 : 0, depth > 2 ? 8 : 14);
        if (choice >= 11)
        {
            var members = new JsonObject();
            for (int i = random.Next(5); i > 0; i--)
            {
                members[Names[random.Next(Names.Length)]] = Tree(random, depth + 1);
            }

            return members;
        }

        if (choice >= 8)
        {
            return new JsonArray([.. Enumerable.Range(0, random.Next(5)).Select(_ => Tree(random, depth + 1))]);
        }

        return choice switch
        {
            0 => null,
            1 => JsonValue.Create(random.Next(2) == 0),
            2 => JsonValue.Create(random.Next(-100, 100)),
            3 => JsonValue.Create(random.Next(2) == 0 ? long.MinValue : long.MaxValue),
            _ => JsonValue.Create(Words[random.Next(Words.Length)]),
        };
    }

    private static string[] Pointer(Random random, JsonNode? tree)
    {
        var steps = new List<string>();
        JsonNode? at = tree;
        for (int length = random.Next(5); steps.Count < length;)
        {
            bool known = random.Next(4) > 0;
            string step = at switch
            {
                JsonObject members when known && members.Count > 0 => members.ElementAt(random.Next(members.Count)).Key,
                JsonArray items when known && items.Count > 0 => random.Next(items.Count).ToString(CultureInfo.InvariantCulture),
                _ => Strangers[random.Next(Strangers.Length)],
            };
            steps.Add(step);
            at = Child(at, step);
        }

        return [.. steps];
    }

    private static int IndexOf(string step, int count) =>
        int.TryParse(step, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
        && index.ToString(CultureInfo.InvariantCulture) == step
        && index < count
            ? index
            : -1;

    private static JsonNode? Child(JsonNode? parent, string step) => parent switch
    {
        JsonObject members => members[step],
        JsonArray items when IndexOf(step, items.Count) is >= 0 and var index => items[index],
        _ => null,
    };

    private static bool Resolve(JsonNode? tree, string[] steps, out JsonNode? at)
    {
        at = tree;
        foreach (string step in steps)
        {
            bool there = at switch
            {
                JsonObject members => members.ContainsKey(step),
                JsonArray items => IndexOf(step, items.Count) >= 0,
                _ => false,
            };
            if (!there)
            {
                return false;
            }

            at = Child(at, step);
        }

        return true;
    }

    private static long Kind(JsonNode? node) => node?.GetValueKind() switch
    {
        null => 1,
        JsonValueKind.True or JsonValueKind.False => 2,
        JsonValueKind.Number => 3,
        JsonValueKind.String => 4,
        JsonValueKind.Array => 5,
        _ => 6,
    };

    private static long Whole(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number => long.Parse(node.ToJsonString(), CultureInfo.InvariantCulture),
        JsonValueKind.String when decimal.TryParse(
            node.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number) =>
            (long)decimal.Truncate(number),
        _ => Otherwise,
    };

    private static bool Place(JsonNode? parent, string step, JsonNode? value)
    {
        switch (parent)
        {
            case JsonObject members:
                members[step] = value;
                return true;

            case JsonArray items when step == "-" || step == items.Count.ToString(CultureInfo.InvariantCulture):
                items.Add(value);
                return true;

            case JsonArray items when IndexOf(step, items.Count) is >= 0 and var index:
                items[index] = value;
                return true;

            default:
                return false;
        }
    }

    private static string? Set(JsonNode? tree, string[] steps, JsonNode? value)
    {
        value = value?.DeepClone();
        if (steps.Length == 0)
        {
            return Written(value);
        }

        JsonNode? root = tree?.DeepClone();
        JsonNode? at = root;
        for (int i = 0; i < steps.Length - 1; i++)
        {
            if (Child(at, steps[i]) is { } next)
            {
                at = next;
                continue;
            }

            JsonNode created = steps[i + 1] is "0" or "-" ? new JsonArray() : new JsonObject();
            if (!Place(at, steps[i], created))
            {
                return null;
            }

            at = created;
        }

        return Place(at, steps[^1], value) ? Written(root) : null;
    }

    private static string Remove(JsonNode? tree, string[] steps)
    {
        JsonNode? root = tree?.DeepClone();
        JsonNode? at = steps.SkipLast(1).Aggregate(root, Child);
        if (steps.Length > 0 && at is JsonObject members)
        {
            members.Remove(steps[^1]);
        }
        else if (steps.Length > 0 && at is JsonArray items && IndexOf(steps[^1], items.Count) is >= 0 and var index)
        {
            items.RemoveAt(index);
        }

        return Written(root);
    }
}
