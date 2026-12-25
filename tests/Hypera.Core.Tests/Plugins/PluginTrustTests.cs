using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginTrustTests : IDisposable
{
    private static readonly HepPqcKeyPair Root = HepPqcSigner.GenerateKeyPair();
    private static readonly HepPqcKeyPair OtherRoot = HepPqcSigner.GenerateKeyPair();
    private static readonly HepPqcKeyPair Alice = HepPqcSigner.GenerateKeyPair();
    private static readonly HepPqcKeyPair Bob = HepPqcSigner.GenerateKeyPair();

    private readonly LinkerTestKit _kit = new();
    private readonly PluginTestDirectory _dir = new();

    public void Dispose()
    {
        _kit.Dispose();
        _dir.Dispose();
    }

    private PluginPackage Folder(string id, string text = "hello") => _kit.Plugin(id, $"@RUN\nPRINTL {text}\n", ["FADE()=RUN"]);

    private static PluginPackage Reopened(byte[] hpx)
    {
        PluginLoadResult loaded = PluginPackage.Open(new MemoryStream(hpx), "p.hpx");
        Assert.True(loaded.Package is not null, string.Join("\n", loaded.Problems.Select(p => p.ToString())));
        return loaded.Package;
    }

    private PluginPackage Signed(string id, HepPqcKeyPair key, string text = "hello") =>
        Reopened(PluginPackageWriter.ToSignedBytes(Folder(id, text), PluginSigner.FromKey(key)));

    [Theory]
    [InlineData(HepPqcBackend.Auto)]
    [InlineData(HepPqcBackend.BouncyCastle)]
    public void ASignedFile_ProvesItsSigner_AndRunsTheSameCode(HepPqcBackend backend)
    {
        PluginPackage folder = Folder("alice.fade");
        var signer = new PluginSigner(
            Alice.ExportSubjectPublicKeyInfo(), (message, context) => HepPqcSigner.Sign(message, Alice.PrivateKey, context, backend));

        byte[] first = PluginPackageWriter.ToSignedBytes(folder, signer);
        PluginPackage signed = Reopened(first);
        PluginPackage again = Reopened(PluginPackageWriter.ToSignedBytes(signed, PluginSigner.FromKey(Alice)));
        PluginPackage unsigned = Reopened(PluginPackageWriter.ToBytes(signed));

        Assert.Equal(new PluginSignature(Alice.KeyId, HepSignatureAlgorithm.MlDsa87), signed.Signature);
        Assert.True(Reopened(first).VerifySignature(Alice.PublicKey));
        Assert.True(Reopened(first).VerifySignature(Alice.PublicKey, HepPqcBackend.BouncyCastle));
        Assert.True(Reopened(first).VerifySignature(Alice.ExportSubjectPublicKeyInfo()));
        Assert.False(signed.VerifySignature(Bob.PublicKey));
        Assert.False(signed.VerifySignature([1, 2, 3]));
        Assert.Equal(folder.Fingerprint, signed.Fingerprint);
        Assert.Null(unsigned.Signature);
        Assert.False(unsigned.VerifySignature(Alice.PublicKey));
        Assert.Equal((null, false), (folder.Signature, folder.VerifySignature(Alice.PublicKey)));
        Assert.Equal(128, folder.PackageDigest.Length);
        Assert.Equal([folder.PackageDigest], new[] { signed, again, unsigned }.Select(p => p.PackageDigest).Distinct());
        Assert.NotEqual(folder.PackageDigest, Folder("alice.fade", "other").PackageDigest);
    }

    [Fact]
    public void ARevokedPackage_StaysRevoked_HoweverItIsPacked()
    {
        PluginPackage signed = Signed("alice.fade", Alice);
        byte[] hpx = PluginPackageWriter.ToBytes(signed);
        int trailer = (int)BitConverter.ToUInt64(hpx, 72);
        using var other = new MemoryStream();
        other.Write(hpx.AsSpan(0, trailer));
        new HepTrailerV2(HepHashAlgorithm.Sha384, HepSignatureAlgorithm.None, 0, SHA384.HashData(hpx.AsSpan(0, trailer))).WriteTo(other);
        PluginTrustBundle bundle = Bundle(new JsonObject { ["package"] = signed.PackageDigest, ["reason"] = "malicious" });

        PluginPackage[] copies =
        [
            signed, Reopened(other.ToArray()), Reopened(hpx), Folder("alice.fade"), Signed("alice.fade", OtherRoot),
        ];

        Assert.All(copies, copy => Assert.Equal(PluginTrustState.Revoked, bundle.Evaluate(copy).State));
    }

    [Fact]
    public void AnyChangedByte_IsNoticed()
    {
        byte[] hpx = PluginPackageWriter.ToSignedBytes(Folder("alice.fade"), PluginSigner.FromKey(Alice));
        int trailer = (int)BitConverter.ToUInt64(hpx, 72);
        int signature = hpx.Length - HepPqcSigner.MlDsa87SignatureBytes;
        bool isExhaustive = Environment.GetEnvironmentVariable("HYPERA_TEST_EVERY_BIT") == "1";
        (int At, int Bit)[] changes =
        [
            .. from at in Enumerable.Range(0, hpx.Length)
               from bit in Enumerable.Range(0, 8)
               where isExhaustive || (at < trailer ? at % 8 == bit : at < signature || (at - signature) % 499 == bit)
               select (at, bit),
        ];

        Parallel.ForEach(changes, change =>
        {
            byte[] changed = [.. hpx];
            changed[change.At] ^= (byte)(1 << change.Bit);
            PluginLoadResult loaded = PluginPackage.Open(new MemoryStream(changed), "p.hpx");
            Assert.False(loaded.Package?.VerifySignature(Alice.PublicKey) == true, change.ToString());
            Assert.True(loaded.Package is null || change.At >= trailer, change.ToString());
        });
        Assert.Null(PluginPackage.Open(new MemoryStream([.. hpx, 0]), "p.hpx").Package);
        Assert.True(Reopened(hpx).VerifySignature(Alice.PublicKey));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public void AChangedReservedField_IsNoticed_WithoutTheKeyOfTheAuthor(int field)
    {
        byte[] hpx = PluginPackageWriter.ToSignedBytes(Folder("alice.fade"), PluginSigner.FromKey(Alice));
        hpx[(int)BitConverter.ToUInt64(hpx, 72) + field] = 1;
        PluginPackage changed = Reopened(hpx);
        JsonObject named = Payload();
        named["authors"]![0]!["keys"]![0]!.AsObject().Remove("publicKey");
        JsonObject unknown = Payload();
        unknown["authors"]!.AsArray().RemoveAt(0);

        Assert.Equal("Tampered - HPX1302", Told(Bundle().Evaluate(changed)));
        Assert.Equal("Tampered - HPX1302", Told(Read(named).Evaluate(changed)));
        Assert.Equal("Tampered - HPX1302", Told(Read(unknown).Evaluate(changed)));
        Assert.Equal("Revoked - HPX1301", Told(Bundle(new JsonObject { ["key"] = Alice.KeyId, ["reason"] = "compromised" }).Evaluate(changed)));
    }

    [Fact]
    public void AChangedFile_SaysSo()
    {
        byte[] hpx = PluginPackageWriter.ToBytes(Folder("alice.fade"));
        hpx[HepHeaderV2.SizeInBytes + 20] ^= 1;

        Diagnostic problem = Assert.Single(PluginPackage.Open(new MemoryStream(hpx), "p.hpx").Problems);

        Assert.Equal(
            "The plugin cannot be read: the file is damaged, or it was changed after it was written",
            problem.FormatMessage(HyperaLocalizer.Default, "en"));
        Assert.Equal("HPX1102", problem.Code);
    }

    [Fact]
    public void ASignatureOfAnotherKey_IsNotWritten()
    {
        var mixedUp = new PluginSigner(Alice.PublicKey, (message, context) => HepPqcSigner.Sign(message, Bob.PrivateKey, context));

        Assert.Throws<CryptographicException>(() => PluginPackageWriter.ToSignedBytes(Folder("alice.fade"), mixedUp));
    }

    [Fact]
    public void PackSigned_WritesTheFile()
    {
        string source = PluginTestDirectory.Plugin(_dir.Root, "src", PluginTestDirectory.Manifest("alice.fade"));
        string target = Path.Combine(_dir.Root, "out.hpx");

        PluginLoadResult packed = PluginPackageWriter.PackSigned(source, target, PluginSigner.FromKey(Alice));

        Assert.Equal("", string.Join("\n", packed.Problems.Select(p => p.ToString())));
        Assert.True(PluginPackage.Open(target).Package!.VerifySignature(Alice.PublicKey));
        Assert.Equal(["out.hpx"], Directory.GetFiles(_dir.Root).Select(Path.GetFileName));
    }

    private static JsonObject Author(string id, string[] namespaces, params HepPqcKeyPair[] keys) => new()
    {
        ["id"] = id,
        ["name"] = id.ToUpperInvariant(),
        ["namespaces"] = new JsonArray([.. namespaces.Select(n => (JsonNode)n)]),
        ["keys"] = new JsonArray([.. keys.Select(k => (JsonNode)new JsonObject
        {
            ["keyId"] = k.KeyId,
            ["publicKey"] = Convert.ToBase64String(k.PublicKey),
        })]),
    };

    private static JsonObject Payload(params JsonObject[] revocations) => new()
    {
        ["format"] = 1,
        ["issuer"] = "tests",
        ["version"] = 7,
        ["issuedAt"] = "2027-01-01T00:00:00Z",
        ["refreshAfter"] = "2027-01-02T00:00:00Z",
        ["expiresAt"] = "2027-02-01T00:00:00Z",
        ["authors"] = new JsonArray(
            Author("alice", ["alice", "team"], Alice),
            Author("bob", ["bob", "team.bob"], Bob)),
        ["revocations"] = new JsonArray([.. revocations.Select(r => (JsonNode)r)]),
    };

    private static byte[] Document(string payload, params HepPqcKeyPair[] signers) => Document(payload, PluginTrustBundle.PayloadType, signers);

    private static byte[] Document(string payload, string type, HepPqcKeyPair[] signers, string context = "hypera-plugin-trust-v1")
    {
        byte[] body = Encoding.UTF8.GetBytes(payload);
        byte[] message = [.. Encoding.UTF8.GetBytes($"DSSEv1 {type.Length} {type} {body.Length} "), .. body];
        return Encoding.UTF8.GetBytes(new JsonObject
        {
            ["payloadType"] = type,
            ["payload"] = Convert.ToBase64String(body),
            ["signatures"] = new JsonArray([.. signers.Select(s => (JsonNode)new JsonObject
            {
                ["keyid"] = s.KeyId,
                ["sig"] = Convert.ToBase64String(HepPqcSigner.Sign(message, s.PrivateKey, Encoding.UTF8.GetBytes(context))),
            })]),
        }.ToJsonString());
    }

    private static PluginTrustBundle Bundle(params JsonObject[] revocations) => Read(Payload(revocations));

    private static PluginTrustBundle Read(JsonObject payload)
    {
        PluginTrustLoadResult loaded = PluginTrustBundle.Open(Document(payload.ToJsonString(), Root), [Root.PublicKey]);
        Assert.True(loaded.Bundle is not null, loaded.Problem?.Message);
        return loaded.Bundle;
    }

    private static string Told(PluginTrust trust)
    {
        if (trust.Reason is { } reason)
        {
            Assert.Equal(reason.Message, reason.FormatMessage(HyperaLocalizer.Default, "en"));
        }

        return $"{trust.State} {trust.Author?.Id ?? "-"} {trust.Reason?.Code ?? "-"}";
    }

    [Fact]
    public void Evaluate_TellsWhoSigned_AndWhetherTheyMay()
    {
        PluginTrustBundle bundle = Bundle();

        Assert.Equal("Verified alice -", Told(bundle.Evaluate(Signed("alice", Alice))));
        Assert.Equal("Verified alice -", Told(bundle.Evaluate(Signed("alice.fade", Alice))));
        Assert.Equal("Verified alice -", Told(bundle.Evaluate(Signed("team.fade", Alice))));
        Assert.Equal("Verified bob -", Told(bundle.Evaluate(Signed("team.bob.fade", Bob))));
        Assert.Equal("UntrustedKey alice HPX1303", Told(bundle.Evaluate(Signed("team.bob.fade", Alice))));
        Assert.Equal("UntrustedKey bob HPX1303", Told(bundle.Evaluate(Signed("alice.fade", Bob))));
        Assert.Equal("UntrustedKey alice HPX1303", Told(bundle.Evaluate(Signed("alicex.fade", Alice))));
        Assert.Equal("UntrustedKey - HPX1303", Told(bundle.Evaluate(Signed("alice.fade", OtherRoot))));
        Assert.Equal("Unsigned - HPX1304", Told(bundle.Evaluate(Folder("alice.fade"))));
        Assert.Equal(["alice", "bob", null], new[] { "team.x.y", "team.bob", "nobody.x" }.Select(id => bundle.AuthorOf(id)?.Id));
    }

    [Fact]
    public void Evaluate_NoticesAFileThatWasChangedAndPackedAgain()
    {
        byte[] honest = PluginPackageWriter.ToSignedBytes(Folder("alice.fade"), PluginSigner.FromKey(Alice));
        byte[] forged = PluginPackageWriter.ToSignedBytes(Folder("alice.fade", "evil"), PluginSigner.FromKey(Bob));
        byte[] aliceTrailer = honest[^(HepPqcSigner.MlDsa87SignatureBytes + 4 + 128 + 2)..];
        aliceTrailer.CopyTo(forged, forged.Length - aliceTrailer.Length);

        Assert.Equal("Tampered - HPX1302", Told(Bundle().Evaluate(Reopened(forged))));
    }

    [Fact]
    public void Evaluate_RevokesAPackage_ACopyOfItsCode_AndAKeyExceptForKnownPackages()
    {
        PluginPackage bad = Signed("alice.fade", Alice, "bad");
        PluginPackage good = Signed("alice.fade", Alice, "good");
        JsonObject Revoked(string kind, string value) => new()
        {
            [kind] = value, ["reason"] = "malicious", ["revokedAt"] = "2027-01-01T00:00:00Z", ["note"] = "Steals saves.", ["replacedBy"] = "bob.fade",
        };

        PluginTrust package = Bundle(Revoked("package", bad.PackageDigest!)).Evaluate(bad);
        Assert.Equal("Revoked - HPX1301", Told(package));
        Assert.Equal("'alice.fade' was revoked, so it must not run: Steals saves.", package.Reason!.Value.Message);
        Assert.Equal(
            new PluginRevocation(PluginRevocationKind.Package, bad.PackageDigest!, "malicious")
            {
                Note = "Steals saves.", ReplacedBy = "bob.fade", RevokedAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            package.Revocation);

        PluginTrustBundle code = Bundle(Revoked("code", bad.Fingerprint));
        Assert.Equal(PluginTrustState.Revoked, code.Evaluate(Folder("alice.fade", "bad")).State);
        Assert.Equal(PluginTrustState.Revoked, code.Evaluate(Signed("nobody.x", OtherRoot, "bad")).State);
        Assert.Equal(PluginTrustState.Verified, code.Evaluate(good).State);

        JsonObject key = Revoked("key", Alice.KeyId);
        Assert.Equal("The key that signed 'alice.fade' was revoked, so it must not run: Steals saves.", Bundle(key).Evaluate(good).Reason!.Value.Message);
        key = Revoked("key", Alice.KeyId);
        key["except"] = new JsonArray(good.PackageDigest!);
        Assert.Equal("Verified alice -", Told(Bundle(key).Evaluate(good)));
        key = Revoked("key", Alice.KeyId);
        key["except"] = new JsonArray(good.PackageDigest!);
        Assert.Equal(PluginTrustState.Revoked, Bundle(key).Evaluate(bad).State);
    }

    [Fact]
    public void Evaluate_AsksForAKeyThatTheDocumentOnlyNames()
    {
        JsonObject payload = Payload();
        ((JsonObject)payload["authors"]![0]!["keys"]![0]!).Remove("publicKey");
        PluginTrustBundle bundle = Read(payload);
        PluginPackage package = Signed("alice.fade", Alice);

        Assert.Equal("Unverifiable - HPX1305", Told(bundle.Evaluate(package)));
        Assert.Equal("Unverifiable - HPX1305", Told(bundle.WithPublicKey(Bob.PublicKey).Evaluate(package)));
        Assert.All([[], [1, 2, 3], new byte[2593], OtherRoot.PublicKey], junk => Assert.Same(bundle, bundle.WithPublicKey(junk)));
        Assert.Equal("Verified alice -", Told(bundle.WithPublicKey(Alice.PublicKey).Evaluate(package)));
        Assert.Equal("Unverifiable - HPX1305", Told(PluginTrust.WithoutTrustData(package)));
        Assert.Equal("Unsigned - HPX1304", Told(PluginTrust.WithoutTrustData(Folder("alice.fade"))));
    }

    [Theory]
    [InlineData("\"format\":1", "\"format\":2", "HPX1313")]
    [InlineData("\"version\":7", "\"version\":0", "HPX1310")]
    [InlineData("\"version\":7", "\"version\":7,\"version\":8", "HPX1310")]
    [InlineData("\"issuer\":\"tests\",", "", "HPX1310")]
    [InlineData("2027-02-01T00:00:00Z", "2026-02-01T00:00:00Z", "HPX1310")]
    [InlineData("2027-02-01T00:00:00Z", "2027-02-01", "HPX1310")]
    [InlineData("\"team.bob\"", "\"team\"", "HPX1310")]
    [InlineData("\"team.bob\"", "\"Team.bob\"", "HPX1310")]
    [InlineData("\"revocations\":[]", "\"revocations\":[{\"code\":\"12\",\"reason\":\"x\"}]", "HPX1310")]
    [InlineData("\"revocations\":[]", "\"revocations\":[{\"versions\":\"<2\",\"reason\":\"x\"}]", "HPX1310")]
    [InlineData("\"revocations\":[]", "\"revocations\":{}", "HPX1310")]
    [InlineData("\"revocations\":[]", "\"revocations\":[{\"code\":\"CODE\",\"reason\":\"x\"}]", null)]
    [InlineData("\"revocations\":[]", "\"revocations\":[{\"code\":\"CODE\",\"key\":\"KEY\",\"reason\":\"x\"}]", "HPX1310")]
    [InlineData("\"revocations\":[]", "\"revocations\":[{\"code\":\"CODE\",\"except\":[],\"reason\":\"x\"}]", "HPX1310")]
    [InlineData("\"format\":1", "\"later\":{\"a\":1},\"format\":1", null)]
    public void ADocumentThatBreaksTheFormat_IsRefused(string text, string changed, string? code)
    {
        string payload = Payload().ToJsonString();
        changed = changed.Replace("CODE", new string('a', 64), StringComparison.Ordinal).Replace("KEY", new string('a', 128), StringComparison.Ordinal);
        Assert.Contains(text, payload, StringComparison.Ordinal);

        PluginTrustLoadResult loaded = PluginTrustBundle.Open(
            Document(payload.Replace(text, changed, StringComparison.Ordinal), Root), [Root.PublicKey]);

        Assert.Equal((code, code is null), (loaded.Problem?.Code, loaded.Bundle is not null));
    }

    [Fact]
    public void ADocumentWithAWrongOrRepeatedKey_IsRefused()
    {
        string payload = Payload().ToJsonString();
        string swapped = payload.Replace(Alice.KeyId, OtherRoot.KeyId, StringComparison.Ordinal);
        string repeated = payload.Replace(Alice.KeyId, Bob.KeyId, StringComparison.Ordinal)
            .Replace(Convert.ToBase64String(Alice.PublicKey), Convert.ToBase64String(Bob.PublicKey), StringComparison.Ordinal);

        foreach (string wrong in new[] { swapped, repeated })
        {
            Diagnostic problem = PluginTrustBundle.Open(Document(wrong, Root), [Root.PublicKey]).Problem!.Value;
            Assert.Equal("HPX1310", problem.Code);
            Assert.Matches(@"'authors\[\d\]\.keys\[0\]\.\w+' is missing or not valid", problem.Message);
        }
    }

    [Fact]
    public void ADocument_NeedsOneSignatureOfAKeyTheHostTrusts()
    {
        string payload = Payload().ToJsonString();
        string? Problem(byte[] document, params HepPqcKeyPair[] roots) =>
            PluginTrustBundle.Open(document, [.. roots.Select(r => (ReadOnlyMemory<byte>)r.PublicKey)]).Problem?.Code;

        Assert.Null(Problem(Document(payload, Root), Root));
        Assert.Null(Problem(Document(payload, Root, OtherRoot), OtherRoot));
        Assert.Null(Problem(Document(payload, OtherRoot), Root, OtherRoot));
        Assert.Equal("HPX1311", Problem(Document(payload, OtherRoot), Root));
        Assert.Equal("HPX1311", Problem(Document(payload), Root));
        Assert.Equal("HPX1311", Problem(Document(payload, Root)));
        Assert.Equal("HPX1311", Problem(Document(payload, PluginTrustBundle.PayloadType, [Root], context: "hypera-hep-v2"), Root));
        Assert.Equal("HPX1310", Problem(Document(payload, "application/json", [Root]), Root));
        Assert.Equal("HPX1310", Problem([1, 2, 3], Root));
        string document = Encoding.UTF8.GetString(Document(payload, Root));
        string changed = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.Replace("\"version\":7", "\"version\":8", StringComparison.Ordinal)));
        Assert.Equal("HPX1311", Problem(Encoding.UTF8.GetBytes(document.Replace(
            Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)), changed, StringComparison.Ordinal)), Root));
    }

    [Theory]
    [InlineData(6, "tests", null, "HPX1312")]
    [InlineData(7, "tests", "x", "HPX1312")]
    [InlineData(7, "tests", null, null)]
    [InlineData(8, "tests", "x", null)]
    [InlineData(8, "others", null, "HPX1314")]
    public void ADocument_CannotTakeAHostBack(int version, string issuer, string? extra, string? code)
    {
        PluginTrustMark newest = Bundle().Mark;
        JsonObject payload = Payload();
        payload["version"] = version;
        payload["issuer"] = issuer;
        if (extra is not null)
        {
            payload["extra"] = extra;
        }

        PluginTrustLoadResult loaded = PluginTrustBundle.Open(Document(payload.ToJsonString(), Root), [Root.PublicKey], newest);

        Assert.Equal(code, loaded.Problem?.Code);
        Assert.Equal(code is null, loaded.Bundle is not null);
        Assert.Equal((7, "tests"), (newest.Version, newest.Issuer));
    }

    private static (string Contract, string Example) ReadContract()
    {
        string contract = File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "..", "docs", "plugin-trust-api-contract.md"))
            .Replace("\r", "", StringComparison.Ordinal);
        const string marker = "<!-- PluginTrustTests runs this example. -->";
        return (contract, contract[contract.IndexOf(marker, StringComparison.Ordinal)..].Split("```json")[1].Split("```")[0]);
    }

    [Fact]
    public void EveryMemberOfTheContract_IsNeeded_UnlessItSaysOptional()
    {
        (string contract, string example) = ReadContract();
        example = example.Replace("KEY-ID-1", Alice.KeyId, StringComparison.Ordinal)
            .Replace("PUBLIC-KEY-1", Convert.ToBase64String(Alice.PublicKey), StringComparison.Ordinal)
            .Replace("KEY-ID-2", Bob.KeyId, StringComparison.Ordinal)
            .Replace("CODE-FINGERPRINT", new string('a', 64), StringComparison.Ordinal);
        example = Regex.Replace(example, "[A-Z-]+-DIGEST", new string('b', 128));
        string table = contract[contract.IndexOf("| Member | Meaning |", StringComparison.Ordinal)..].Split("\n\n")[0];
        Dictionary<string, bool> isOptional = table.Split('\n')[2..]
            .Select(static row => row.Split('|'))
            .SelectMany(static row => Regex.Matches(row[1], "`([^`]+)`").Select(m => (Member: m.Groups[1].Value, IsOptional: row[2].TrimStart().StartsWith("Optional", StringComparison.Ordinal))))
            .ToDictionary(static m => m.Member, static m => m.IsOptional);
        static IEnumerable<string> MembersOf(JsonNode? node, string path) => node switch
        {
            JsonObject members => members.SelectMany(m => MembersOf(m.Value, $"{path}/{m.Key}").Prepend($"{path}/{m.Key}")),
            JsonArray items => items.SelectMany((item, i) => MembersOf(item, $"{path}/{i}")),
            _ => [],
        };
        bool Opens(string member, bool isNull)
        {
            JsonNode payload = JsonNode.Parse(example)!;
            string[] steps = member.Split('/')[1..];
            JsonNode parent = steps[..^1].Aggregate(payload, static (at, step) => int.TryParse(step, out int i) ? at[i]! : at[step]!);
            parent.AsObject().Remove(steps[^1]);
            if (isNull)
            {
                parent[steps[^1]] = null;
            }

            return PluginTrustBundle.Open(Document(payload.ToJsonString(), Root), [Root.PublicKey]).Bundle is not null;
        }

        string[] members = [.. MembersOf(JsonNode.Parse(example), "").Where(static m => !m.StartsWith("/log/", StringComparison.Ordinal))];
        var seen = new HashSet<string>();
        foreach (string member in members)
        {
            string name = Regex.Replace(member[1..], "/[0-9]+", "[]").Replace('/', '.');
            bool isContainer = isOptional.Keys.Any(k => k.StartsWith(name + "[]", StringComparison.Ordinal));
            Assert.True(isContainer || isOptional.ContainsKey(name), $"The contract does not describe {name}.");
            seen.Add(name);
            Assert.True(isOptional.GetValueOrDefault(name) == Opens(member, isNull: false), $"{member} left out");
            Assert.True(name == "log" == Opens(member, isNull: true), $"{member} is null");
        }

        Assert.Empty(isOptional.Keys.Except(seen));
    }

    [Fact]
    public void TheExampleOfTheContract_IsATrustDocument()
    {
        (string contract, string example) = ReadContract();
        PluginPackage bad = Signed("team.fade", Alice, "bad");
        PluginPackage good = Signed("alice.old-one", Bob, "good");
        PluginPackage moved = Signed("carol.dialog", Alice, "moved");
        foreach ((string name, string value) in new[]
        {
            ("PUBLIC-KEY-1", Convert.ToBase64String(Alice.PublicKey)), ("KEY-ID-1", Alice.KeyId), ("KEY-ID-2", Bob.KeyId),
            ("PACKAGE-DIGEST", bad.PackageDigest!), ("CODE-FINGERPRINT", bad.Fingerprint), ("KNOWN-GOOD-DIGEST", good.PackageDigest!),
            ("TRANSFERRED-DIGEST", moved.PackageDigest),
        })
        {
            Assert.Contains($"\"{name}\"", example, StringComparison.Ordinal);
            example = example.Replace($"\"{name}\"", $"\"{value}\"", StringComparison.Ordinal);
        }

        PluginTrustLoadResult loaded = PluginTrustBundle.Open(Document(example, Root), [Root.PublicKey]);

        Assert.True(loaded.Bundle is not null, loaded.Problem?.Message);
        Assert.Equal((42, 3), (loaded.Bundle.Mark.Version, loaded.Bundle.Revocations.Count()));
        Assert.Equal("Verified alice -", Told(loaded.Bundle.Evaluate(Signed("alice.dialog", Alice))));
        Assert.Equal("Verified alice -", Told(loaded.Bundle.Evaluate(moved)));
        Assert.Equal("'team.fade' was revoked, so it must not run: malicious", loaded.Bundle.Evaluate(bad).Reason!.Value.Message);
        Assert.Equal("Unverifiable - HPX1305", Told(loaded.Bundle.Evaluate(good)));
        Assert.Equal("Verified alice -", Told(loaded.Bundle.WithPublicKey(Bob.PublicKey).Evaluate(good)));
        Assert.Equal(PluginTrustState.Revoked, loaded.Bundle.Evaluate(Signed("alice.other", Bob)).State);
        foreach (Match file in Regex.Matches(contract, @"`(PluginTrustBundle|PluginPackage|PluginManifest|BindingReport|PluginPolicy)\.(\w+)"))
        {
            Assert.NotEmpty(typeof(PluginPackage).Assembly.GetType("Hypera.Plugins." + file.Groups[1].Value)!.GetMember(file.Groups[2].Value));
        }
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    [Fact]
    public void AFile_CanBeCheckedWithTheLayoutOfTheContract()
    {
        byte[] hpx = PluginPackageWriter.ToSignedBytes(Folder("alice.fade"), PluginSigner.FromKey(Alice));
        PluginPackage package = Reopened(hpx);
        int trailer = (int)BitConverter.ToUInt64(hpx, 72);
        byte[] digest = SHA512.HashData(hpx.AsSpan(0, trailer));
        byte[] message = [.. "hypera-hep-v2-sig"u8, .. hpx.AsSpan(0, 80), 1, .. digest];
        static byte[] Part(byte[] bytes) => [.. BitConverter.GetBytes((long)bytes.Length), .. bytes];

        Assert.Equal("HEPK", Encoding.ASCII.GetString(hpx, 0, 4));
        Assert.Equal((2, 80), (BitConverter.ToUInt16(hpx, 4), BitConverter.ToUInt16(hpx, 6)));
        Assert.Equal("HEPT", Encoding.ASCII.GetString(hpx, trailer, 4));
        Assert.Equal([1, 1, 0, 0, 64, 0], hpx[(trailer + 4)..(trailer + 10)]);
        Assert.Equal(digest, hpx[(trailer + 10)..(trailer + 74)]);
        Assert.Equal(128, BitConverter.ToUInt16(hpx, trailer + 74));
        Assert.Equal(Alice.KeyId, Encoding.ASCII.GetString(hpx, trailer + 76, 128));
        Assert.Equal(4627, BitConverter.ToInt32(hpx, trailer + 204));
        Assert.Equal((hpx.Length, 162), (trailer + 208 + 4627, message.Length));
        Assert.True(HepPqcSigner.Verify(message, hpx.AsSpan(trailer + 208), Alice.PublicKey, "hypera-hep-v2"u8));
        Assert.Equal(
            Convert.ToHexStringLower(SHA512.HashData([.. "hypera-plugin-package-v1"u8, .. Part(package.ManifestBytes), .. Part(package.Bytecode)])),
            package.PackageDigest);
    }

    [Fact]
    public void OldTrustData_SaysThatItIsOld_AndKeepsWorking()
    {
        PluginTrustBundle bundle = Bundle();
        DateTimeOffset At(string day) => DateTimeOffset.Parse(day + "T00:00:00Z", CultureInfo.InvariantCulture);

        Assert.Equal((false, false), (bundle.NeedsRefresh(At("2027-01-01")), bundle.IsStale(At("2027-01-01"))));
        Assert.Equal((true, false), (bundle.NeedsRefresh(At("2027-01-02")), bundle.IsStale(At("2027-01-02"))));
        Assert.Equal((true, true), (bundle.NeedsRefresh(At("2029-01-01")), bundle.IsStale(At("2029-01-01"))));
        Assert.Equal(PluginTrustState.Verified, bundle.Evaluate(Signed("alice.fade", Alice)).State);
    }

    [Theory]
    [InlineData(false, "alice.fade nobody.x bob.folder", "bob.gone HPX1301")]
    [InlineData(true, "alice.fade", "bob.gone HPX1301|nobody.x HPX1303|bob.folder HPX1304")]
    public void Resolve_LeavesOutWhatMustNotRun(bool requireVerified, string kept, string leftOut)
    {
        string plugins = _dir.Sub("plugins");
        PluginPackage gone = Signed("bob.gone", Bob, "gone");
        void Write(string name, byte[] hpx) => File.WriteAllBytes(Path.Combine(plugins, name), hpx);
        Write("1.hpx", PluginPackageWriter.ToSignedBytes(Folder("alice.fade"), PluginSigner.FromKey(Alice)));
        Write("2.hpx", PluginPackageWriter.ToSignedBytes(gone, PluginSigner.FromKey(Bob)));
        Write("3.hpx", PluginPackageWriter.ToSignedBytes(Folder("nobody.x"), PluginSigner.FromKey(OtherRoot)));
        Write("4.hpx", PluginPackageWriter.ToBytes(Folder("bob.folder")));
        var settings = new PluginSettings([new("alice.fade", true), new("bob.gone", true), new("nobody.x", true), new("bob.folder", true)]);
        var policy = new PluginPolicy
        {
            Trust = Bundle(new JsonObject { ["package"] = gone.PackageDigest, ["reason"] = "malicious" }),
            RequireVerified = requireVerified,
        };

        PluginResolution result = PluginSelection.Resolve(PluginCatalog.Scan([PluginSource.FromDirectory(plugins)]).Plugins, settings, policy);

        Assert.Equal(kept, string.Join(" ", result.Plugins.Select(c => c.Package.Id)));
        Assert.Equal(leftOut, string.Join("|", result.LeftOut.Select(l => $"{l.Candidate.Package.Id} {l.Reason.Code}")));
        Assert.Equal(
            "Verified Revoked UntrustedKey Unsigned",
            string.Join(" ", new[] { "alice.fade", "bob.gone", "nobody.x", "bob.folder" }.Select(id => result.Trust[id].State)));
        Assert.Equal(
            "Unverifiable Unverifiable Unsigned",
            string.Join(" ", new[] { "alice.fade", "nobody.x", "bob.folder" }.Select(id => PluginSelection.Resolve(
                PluginCatalog.Scan([PluginSource.FromDirectory(plugins)]).Plugins, settings).Trust[id].State)));
    }

    private PluginPackage Reaching(string id, string fields, HepPqcKeyPair? key = null)
    {
        PluginPackage folder = _kit.Plugin(id, "@RUN\n", ["FADE()=RUN"], fields: fields);
        return key is null ? folder : Reopened(PluginPackageWriter.ToSignedBytes(folder, PluginSigner.FromKey(key)));
    }

    [Fact]
    public void ForeignIds_NameWhatAPluginTakesFromOthers_UnlessItsSignerOwnsIt()
    {
        const string state = "\"state\":\"alice.dialog\"";
        const string replaces = "\"replaces\":{\"alice.dialog\":\"1.0\"},\"state\":\"SELF\"";
        PluginTrustBundle bundle = Bundle();
        string Of(PluginPackage package) => string.Join(" ", bundle.Evaluate(package).ForeignIds);

        Assert.Equal("", Of(Signed("alice.fade", Alice)));
        Assert.Equal("", Of(Reaching("alice.patch", state, Alice)));
        Assert.Equal("alice.dialog", Of(Reaching("alice.evil", state)));
        Assert.Equal("alice.dialog", Of(Reaching("alice.evil", state, Bob)));
        Assert.Equal("alice.dialog", Of(Reaching("bob.patch", state, Bob)));
        Assert.Equal("alice.dialog", Of(Reaching("bob.better", replaces.Replace("SELF", "bob.better", StringComparison.Ordinal), Bob)));
        Assert.Equal("carol.x", Of(Reaching("bob.better", "\"state\":\"carol.x\"", Bob)));
        Assert.Equal("alice.dialog", string.Join(" ", PluginTrust.WithoutTrustData(Reaching("alice.patch", state, Alice)).ForeignIds));
    }

    private sealed class Judge(PluginTrustState state) : IPluginTrustProvider
    {
        public PluginTrust Evaluate(PluginPackage package) => new(state);
    }

    [Theory]
    [InlineData(PluginTrustState.Revoked, false, "HPX1301")]
    [InlineData(PluginTrustState.Tampered, false, "HPX1302")]
    [InlineData(PluginTrustState.UntrustedKey, true, "HPX1303")]
    [InlineData(PluginTrustState.Unsigned, true, "HPX1304")]
    [InlineData(PluginTrustState.Unverifiable, true, "HPX1305")]
    [InlineData(PluginTrustState.Unsigned, false, null)]
    [InlineData(PluginTrustState.Verified, true, null)]
    public void AnotherSourceOfTrust_NeedNotExplainItself(PluginTrustState state, bool requireVerified, string? code)
    {
        var policy = new PluginPolicy { Trust = new Judge(state), RequireVerified = requireVerified };
        PluginPackage package = Reaching("bob.patch", "\"state\":\"alice.dialog\"");

        PluginResolution result = PluginSelection.Resolve([new(package, false)], PluginSettings.Empty, policy);

        Assert.Equal(code, result.LeftOut.SingleOrDefault()?.Reason.Code);
        Assert.Equal("alice.dialog", string.Join(" ", result.Trust["bob.patch"].ForeignIds));
    }

    [Theory]
    [InlineData(false, "2.0.0 -", "1.0.0 HPX1306", "1.0.0 -")]
    [InlineData(true, "- HPX1304", "1.0.0 HPX1306", "1.0.0 -")]
    public void ACopyThatNobodyVouchesFor_DoesNotHideAVerifiedOne(bool requireVerified, string withoutData, string withData, string oldAlone)
    {
        string plugins = _dir.Sub("copies");
        PluginPackage old = _kit.Plugin("alice.fade", "@RUN\nPRINTL old\n", ["FADE()=RUN"]);
        PluginPackage newer = _kit.Plugin("alice.fade", "@RUN\nPRINTL new\n", ["FADE()=RUN"], version: "2.0.0");
        File.WriteAllBytes(Path.Combine(plugins, "a.hpx"), PluginPackageWriter.ToSignedBytes(old, PluginSigner.FromKey(Alice)));
        string Chosen(PluginPolicy policy)
        {
            PluginResolution result = PluginSelection.Resolve(
                PluginCatalog.Scan([PluginSource.FromDirectory(plugins)]).Plugins, PluginSettings.Empty, policy);
            return $"{result.Plugins.SingleOrDefault()?.Package.Version.ToString() ?? "-"} "
                + $"{result.LeftOut.Select(l => l.Reason).Concat(result.Notes).Select(n => n.Code).SingleOrDefault() ?? "-"}";
        }

        PluginPolicy trusting = new() { Trust = Bundle(), RequireVerified = requireVerified };
        Assert.Equal(oldAlone, Chosen(trusting));
        File.WriteAllBytes(Path.Combine(plugins, "b.hpx"), PluginPackageWriter.ToBytes(newer));
        Assert.Equal(withData, Chosen(trusting));
        Assert.Equal(withoutData, Chosen(new() { RequireVerified = requireVerified }));

        File.WriteAllBytes(Path.Combine(plugins, "b.hpx"), PluginPackageWriter.ToSignedBytes(newer, PluginSigner.FromKey(Alice)));
        Assert.Equal("2.0.0 -", Chosen(trusting));
        Assert.Equal("1.0.0 HPX1306", Chosen(trusting with
        {
            Trust = Bundle(new JsonObject { ["package"] = newer.PackageDigest, ["reason"] = "vulnerable" }),
        }));
    }

    [Fact]
    public void ANamespaceThatMoved_KeepsTheOldPackagesOfItsFormerOwner()
    {
        PluginPackage old = Signed("alice.fade", Alice);
        JsonObject payload = Payload();
        payload["authors"] = new JsonArray(Author("alice", ["team"], Alice), Author("bob", ["bob", "alice"], Bob));
        payload["authors"]![0]!["transferred"] = new JsonArray(old.PackageDigest);
        PluginTrustBundle bundle = Read(payload);

        Assert.Equal("Verified alice -", Told(bundle.Evaluate(old)));
        Assert.Equal("UntrustedKey alice HPX1303", Told(bundle.Evaluate(Signed("alice.fade", Alice, "later"))));
        Assert.Equal("Verified bob -", Told(bundle.Evaluate(Signed("alice.fade", Bob, "later"))));
    }

    [Fact]
    public void AValueRevokedTwice_CountsOnce()
    {
        PluginPackage bad = Signed("alice.fade", Alice, "bad");

        PluginTrustBundle bundle = Bundle(
            new JsonObject { ["code"] = bad.Fingerprint, ["reason"] = "first" }, new JsonObject { ["code"] = bad.Fingerprint, ["reason"] = "second" });

        Assert.Equal("first", bundle.Evaluate(bad).Revocation!.Reason);
        Assert.Single(bundle.Revocations);
    }

    [Theory]
    [InlineData("alice\",\"name\":\"ALICE\"", "bob\",\"name\":\"ALICE\"", "HPX1310")]
    [InlineData("\"name\":\"ALICE\"", "\"name\":\"\\u202EECILA\"", "HPX1310")]
    [InlineData("\"name\":\"ALICE\"", "\"name\":\"A\\u2028B\"", "HPX1310")]
    [InlineData("\"name\":\"ALICE\"", "\"name\":\"\\uD83D\\uDC69\\u200D\\uD83D\\uDCBB\"", null)]
    public void AnAuthor_HasOneId_AndANameThatShowsWhatItSays(string text, string changed, string? code)
    {
        string payload = Payload().ToJsonString();
        Assert.Contains(text, payload, StringComparison.Ordinal);

        Assert.Equal(code, PluginTrustBundle.Open(
            Document(payload.Replace(text, changed, StringComparison.Ordinal), Root), [Root.PublicKey]).Problem?.Code);
    }

    private static string? ProblemWithSignatures(Func<JsonNode, IEnumerable<JsonNode?>> signatures)
    {
        JsonObject document = JsonNode.Parse(Document(Payload().ToJsonString(), Root))!.AsObject();
        JsonNode genuine = document["signatures"]![0]!.DeepClone();
        document["signatures"] = new JsonArray([.. signatures(genuine)]);
        return PluginTrustBundle.Open(Encoding.UTF8.GetBytes(document.ToJsonString()), [Root.PublicKey]).Problem?.Code;
    }

    [Theory]
    [InlineData("""{"keyid":"UNKNOWN","sig":"AA=="}""", null)]
    [InlineData("""{"keyid":"UNKNOWN","sig":"AA==","later":1}""", null)]
    [InlineData("""{"keyid":"ROOT","sig":"AA=="}""", "HPX1310")]
    [InlineData("""{"keyid":"ROOT","sig":"NOT_BASE64!!!"}""", "HPX1310")]
    [InlineData("""{"keyid":"UNKNOWN","sig":"NOT_BASE64!!!"}""", "HPX1310")]
    [InlineData("""{"keyid":"UNKNOWN","sig":"AA"}""", "HPX1310")]
    [InlineData("""{"keyid":"UNKNOWN","sig":null}""", "HPX1310")]
    [InlineData("""{"keyid":"UNKNOWN"}""", "HPX1310")]
    [InlineData("""{"keyid":"root","sig":"AA=="}""", "HPX1310")]
    [InlineData("""{"keyid":7,"sig":"AA=="}""", "HPX1310")]
    [InlineData("""{"sig":"AA=="}""", "HPX1310")]
    [InlineData("null", "HPX1310")]
    public void EverySignatureEntry_CountsForTheFormat_WhereverItStands(string entry, string? code)
    {
        entry = entry.Replace("ROOT", Root.KeyId, StringComparison.Ordinal).Replace("UNKNOWN", Bob.KeyId, StringComparison.Ordinal);

        Assert.Equal(code, ProblemWithSignatures(genuine => [genuine, JsonNode.Parse(entry)]));
        Assert.Equal(code, ProblemWithSignatures(genuine => [JsonNode.Parse(entry), genuine]));
    }

    [Fact]
    public void OneGoodSignature_IsEnough_AmongOnesOfOtherKeys()
    {
        static JsonNode Junk(int key) => new JsonObject { ["keyid"] = key.ToString("x128", CultureInfo.InvariantCulture), ["sig"] = "AA==" };
        IEnumerable<JsonNode> others = Enumerable.Range(1, PluginTrustBundle.MaxSignatures - 1).Select(Junk);
        JsonNode forged = new JsonObject
        {
            ["keyid"] = Root.KeyId,
            ["sig"] = Convert.ToBase64String(new byte[HepPqcSigner.MlDsa87SignatureBytes]),
        };

        Assert.Null(ProblemWithSignatures(genuine => [.. others, genuine]));
        Assert.Equal("HPX1310", ProblemWithSignatures(genuine => [Junk(0), .. others, genuine]));
        Assert.Equal("HPX1311", ProblemWithSignatures(_ => [forged]));
        Assert.ThrowsAny<Exception>(() => PluginTrustBundle.Open(new byte[4], [new byte[] { 1, 2, 3 }]));
    }

    [Fact]
    public void TheLinker_KeepsThePolicyByItself()
    {
        PluginPackage[] plugins = [Folder("nobody.x", "unsigned"), Signed("alice.fade", Alice, "signed")];
        const string header = "#HPR_INSTR FADE()\n";

        using HyperaGameHost open = Game("@MAIN\nFADE\n", header, plugins);
        using HyperaGameHost strict = Game("@MAIN\nFADE\n", header, plugins, policy: new PluginPolicy { Trust = Bundle(), RequireVerified = true });
        using HyperaGameHost blind = Game("@MAIN\nPRINTL {HPR_HASINSTR(\"FADE\")}\n", header, plugins, policy: new PluginPolicy { RequireVerified = true });

        Assert.Equal("unsigned\n", Run(open));
        Assert.Equal("signed\n", Run(strict));
        Assert.All(blind.Binding.Plugins, p => Assert.Equal(PluginBindingState.LeftOut, p.State));
    }
}
