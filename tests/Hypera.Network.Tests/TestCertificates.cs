using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Hypera.Network.Tests;

internal static class TestCertificates
{
    public static X509Certificate2 Authority(string name, X509Certificate2? issuer = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        if (issuer is null)
        {
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow.AddDays(7));
        }

        using X509Certificate2 signed = Sign(request, issuer, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(3));
        return signed.CopyWithPrivateKey(key);
    }

    public static X509Certificate2 Server(
        string host,
        X509Certificate2 issuer,
        string? issuerAddress = null,
        string purpose = "1.3.6.1.5.5.7.3.1",
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(purpose)], false));
        if (issuerAddress is not null)
        {
            request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [issuerAddress]));
        }

        using X509Certificate2 signed = Sign(request, issuer, notBefore, notAfter);
        using X509Certificate2 ephemeral = signed.CopyWithPrivateKey(key);
        byte[] file = ephemeral.Export(X509ContentType.Pfx);
        try
        {
            return X509CertificateLoader.LoadPkcs12(file, null, X509KeyStorageFlags.Exportable);
        }
        catch (CryptographicException) when (OperatingSystem.IsWindows())
        {
            return X509CertificateLoader.LoadPkcs12(file, null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);
        }
    }

    private static X509Certificate2 Sign(
        CertificateRequest request,
        X509Certificate2 issuer,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        DateTimeOffset issuerStart = new(issuer.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        DateTimeOffset issuerEnd = new(issuer.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        DateTimeOffset start = notBefore ?? DateTimeOffset.UtcNow.AddDays(-1);
        DateTimeOffset end = notAfter ?? DateTimeOffset.UtcNow.AddDays(1);
        if (start < issuerStart)
        {
            start = issuerStart;
        }

        if (end > issuerEnd)
        {
            end = issuerEnd;
        }

        return request.Create(
            issuer,
            start,
            end,
            RandomNumberGenerator.GetBytes(8));
    }
}
