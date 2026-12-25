using System.Security.Cryptography;
using Hypera.VirtualFs;

namespace Hypera.Plugins;

public sealed record PluginSignature(string KeyId, HepSignatureAlgorithm Algorithm);

public delegate byte[] PluginSignatureCallback(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context);

public sealed class PluginSigner
{
    private readonly byte[] _publicKey;
    private readonly PluginSignatureCallback _sign;

    public PluginSigner(ReadOnlySpan<byte> publicKeyOrSpki, PluginSignatureCallback sign)
    {
        ArgumentNullException.ThrowIfNull(sign);
        _publicKey = HepPqcSigner.NormalizePublicKeyToRaw(publicKeyOrSpki);
        _sign = sign;
        KeyId = HepPqcSigner.ComputeKeyId(_publicKey);
    }

    public string KeyId { get; }

    public static PluginSigner FromKey(HepPqcKeyPair key)
    {
        ArgumentNullException.ThrowIfNull(key);
        byte[] privateKey = key.PrivateSeed ?? key.PrivateKey;
        return new(key.PublicKey, (message, context) => HepPqcSigner.Sign(message, privateKey, context));
    }

    internal byte[] Sign(byte[] message)
    {
        byte[] signature = _sign(message, HepPqcSigner.DefaultSignatureContext);
        return HepPqcSigner.Verify(message, signature, _publicKey)
            ? signature
            : throw new CryptographicException($"The signature does not belong to the public key {KeyId}.");
    }
}

internal sealed class PluginSeal(HepTrailerV2 trailer, byte[] transcript)
{
    private volatile int _checked;

    public PluginSignature? Signature { get; } =
        trailer.SignatureAlgorithm == HepSignatureAlgorithm.None ? null : new(trailer.KeyId ?? string.Empty, trailer.SignatureAlgorithm);

    public bool IsWellFormed { get; } = trailer is
    {
        HashAlgorithm: HepHashAlgorithm.Sha512,
        SignatureAlgorithm: HepSignatureAlgorithm.MlDsa87,
        Reserved: 0,
        Signature.Length: HepPqcSigner.MlDsa87SignatureBytes,
    };

    public bool Verify(ReadOnlySpan<byte> publicKeyOrSpki, HepPqcBackend backend)
    {
        if (!IsWellFormed || !IsSignersKey(publicKeyOrSpki))
        {
            return false;
        }

        if (_checked == 0)
        {
            _checked = HepPqcSigner.Verify(transcript, trailer.Signature, publicKeyOrSpki, backend) ? 1 : -1;
        }

        return _checked > 0;
    }

    private bool IsSignersKey(ReadOnlySpan<byte> publicKeyOrSpki)
    {
        try
        {
            return HepPqcSigner.ComputeKeyId(publicKeyOrSpki) == trailer.KeyId;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
