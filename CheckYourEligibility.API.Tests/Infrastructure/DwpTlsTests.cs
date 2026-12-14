using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CheckYourEligibility.API.Tests.Infrastructure;

public class DwpTlsTests
{
    [TestCase(null)]
    [TestCase("false")]
    public void EnforcementUsesPlatformValidationAndRetainsClientCertificate(string? monitoring)
    {
        using var certificate = CreateCertificate();
        using var services = CreateServices(certificate, monitoring, new RecordingLoggerProvider());
        var handler = GetPrimaryHandler(services);

        Assert.That(handler.ServerCertificateCustomValidationCallback, Is.Null);
        Assert.That(handler.ClientCertificates, Has.Count.EqualTo(1));
        Assert.That(handler.ClientCertificates[0], Is.InstanceOf<X509Certificate2>());
        Assert.That(((X509Certificate2)handler.ClientCertificates[0]).HasPrivateKey, Is.True);
    }

    [Test]
    public void InvalidMonitoringSettingFailsConfiguration()
    {
        using var certificate = CreateCertificate();
        Assert.Throws<InvalidOperationException>(() => CreateServices(certificate, "not-a-boolean", new RecordingLoggerProvider()));
    }

    [TestCase(SslPolicyErrors.None)]
    [TestCase(SslPolicyErrors.RemoteCertificateNameMismatch)]
    [TestCase(SslPolicyErrors.RemoteCertificateChainErrors)]
    [TestCase(SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)]
    public void MonitoringReportsOnlyValidationErrors(SslPolicyErrors errors)
    {
        using var certificate = CreateCertificate();
        var logs = new RecordingLoggerProvider();
        using var services = CreateServices(certificate, "true", logs);
        var handler = GetPrimaryHandler(services);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/sensitive-path");

        Assert.That(handler.ServerCertificateCustomValidationCallback!(request, certificate, null, errors), Is.True);
        var tlsLogs = logs.Messages.Where(x => x.Category == "DwpTls").Select(x => x.Message).ToList();
        Assert.That(tlsLogs, Has.Count.EqualTo(errors == SslPolicyErrors.None ? 1 : 3));
        Assert.That(tlsLogs[0], Does.Contain("invalid server certificates will be accepted"));
        if (errors != SslPolicyErrors.None)
        {
            Assert.That(tlsLogs[1], Is.EqualTo($"DWP TLS server certificate validation failed: {errors}. The connection was allowed in monitoring mode."));
            Assert.That(tlsLogs[2], Is.EqualTo("DWP TLS server certificate chain details are unavailable."));
        }
    }

    [Test]
    public void MonitoringReportsChainDetailsOnlyWhenValidationFails()
    {
        using var certificate = CreateCertificate();
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        Assert.That(chain.Build(certificate), Is.False);
        Assert.That(chain.ChainElements.Count, Is.GreaterThan(0));
        Assert.That(chain.ChainStatus, Is.Not.Empty);
        var logs = new RecordingLoggerProvider();
        using var services = CreateServices(certificate, "true", logs);
        var handler = GetPrimaryHandler(services);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/sensitive-path");

        Assert.That(handler.ServerCertificateCustomValidationCallback!(request, certificate, chain, SslPolicyErrors.None), Is.True);
        Assert.That(logs.Messages.Count(x => x.Category == "DwpTls"), Is.EqualTo(1));

        Assert.That(handler.ServerCertificateCustomValidationCallback(request, certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors), Is.True);
        var messages = logs.Messages.Where(x => x.Category == "DwpTls").Select(x => x.Message).ToList();
        Assert.That(messages, Has.Count.EqualTo(3 + chain.ChainElements.Count));
        Assert.That(messages[2], Does.Contain($"chain has {chain.ChainElements.Count} elements"));
        Assert.That(messages[2], Does.Contain(chain.ChainStatus[0].Status.ToString()));
        Assert.That(messages[3], Does.Contain("chain element 0"));
        Assert.That(messages[3], Does.Contain(certificate.Thumbprint));
        Assert.That(messages[3], Does.Contain(certificate.NotBefore.ToUniversalTime().ToString("O")));
        Assert.That(messages[3], Does.Contain(certificate.NotAfter.ToUniversalTime().ToString("O")));
        var elementStatuses = chain.ChainElements[0].ChainElementStatus;
        if (elementStatuses.Length > 0)
        {
            Assert.That(messages[3], Does.Contain(elementStatuses[0].Status.ToString()));
        }
        Assert.That(messages, Has.None.Contains("sensitive-path"));
        Assert.That(messages, Has.None.Contains(certificate.Subject));
    }

    [TestCase(null, false)]
    [TestCase("true", true)]
    public async Task RealTlsConnectionRejectsInvalidCertificateUnlessMonitoringIsEnabled(string? monitoring, bool succeeds)
    {
        using var certificate = CreateCertificate();
        var logs = new RecordingLoggerProvider();
        using var services = CreateServices(certificate, monitoring, logs);
        var handler = GetPrimaryHandler(services);
        handler.UseProxy = false;
        using var client = new HttpClient(handler, disposeHandler: false);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var serverTask = ServeOnce(listener, certificate, !succeeds, cancellation.Token);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (succeeds)
            {
                HttpResponseMessage response;
                try
                {
                    response = await client.GetAsync($"https://127.0.0.1:{port}/", cancellation.Token);
                }
                catch (HttpRequestException)
                {
                    await serverTask;
                    throw;
                }
                using (response)
                {
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                }
                Assert.That(await serverTask, Is.True);
                Assert.That(logs.Messages.Any(x => x.Category == "DwpTls" &&
                    x.Message.Contains(nameof(SslPolicyErrors.RemoteCertificateNameMismatch)) &&
                    x.Message.Contains(nameof(SslPolicyErrors.RemoteCertificateChainErrors))), Is.True);
            }
            else
            {
                var exception = Assert.ThrowsAsync<HttpRequestException>(async () =>
                    await client.GetAsync($"https://127.0.0.1:{port}/", cancellation.Token));
                Assert.That(exception!.InnerException, Is.InstanceOf<AuthenticationException>());
                Assert.That(await serverTask, Is.False);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static ServiceProvider CreateServices(X509Certificate2 certificate, string? monitoring, ILoggerProvider logs)
    {
        var values = new Dictionary<string, string?>
        {
            ["Dwp:BaseUrl"] = "https://localhost/",
            ["Dwp:ApiCertificate"] = Convert.ToBase64String(certificate.Export(X509ContentType.Pfx)),
            ["Dwp:MonitorServerCertificateErrors"] = monitoring
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs));
        services.AddExternalServices(configuration);
        return services.BuildServiceProvider();
    }

    private static HttpClientHandler GetPrimaryHandler(IServiceProvider services)
    {
        HttpMessageHandler handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("Dwp");
        while (handler is DelegatingHandler delegatingHandler)
        {
            handler = delegatingHandler.InnerHandler!;
        }

        return (HttpClientHandler)handler;
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return new X509Certificate2(certificate.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    private static async Task<bool> ServeOnce(TcpListener listener, X509Certificate2 certificate, bool expectFailure, CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
        using var stream = new SslStream(connection.GetStream(), false,
            (_, remoteCertificate, _, _) => remoteCertificate?.GetCertHashString() == certificate.Thumbprint);
        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = true
            }, cancellationToken);
            var buffer = new byte[4096];
            if (await stream.ReadAsync(buffer, cancellationToken) == 0)
            {
                return false;
            }

            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, cancellationToken);
            return true;
        }
        catch (Exception ex) when (expectFailure && ex is AuthenticationException or IOException)
        {
            return false;
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public List<(string Category, string Message)> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, Messages);
        public void Dispose() { }
    }

    private sealed class RecordingLogger(string category, List<(string Category, string Message)> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (messages)
            {
                messages.Add((category, formatter(state, exception)));
            }
        }
    }
}
