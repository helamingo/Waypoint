using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Waypoint.Web;

/// <summary>Local HTTPS for a LAN panel: a private CA plus a server certificate for this machine's names and addresses.
/// Nothing leaves the machine; clients trust the CA once. The CA private key never leaves this data folder.</summary>
public sealed class LocalCertificates
{
    public string PkiDirectory { get; }
    public string RootCertificatePath => Path.Combine(PkiDirectory, "waypoint-web-root-ca.crt");
    public string RootPemPath => Path.Combine(PkiDirectory, "waypoint-web-root-ca.pem");
    public string RootKeyPath => Path.Combine(PkiDirectory, "waypoint-web-root-ca.pfx");
    string RootPasswordPath => Path.Combine(PkiDirectory, "waypoint-web-root-ca.pass");
    public string ServerCertificatePath => Path.Combine(PkiDirectory, "waypoint-web-server.pfx");
    string ServerPasswordPath => Path.Combine(PkiDirectory, "waypoint-web-server.pass");
    string ServerNamesPath => Path.Combine(PkiDirectory, "waypoint-web-server.names");

    public LocalCertificates(string dataDirectory)
    {
        PkiDirectory = Path.Combine(dataDirectory, "pki");
    }

    public X509Certificate2 EnsureServerCertificate()
    {
        Directory.CreateDirectory(PkiDirectory);
        RestrictDirectory(PkiDirectory);
        if (File.Exists(ServerCertificatePath) && File.Exists(ServerPasswordPath) && File.Exists(RootCertificatePath) && File.Exists(RootKeyPath)
            && File.Exists(ServerNamesPath) && File.ReadAllText(ServerNamesPath).Trim() == NamesFingerprint())
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(ServerCertificatePath, File.ReadAllText(ServerPasswordPath).Trim());
                if (existing.NotAfter > DateTime.UtcNow.AddDays(7)) return existing;
                existing.Dispose();
            }
            catch (Exception e) when (e is CryptographicException or IOException)
            {
                // Regenerate below; a missing or unreadable leaf never leaves the host without HTTPS.
            }
        }
        return Generate();
    }

    X509Certificate2 Generate()
    {
        X509Certificate2? loadedRoot = null;
        X509Certificate2? createdRoot = null;
        try
        {
            if (File.Exists(RootCertificatePath) && File.Exists(RootKeyPath) && File.Exists(RootPasswordPath))
            {
                try
                {
                    loadedRoot = X509CertificateLoader.LoadPkcs12FromFile(RootKeyPath, File.ReadAllText(RootPasswordPath).Trim());
                    if (loadedRoot.NotAfter <= DateTime.UtcNow.AddDays(30)) { loadedRoot.Dispose(); loadedRoot = null; }
                }
                catch (Exception e) when (e is CryptographicException or IOException)
                {
                    loadedRoot = null;
                }
            }
            X509Certificate2 root = loadedRoot ?? (createdRoot = CreateRoot());

            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            using var leafKey = RSA.Create(2048);
            var leafRequest = new CertificateRequest("CN=waypoint-web", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            leafRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(leafRequest.PublicKey, false));
            leafRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
            var names = new SubjectAlternativeNameBuilder();
            var (dnsNames, addresses) = CertificateNames();
            foreach (var dnsName in dnsNames) names.AddDnsName(dnsName);
            foreach (IPAddress address in addresses) names.AddIpAddress(address);
            leafRequest.CertificateExtensions.Add(names.Build());

            byte[] serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F;
            using var signed = leafRequest.Create(root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(397), serial);
            using var withKey = signed.CopyWithPrivateKey(leafKey);
            File.WriteAllBytes(ServerCertificatePath, withKey.Export(X509ContentType.Pfx, password));
            File.WriteAllText(ServerPasswordPath, password);
            File.WriteAllText(ServerNamesPath, NamesFingerprint());
            RestrictFile(ServerCertificatePath);
            RestrictFile(ServerPasswordPath);
            RestrictFile(ServerNamesPath);
            return X509CertificateLoader.LoadPkcs12FromFile(ServerCertificatePath, password);
        }
        finally
        {
            createdRoot?.Dispose();
            loadedRoot?.Dispose();
        }
    }

    X509Certificate2 CreateRoot()
    {
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        using var rootKey = RSA.Create(4096);
        var rootRequest = new CertificateRequest("CN=Waypoint Web Local CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, pathLengthConstraint: 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
        using var selfSigned = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        File.WriteAllBytes(RootCertificatePath, selfSigned.Export(X509ContentType.Cert));
        File.WriteAllText(RootPemPath, selfSigned.ExportCertificatePem());
        File.WriteAllBytes(RootKeyPath, selfSigned.Export(X509ContentType.Pfx, password));
        File.WriteAllText(RootPasswordPath, password);
        RestrictFile(RootCertificatePath);
        RestrictFile(RootPemPath);
        RestrictFile(RootKeyPath);
        RestrictFile(RootPasswordPath);
        return X509CertificateLoader.LoadPkcs12FromFile(RootKeyPath, password);
    }

    public string Describe()
    {
        using var cert = EnsureServerCertificate();
        using var root = X509CertificateLoader.LoadCertificateFromFile(RootCertificatePath);
        string ips = string.Join(", ", LocalAddresses().Select(a => a.ToString()));
        return $"Certificate: {ServerCertificatePath}\nCA certificate: {RootCertificatePath}\n" +
            $"CA fingerprint (SHA-256): {Convert.ToHexString(SHA256.HashData(root.RawData))}\n" +
            $"Server certificate fingerprint (SHA-256): {Convert.ToHexString(SHA256.HashData(cert.RawData))}\n" +
            $"Names: localhost, {Environment.MachineName}; addresses: {ips}";
    }

    static (string[] Dns, IPAddress[] Addresses) CertificateNames()
    {
        string[] dns = new[] { "localhost", Environment.MachineName }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        IPAddress[] addresses = LocalAddresses().Distinct().OrderBy(a => a.ToString(), StringComparer.Ordinal).ToArray();
        return (dns, addresses);
    }

    static string NamesFingerprint()
    {
        var (dns, addresses) = CertificateNames();
        return string.Join('\n', dns.Select(d => "DNS:" + d).Concat(addresses.Select(a => "IP:" + a)));
    }

    static IEnumerable<IPAddress> LocalAddresses()
    {
        yield return IPAddress.Loopback;
        yield return IPAddress.IPv6Loopback;
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var info in network.GetIPProperties().UnicastAddresses)
            {
                if (info.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    yield return info.Address;
            }
        }
    }

    static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static void RestrictFile(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
