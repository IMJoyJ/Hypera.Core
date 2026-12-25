# Plugin trust: API contract

This document is the contract between three parties: the engine (`Hypera.Core`, this repository), the hosts built on it, and a trust service that signs plugins and publishes who may sign what. The service lives in its own private repository. Nothing here depends on how it is built.

`Hypera.Core` holds the checking side only. It has no keys, no addresses and no code that issues trust data.

The words *must*, *must not* and *should* are requirements.

## 1. What it gives, and what it does not

A host that has the trust document can tell without a network:

- which author signed a `.hpx` file, and that the author may use its plugin id,
- that neither `plugin.json` nor `plugin.heb` nor their container changed since,
- whether the plugin, its code or its key was revoked.

It does not hide code, and it does not say that a plugin is good.

| Attack | What stops it |
|---|---|
| Changing `plugin.json` or `plugin.heb` | Digest and signature of the file |
| Publishing under somebody else's id | Namespaces in the trust document |
| Packing a revoked plugin again, signing it with another key, or taking its signature away | Revocation by package digest, which covers the content and not the container |
| Dropping an unsigned "version 99" next to a signed plugin | A verified copy is preferred to every other copy of the same id |
| Handing out an old trust document | Version mark that the host keeps |
| Holding back new trust documents | `expiresAt`: the host tells the user that its data is old |
| Mixing a new key list with an old revocation list | One document, one version, one signature |
| A stolen author key | Key revocation with a list of the packages that stay good |

**The limit.** A host that runs unsigned plugins can stop what it recognizes and nothing else. Whoever changes one line of a revoked plugin and gives it away unsigned has made a new, unknown, unsigned plugin. Only `PluginPolicy.RequireVerified` stops that.

## 2. Terms

| Term | Meaning |
|---|---|
| Raw public key | The 2,592 bytes of an ML-DSA-87 public key (FIPS 204) |
| `KeyId` | SHA-512 of the raw public key, 128 lowercase hexadecimal digits |
| Package digest | SHA-512 over the content of a plugin, see section 3. `PluginPackage.PackageDigest`. The same for a folder, an unsigned file and a signed file with the same content |
| Code fingerprint | SHA-256 over what runs, 64 digits. `PluginPackage.Fingerprint`. Name, version, author and relations to other plugins do not count. Only the engine computes it; treat it as opaque |
| Root key | The key that signs trust documents. A host gets its public half from its own configuration |
| Trust document | The signed list of authors, keys and revocations, see section 6 |

## 3. A signed package

A `.hpx` file is a `.hep` v2 container with exactly two entries, `plugin.json` and `plugin.heb`. The signature is in the trailer of the container. There is no third entry, because engine version 6.0 refuses a file that has one. Version 6.0 opens a signed file and does not look at the signature.

### Package digest

SHA-512 over these parts, one after the other. Lengths are 8 bytes, little-endian.

```
"hypera-plugin-package-v1"   24 bytes, ASCII
length of plugin.json, then its bytes
length of plugin.heb, then its bytes
```

Signing does not change it, so a submission and the published file have the same digest. Everything that names a package uses it: revocations, exceptions, the audit log, addresses.

> **Never identify a package by the hash of the whole file.** Signing is randomized, and the key id and the reserved field of the trailer are outside the signature. Two files with the same content can therefore differ, and a list of file hashes could be evaded by flipping one bit.

### Signature

The signed message is these 162 bytes:

| Offset | Bytes | Content |
|---:|---:|---|
| 0 | 17 | ASCII `hypera-hep-v2-sig` |
| 17 | 80 | The header of the container |
| 97 | 1 | `1`, for SHA-512 |
| 98 | 64 | SHA-512 over the file from its start to the trailer |

It is signed with pure ML-DSA-87 and the context string `hypera-hep-v2`.

A plugin signature is valid only when all of this holds:

1. The digest in the trailer is SHA-512 and matches the file.
2. The signature algorithm is ML-DSA-87.
3. The reserved field of the trailer is 0.
4. The key id in the trailer is the `KeyId` of the key that is used for checking.
5. The signature fits the message, the context and that key.

`PluginPackage.VerifySignature(publicKey)` checks all five. Appendix A has the layout for a program that checks a file without the engine.

Writing a signed file:

```csharp
var signer = new PluginSigner(publicKey, (message, context) => keyService.Sign(message, context));
byte[] hpx = PluginPackageWriter.ToSignedBytes(package, signer);
```

The callback gets the message and the context and returns 4,627 bytes. The private key can therefore stay in an HSM or a key service. `ToSignedBytes` checks the result against the public key and throws when they do not belong together.

## 4. Authors and namespaces

A plugin id has parts with dots between them, such as `alice.dialog.voice`. It has at most 64 characters from `a` to `z`, `0` to `9`, `.` and `-`. No part is empty or starts or ends with `-`. The first part is not a device name of Windows (`con`, `nul`, `com1`), and the last is not `json`, `hpx`, `tmp` or `old`. A namespace follows the same rules. It is one or more whole parts from the start of an id.

| Namespace | Covers | Does not cover |
|---|---|---|
| `alice` | `alice`, `alice.dialog`, `alice.dialog.voice` | `alicex.dialog` |
| `team.bob` | `team.bob`, `team.bob.fade` | `team.anna.fade` |

1. A namespace belongs to one author. A trust document that names one twice is invalid as a whole.
2. The longest namespace that covers an id decides. When `team` belongs to Alice and `team.bob` to Bob, only Bob may sign `team.bob.fade`.
3. A signature of a listed key under an id of somebody else is `UntrustedKey`, never `Verified`.
4. When a namespace moves to another author, the digests of the packages that its former owner published go into `transferred` of that former owner. They stay `Verified`, and nothing new does.

The service must also:

- give out a namespace only after it has verified the person, and keep the proof,
- refuse names that look like an existing one (`a1ice`, `alice-official`) and names that belong to the platform,
- treat a transfer as two signed-off events, one by each side.

### Plugins that reach into the data of others

Two fields of `plugin.json` name another plugin on purpose: `state` (share its variables and saves) and `replaces` (stand in for it). Both are legitimate for patches and for replacing an abandoned plugin. The service should ask the owner of the named id, or record why it did not, before it signs such a plugin.

A host must not compare ids itself, because everybody can write any id into a file. `PluginTrust.ForeignIds` holds the ids that a plugin names in these two fields and that its **proven** signer does not own. For a plugin that is not `Verified` it holds every other id. A host should ask the player before it enables a plugin for which the list is not empty.

## 5. From submission to signature

1. The author packs the plugin and uploads the unsigned `.hpx`.
2. The service opens it with the same engine that players use: `PluginPackage.Open`. A file with an error is refused with the problems it returned.
3. The service checks what only it can know: the account owns the namespace, the version is new, the declared requirements exist, `state` and `replaces` are allowed, nothing in it is revoked.
4. People review what needs a person. The manifest shows what to look at: `wraps`, `state`, `replaces`, `requires`, instructions.
5. The service signs **the package it checked**: the `PluginPackage` from step 2 goes into `ToSignedBytes`. It must not compile or edit anything in between. The package digest before and after signing must be equal.
6. It writes the audit entry, then stores the file under its package digest. After that the file never changes.

### Endpoints

Paths are relative to a base address that the host configures. `v1` belongs to `format` 1 of the trust document, see section 6.

| Request | Who | Answer |
|---|---|---|
| `POST /v1/submissions` | author | `202` with the submission. Body: the `.hpx` bytes, at most 32 MiB. Needs `Idempotency-Key`; the same key and body give the same submission, the same key with another body gives `409` |
| `GET /v1/submissions/{submissionId}` | author | The submission |
| `GET /v1/packages/{packageDigest}` | everybody | The signed `.hpx`. Immutable |
| `GET /v1/keys/{keyId}` | everybody | The raw public key, 2,592 bytes. Immutable |
| `GET /v1/trust` | everybody | The trust document, with an `ETag` |
| `GET /v1/log?after={sequence}` | everybody | Up to 1,000 audit entries with a higher sequence, as JSON Lines |

Requests of an author carry `Authorization: Bearer`. How an author gets the token, and how operators revoke, add keys or grant namespaces, is up to the service. Its result shows in the audit log and in the trust document.

A submission:

```json
{
  "submissionId": "01JGZ6Y7C2",
  "state": "signed",
  "pluginId": "alice.dialog",
  "version": "1.4.0",
  "packageDigest": "…128 digits…",
  "codeFingerprint": "…64 digits…",
  "problems": []
}
```

`state` is `checking`, `in-review`, `rejected` or `signed`. `problems` holds objects with `code`, `severity`, `message`, `file`, `line` and `column`, as the engine reports them.

Errors are RFC 9457 `application/problem+json`. Their `code` is stable, their text is for people.

| Status | `code` | When |
|---|---|---|
| 400 | `not-a-plugin` | The engine cannot open the file. `problems` has the reasons |
| 401, 403 | `sign-in`, `not-your-namespace` | |
| 409 | `version-exists` | This id and version was signed with other content. One id and version is signed once |
| 409 | `idempotency-key-reused` | |
| 410 | `revoked` | `GET /v1/packages/…` of a revoked package |
| 413 | `too-large` | |
| 429 | `too-many-requests` | With `Retry-After` |

### Audit log

Every signature, revocation, namespace change and key change is one entry: one line of JSON in UTF-8, without a line break inside. Entries are never changed or removed.

```json
{"sequence":1842,"at":"2027-01-01T09:30:00Z","action":"sign","author":"alice","pluginId":"alice.dialog","version":"1.4.0","packageDigest":"…","codeFingerprint":"…","keyId":"…","by":"reviewer-7","previous":"…"}
```

| `action` | Members besides `sequence`, `at`, `action`, `author`, `by`, `previous` |
|---|---|
| `sign` | `pluginId`, `version`, `packageDigest`, `codeFingerprint`, `keyId` |
| `revoke` | One of `package`, `code`, `key`, and `reason`; for a key also `except` |
| `add-key`, `retire-key` | `keyId` |
| `grant-namespace`, `move-namespace` | `namespace`; for a move also `from` and `transferred` |

`previous` is the SHA-512, as 128 digits, of the bytes of the line before, without its line break. The first entry has 128 zeros. The trust document carries the newest sequence and the hash of that line, so a service cannot show two histories without somebody being able to prove it.

## 6. The trust document

### Envelope

The document is a [DSSE](https://github.com/secure-systems-lab/dsse/blob/master/envelope.md) envelope, UTF-8 without a byte order mark. Libraries for it exist in most languages, and it needs no canonical JSON.

```json
{
  "payloadType": "application/vnd.hypera.plugin-trust+json",
  "payload": "…Base64 of the payload…",
  "signatures": [{ "keyid": "…KeyId of the root key…", "sig": "…Base64…" }]
}
```

The signed message is `DSSEv1 40 application/vnd.hypera.plugin-trust+json N ` followed by the `N` bytes of the payload. `N` is a decimal number without leading zeros. It is signed with pure ML-DSA-87 and the context string `hypera-plugin-trust-v1`. The other context keeps a signature for a package from ever counting as one for a trust document.

This is stricter than DSSE itself: `keyid` is a `KeyId` and required, Base64 is the standard alphabet with padding, and there are at most 16 signatures and one per key. A reader refuses the document when any entry breaks these rules, also an entry of a key that it does not know.

A document is authentic when at least one signature is valid for a root key that the host trusts. Whether signatures of other keys are valid does not matter.

### Payload

<!-- PluginTrustTests runs this example. -->
```json
{
  "format": 1,
  "issuer": "example-plugins",
  "version": 42,
  "issuedAt": "2027-01-01T00:00:00Z",
  "refreshAfter": "2027-01-02T00:00:00Z",
  "expiresAt": "2027-02-01T00:00:00Z",
  "authors": [
    {
      "id": "alice",
      "name": "Alice",
      "namespaces": ["alice", "team"],
      "keys": [
        { "keyId": "KEY-ID-1", "publicKey": "PUBLIC-KEY-1" },
        { "keyId": "KEY-ID-2" }
      ],
      "transferred": ["TRANSFERRED-DIGEST"]
    }
  ],
  "revocations": [
    {
      "package": "PACKAGE-DIGEST",
      "reason": "malicious",
      "note": "Uploads save files.",
      "revokedAt": "2026-12-30T18:00:00Z",
      "replacedBy": "alice.dialog"
    },
    { "code": "CODE-FINGERPRINT", "reason": "malicious" },
    { "key": "KEY-ID-2", "reason": "compromised", "except": ["KNOWN-GOOD-DIGEST"] }
  ],
  "log": { "sequence": 1842, "hash": "LOG-HASH" }
}
```

| Member | Meaning |
|---|---|
| `format` | `1`. A reader that does not know the number refuses the document |
| `issuer` | Names this list. A host that uses several lists keeps them apart by it. It never changes |
| `version` | From 1, below 2^63. Every published document has a higher one than the document before |
| `issuedAt`, `refreshAfter`, `expiresAt` | UTC, always written as `yyyy-MM-ddTHH:mm:ssZ`, in this order in time |
| `authors[].id`, `authors[].name` | A stable id that occurs once, and the name that people see |
| `authors[].namespaces` | See section 4 |
| `authors[].keys[].keyId` | Every key whose signatures count, retired ones included. One key belongs to one author |
| `authors[].keys[].publicKey` | Optional, Base64 of the raw key. Without it a host asks for `/v1/keys/{keyId}` and passes the bytes to `WithPublicKey`. No trust in the transport is needed: the key id is the hash of the key, and bytes that fit no listed key are ignored |
| `authors[].transferred` | Optional. Digests of packages that stay valid although their id now belongs to somebody else |
| `revocations[].package`, `revocations[].code`, `revocations[].key` | Exactly one of the three: a package digest, a code fingerprint or a key id |
| `revocations[].reason` | `malicious`, `vulnerable`, `compromised` or `policy`. Readers accept other words |
| `revocations[].revokedAt` | Optional. When it was revoked, written like the times above |
| `revocations[].note` | Optional. One line for players, plain text |
| `revocations[].replacedBy` | Optional. Id of a plugin that can stand in |
| `revocations[].except` | Optional, and only for `key`: digests of packages signed with this key that stay valid. The key stays in the list of its author |
| `log` | Optional. The newest audit entry, for tools that check the log. The engine does not look at it |

`package` stops the plugin in every container and under every signature. `code` also stops copies in which only the manifest differs, for example another version number. Neither stops somebody who edits the code.

An inline key takes about 3.7 KB. For 100 authors that is 370 KB before compression, which is fine. For thousands, leave `publicKey` out. The reader refuses a document over 8 MiB.

### Rules for readers

A reader must refuse the whole document when

- a member that the table does not call optional is missing, or one from the table other than `log` is `null` or malformed,
- a member occurs twice in one object,
- an author id, a namespace or a key id occurs twice, or a key id does not fit its key,
- a revocation has none or several of `package`, `code` and `key`, or a namespace or `replacedBy` is not a valid id,
- a text is empty, longer than 500 UTF-16 units, or contains control, line separator or invisible formatting characters. The zero-width joiner and non-joiner are allowed. This keeps a name from looking like another one,
- the JSON is nested deeper than 16 levels, anywhere.

It must ignore other members that it does not know. When the same value is revoked twice, the first entry counts.

**Whatever an old reader must not ignore needs a new `format`.** A new format gets a new path (`/v2/trust`). The service must keep publishing the old one for as long as a supported host reads it, because a host that cannot read the new one would otherwise never hear of another revocation.

`PluginTrustBundle.Open` implements these rules. The service should open each new document with it before publishing.

### Why keys have no expiry date

An offline client cannot know when a signature was made, so "valid until" on a key would be a promise that nobody can check. What a client can know is which packages the service signed, because the service writes them down. That is why a key is either listed, or revoked with exceptions.

## 7. Changing keys

| Case | What the service does | What players notice |
|---|---|---|
| An author gets a new key | Adds the new key, signs with it from now on, keeps the old one listed | Nothing |
| An author key leaked | Revokes the key with `except` = every digest in the audit log for it. Signs new versions with a new key | Only forged packages stop |
| It is unknown which packages are good | Revokes the key without `except`, signs the good packages again with a new key | Plugins of this author stop until they are updated |
| One package is bad | Revokes the package digest and the code fingerprint | That plugin stops. An older good copy takes its place when the player has one |
| The root key is replaced | Signs with the old and the new root key until every supported host version knows the new one | Nothing |
| The root key leaked | Ships a host update without the old root key. There is no shortcut, which is why the root key belongs offline and is used for nothing else | An update |

Revoking a key does not stop a forged package whose signature was taken away, on hosts that run unsigned plugins. The service should therefore revoke the digests of known forgeries as well.

## 8. Getting and keeping the document

A host must:

1. ask with `If-None-Match`, and treat `304` like a fresh copy with the same content,
2. open what it got with `PluginTrustBundle.Open(bytes, rootKeys, storedMark)`, and go on with the stored copy when that fails,
3. store the bytes and `bundle.Mark` together, in one atomic step. The mark is `issuer`, `version`, `digest` of the payload and `issuedAt`. A lower version, or the same version with other content, is refused. How the host writes these four values down is up to it,
4. keep the mark when it deletes the document. When the mark is lost or unreadable, start again from the document that came with the program,
5. fetch missing keys: for each plugin that is `Unverifiable`, ask for `/v1/keys/{keyId}` with `PluginPackage.Signature.KeyId` and pass the answer to `WithPublicKey`,
6. send nothing that identifies the user, the game or the installed plugins, except the key ids in rule 5. Everybody gets the same document.

A host should refresh when it starts and `NeedsRefresh(now)` is true, before it installs a plugin, and otherwise not more than once an hour. It should add a random delay of up to ten minutes to refreshes that no user waits for, and double the waiting time after each failure, up to one day.

For `now` a host should take the latest of its clock, the `issuedAt` of the mark, and the latest `now` it has ever stored. Without the last one, a clock that was turned back would keep old data young forever.

**Old data warns and never switches anything off.** A player without a network keeps playing. After `expiresAt` the host says that its data is old, and states from it stay as they are.

A host should ship a document with its program. It is the floor that sets the first mark.

## 9. States

The engine evaluates in this order. The first row that applies is the result.

| Check | State | Default in the engine |
|---|---|---|
| Code fingerprint or package digest is revoked | `Revoked` | Left out |
| No signature | `Unsigned` | Runs |
| Key is revoked, and the package is not an exception | `Revoked` | Left out |
| The trailer breaks rule 1, 2 or 3 of section 3, or the signature does not have 4,627 bytes. No key could make it valid | `Tampered` | Left out |
| Key is not in the document | `UntrustedKey` | Runs |
| Key is listed, but its bytes are not there | `Unverifiable` | Runs |
| Signature does not fit | `Tampered` | Left out |
| The id is outside the namespaces of the author, and the package is not in `transferred` | `UntrustedKey` | Runs |
| None of these | `Verified` | Runs |

A file whose digest does not match does not open at all. `PluginLoadResult` then holds `HPX1102`.

With `PluginPolicy.RequireVerified` only `Verified` runs. A server for many users should set it. A program on the player's own computer should not: it should run the other states and show them, because people write plugins for themselves.

When there are several copies of one id, a verified copy goes before the others, and copies that must not run go last. Within these groups the first source and the highest version win. When this changes the choice, `PluginResolution.Notes` has `HPX1306`.

`PluginTrust.Author` is set only after the signature was checked. A host should show `Verified` with the name of the author, and never as "safe".

## 10. Using it in a host

```csharp
PluginTrustLoadResult loaded = PluginTrustBundle.Open(downloaded, rootKeys, stored.Mark);
if (loaded.Bundle is null)
{
    Show(loaded.Problem);
    loaded = PluginTrustBundle.Open(stored.Document, rootKeys);
}

var policy = new PluginPolicy { Trust = loaded.Bundle, RequireVerified = isServer };
PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, settings, policy);
foreach (PluginCandidate plugin in resolution.Plugins)
{
    PluginTrust trust = resolution.Trust[plugin.Package.Id];
    ShowBadge(plugin, trust.State, trust.Author?.Name, trust.Reason);
    foreach (string id in trust.ForeignIds)
    {
        AskOnce($"{plugin.Package.Id} takes the data or the place of {id}.");
    }
}

HyperaGameHost game = HyperaGameHost.LoadFromVfs(files, options: new HyperaGameLoadOptions
{
    Plugins = [.. resolution.Plugins.Select(p => p.Package)],
    PluginPolicy = policy,
});
```

`IPluginTrustProvider` has one method, `PluginTrust Evaluate(PluginPackage package)`. A host with another source of trust, such as a company list, implements it and puts it into the same policy. It must give the same answer for the same package while a game is loading, and it must not wait for a network.

The linker applies the policy again. A host that forgets `Resolve` still never runs a revoked plugin.

## 11. Checklist for the service

- The root key signs trust documents only, offline or in an HSM. Author keys live in another HSM partition.
- Nobody can sign alone: publishing a trust document and signing a package each need two people or one person and one automated check.
- A revocation is live within an hour. That is a drill, not a hope: revoke a test package every month and measure it.
- Before a trust document goes out: open it with `PluginTrustBundle.Open` against the public root key and the mark of the document before it, and evaluate one known good, one revoked and one foreign package.
- Uploads are untrusted. `PluginPackage.Open` limits sizes and never runs plugin code, but the process that calls it should still have no access to keys.
- The answer to `GET /v1/trust` is a static file. Serve it from a cache that keeps working when the service is down.

## Appendix A. Checking a file without the engine

All numbers are little-endian. The header is the first 80 bytes. It starts with ASCII `HEPK`, then 2 bytes version (2) and 2 bytes header size (80). The 8 bytes at offset 72 are the position of the trailer. The trailer reaches to the end of the file:

| Bytes | Content |
|---:|---|
| 4 | ASCII `HEPT` |
| 1 | Hash algorithm. 1 is SHA-512 |
| 1 | Signature algorithm. 0 is none, 1 is ML-DSA-87 |
| 2 | Reserved, must be 0 |
| 2 | Length of the digest, 64 |
| 64 | SHA-512 over the file from its start to the trailer |
| 2 | Length of the key id, 128. This and the rest only when signed |
| 128 | Key id, ASCII |
| 4 | Length of the signature, 4627 |
| 4627 | Signature |

That is enough to check a signature. The package digest needs the two entries, which are compressed with Zstandard. A program without the engine takes it from the audit log.
