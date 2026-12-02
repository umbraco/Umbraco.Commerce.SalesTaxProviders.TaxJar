using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Moq;
using Umbraco.Commerce.Common.Logging;

namespace Umbraco.Commerce.SalesTaxProviders.TaxJar.UnitTests;

// Shared by the tests that run on fixture files: loads a fixture, answers with it and records what was sent.
internal static class FixtureHttp
{
    public static byte[] Load(string fixture)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));

        // Two published files start with a byte order mark; an API response never does
        return bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()) ? bytes[Encoding.UTF8.GetPreamble().Length..] : bytes;
    }

    public static TaxJarSalesTaxProvider CreateProvider(Recorder recorder, out Mock<ILogger<TaxJarSalesTaxProvider>> logger)
    {
        logger = new Mock<ILogger<TaxJarSalesTaxProvider>>();

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(recorder, disposeHandler: false));

        // The base class only keeps the context, and RequestSalesTaxAsync never touches it
        return new TaxJarSalesTaxProvider(null!, logger.Object, factory.Object);
    }

    public sealed class Recorder(HttpStatusCode status, byte[] responseBody) : HttpMessageHandler
    {
        public List<Received> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The request is disposed once SendAsync returns, so keep a copy of what matters
            Requests.Add(new Received(request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken)));

            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(responseBody) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            return response;
        }
    }

    public sealed record Received(byte[] Body);
}
