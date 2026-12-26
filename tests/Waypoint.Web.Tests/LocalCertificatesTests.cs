using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class LocalCertificatesTests
{
    [Fact]
    public void Generates_a_local_ca_and_server_certificate_and_reuses_them()
    {
        using var temp = new TempDirectory();
        var certificates = new LocalCertificates(temp.Path);
        using var first = certificates.EnsureServerCertificate();
        Assert.True(first.HasPrivateKey);
        Assert.Contains("CN=waypoint-web", first.Subject);
        Assert.True(File.Exists(certificates.RootCertificatePath));
        Assert.True(File.Exists(certificates.RootKeyPath));
        Assert.True(File.Exists(certificates.ServerCertificatePath));

        using var second = certificates.EnsureServerCertificate();
        Assert.Equal(first.Thumbprint, second.Thumbprint);

        string described = certificates.Describe();
        Assert.Contains(certificates.RootCertificatePath, described);
        Assert.Contains("CA fingerprint (SHA-256):", described);
        Assert.Contains("127.0.0.1", described);
    }
}
