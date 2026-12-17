using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using TransactionProcessing.CertificateDefaults;

namespace TestHosts.IntegrationTests;

[TestFixture]
public class CertificateRotationTests
{
    [Test]
    public async Task ExplicitHttpsListenerRotatesAfterInvalidReplacement()
    {
        string directory = Directory.CreateTempSubdirectory("testhosts-tls-").FullName;
        string path = Path.Combine(directory, "server.pfx");
        const string password = "test-only-password";
        using X509Certificate2 initial = CreateCertificate(DateTimeOffset.UtcNow.AddHours(2), password);
        using X509Certificate2 renewed = CreateCertificate(DateTimeOffset.UtcNow.AddDays(2), password);
        try
        {
            await File.WriteAllBytesAsync(path, initial.Export(X509ContentType.Pkcs12, password));
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceOptions:KestrelOptions:Path"] = path,
                ["ServiceOptions:KestrelOptions:Password"] = password,
                ["ServiceOptions:KestrelOptions:ReloadEnabled"] = "true",
                ["ServiceOptions:KestrelOptions:ReloadBeforeExpiry"] = "03:00:00"
            });
            builder.WebHost.ConfigureTransactionProcessingHttps();
            builder.WebHost.ConfigureKestrel(options =>
                options.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps()));
            await using WebApplication app = builder.Build();
            app.MapGet("/", async context =>
            {
                context.Response.ContentLength = 2;
                await context.Response.WriteAsync("ok");
            });
            await app.StartAsync();
            string address = System.Linq.Enumerable.Single(app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses);
            int port = new Uri(address).Port;

            using TcpClient existingClient = new();
            await existingClient.ConnectAsync(IPAddress.Loopback, port);
            using SslStream existing = new(existingClient.GetStream());
            await existing.AuthenticateAsClientAsync(ClientOptions(initial, renewed));
            Assert.That(existing.RemoteCertificate?.GetCertHashString(), Is.EqualTo(initial.Thumbprint));
            await AssertResponse(existing);

            await ReplaceFile(path, new byte[] { 1, 2, 3 });
            // The shared service polls every five seconds while inside the expiry window.
            await Task.Delay(TimeSpan.FromSeconds(7));
            Assert.That(await ReadThumbprint(port, initial, renewed), Is.EqualTo(initial.Thumbprint));

            await ReplaceFile(path, renewed.Export(X509ContentType.Pkcs12, password));
            string? thumbprint = null;
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            do
            {
                thumbprint = await ReadThumbprint(port, initial, renewed);
                if (thumbprint == renewed.Thumbprint) break;
                await Task.Delay(250);
            } while (DateTimeOffset.UtcNow < deadline);
            Assert.That(thumbprint, Is.EqualTo(renewed.Thumbprint));
            await AssertResponse(existing);
            await app.StopAsync();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static X509Certificate2 CreateCertificate(DateTimeOffset expiry, string password)
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), expiry);
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12, password), password,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
    }

    private static SslClientAuthenticationOptions ClientOptions(params X509Certificate2[] certificates)
    {
        X509ChainPolicy policy = new() { TrustMode = X509ChainTrustMode.CustomRootTrust };
        policy.CustomTrustStore.AddRange(certificates);
        return new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            AllowTlsResume = false,
            CertificateChainPolicy = policy
        };
    }

    private static async Task<string?> ReadThumbprint(int port, params X509Certificate2[] certificates)
    {
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using SslStream stream = new(client.GetStream());
        await stream.AuthenticateAsClientAsync(ClientOptions(certificates));
        return stream.RemoteCertificate?.GetCertHashString();
    }

    private static async Task ReplaceFile(string path, byte[] contents)
    {
        string replacement = path + ".new";
        await File.WriteAllBytesAsync(replacement, contents);
        File.Move(replacement, path, overwrite: true);
    }

    private static async Task AssertResponse(SslStream stream)
    {
        byte[] request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");
        await stream.WriteAsync(request);
        using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
        string? status = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(status, Does.Contain("200"));
        string? line;
        do
        {
            line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(line, Is.Not.Null);
        } while (line!.Length != 0);
        char[] body = new char[2];
        await reader.ReadBlockAsync(body, 0, body.Length).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(new string(body), Is.EqualTo("ok"));
    }
}
