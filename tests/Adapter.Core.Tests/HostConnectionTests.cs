using System.Security.Cryptography;

namespace Adapter.Core.Tests;

public sealed class HostConnectionTests : CoreFixture
{
    private const string Origin = "https://adapter.invalid";
    private static string Token => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    // Keep even a synthetic credential out of failure diagnostics.
    private static void AssertRedacted(string text, string token)
    {
        var leaked = text.Contains(token, StringComparison.Ordinal);
        Assert.False(leaked);
    }

    [Theory]
    [InlineData("http://adapter.invalid")]
    [InlineData("https://adapter.invalid/v1")]
    [InlineData("https://adapter.invalid//")]
    [InlineData("https://adapter.invalid/hidden/..")]
    [InlineData("https://adapter.invalid/%2e")]
    [InlineData("https://adapter.invalid:0")]
    [InlineData("https://user@adapter.invalid")]
    [InlineData("https://@adapter.invalid")]
    [InlineData("https://adapter.invalid?")]
    [InlineData("https://adapter.invalid/#fragment")]
    [InlineData(" adapter.invalid")]
    public void AcceptsOnlyAnHttpsOrigin(string address) =>
        Assert.Throws<InvalidDataException>(() => HostConnection.Create(address, Token));

    [Fact]
    public void RequiresExactlyOneDeviceTokenAndBindsItToTheOrigin()
    {
        var value = Token;
        foreach (var invalid in new[] { "", value[1..], value + "a", value[1..] + "g", value[1..] + "\n" })
            Assert.Throws<InvalidDataException>(() => HostConnection.Create(Origin, invalid));
        var connection = HostConnection.Create("HTTPS://ADAPTER.INVALID:443/", value);
        Assert.Equal(new Uri(Origin), connection.Address);
        Assert.False(connection.ReusesTokenOnDifferentHost(HostConnection.Create(Origin, value)));
        Assert.True(connection.ReusesTokenOnDifferentHost(HostConnection.Create(Origin + ":8443", value)));
        AssertRedacted(connection.ToString()!, value);
        AssertRedacted(JsonSerializer.Serialize(connection), value);
        using var spoofed = new HttpRequestMessage(HttpMethod.Get, "/host/v1/status");
        spoofed.Headers.Host = "other.invalid";
        Assert.Throws<InvalidOperationException>(() => connection.Authorize(spoofed));
        foreach (var uri in new[] { "https://other.invalid/host/v1/status", "//other.invalid", "/v1/models",
                     "/host/v1/../other", "/host/v1/status?x=y" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            Assert.Throws<InvalidOperationException>(() => connection.Authorize(request));
            Assert.Null(request.Headers.Authorization);
        }
    }

    [Fact]
    public void WindowsDpapiIsIndependentOfProviderProtectionAndBoundToManifest()
    {
        var store = new HostConnectionStore(Paths);
        Assert.Null(store.Load());
        var value = Token;
        var connection = HostConnection.Create(Origin, value);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => store.Save(connection, null, default));
            Assert.False(File.Exists(Paths.HostConnectionPath));
            return;
        }
        new CredentialStore(Paths).Save(new CredentialSettings
        {
            SchemaVersion = 1, Protection = CredentialProtection.PlainText,
            AdapterKey = "local-test", UpstreamApiKey = "provider-test"
        });
        var original = File.ReadAllText(Paths.CredentialsPath);
        store.Save(connection, null, default);
        Assert.Equal(original, File.ReadAllText(Paths.CredentialsPath));
        Assert.False(File.Exists(Path.Combine(Paths.DirectoryPath, "profiles.json")));
        var manifest = File.ReadAllText(Paths.HostConnectionPath);
        AssertRedacted(manifest, value);
        var file = Assert.Single(Directory.GetFiles(Paths.DirectoryPath, "dpapi_host_*.bin"));
        var cipher = File.ReadAllBytes(file);
        AssertRedacted(Encoding.ASCII.GetString(cipher), value);
        var loaded = new HostConnectionStore(Paths).Load()!;
        Assert.Equal(connection.Revision, loaded.Revision);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/host/v1/status");
        loaded.Authorize(request);
        Assert.True(request.Headers.Authorization?.Parameter == value);
        File.WriteAllText(Paths.HostConnectionPath, manifest.Replace(Origin, "https://other.invalid"));
        Assert.ThrowsAny<CryptographicException>(() => store.Load());
        File.WriteAllText(Paths.HostConnectionPath, manifest);
        cipher[^1] ^= 1;
        File.WriteAllBytes(file, cipher);
        Assert.ThrowsAny<CryptographicException>(() => store.Load());
        File.Delete(file);
        Assert.Throws<FileNotFoundException>(() => store.Load());
    }
}
