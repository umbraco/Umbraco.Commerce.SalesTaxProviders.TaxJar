using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Moq;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.SalesTaxProviders;

namespace Umbraco.Commerce.SalesTaxProviders.TaxJar.Tests;

// Pins the request to what NuGet package TaxJar 4.0.0 sent for the same input (Fixtures/sdk-4.0.0-taxes-request.json,
// captured off the wire; see Fixtures/README.md). Any difference not named below fails the test.
public class TaxJarSalesTaxProviderSdkRequestParityTests
{
    // Properties the SDK sent as null and the new request leaves out. TaxJar documents both as optional.
    private static readonly string[] SdkNullPropertiesNotSent = ["customer_id", "nexus_addresses"];

    [Fact]
    public async Task Body_MatchesWhatTheSdkSent_ExceptTheNamedDifferences()
    {
        FixtureHttp.Received received = await SendAsync();

        using JsonDocument golden = JsonDocument.Parse(FixtureHttp.Load("sdk-4.0.0-taxes-request.json"));
        using JsonDocument actual = JsonDocument.Parse(received.Body);

        // Each allowed difference is checked on both sides, so it can't hide a change in the other direction
        foreach (var name in SdkNullPropertiesNotSent)
        {
            Assert.Equal(JsonValueKind.Null, golden.RootElement.GetProperty(name).ValueKind);
            Assert.False(actual.RootElement.TryGetProperty(name, out _), $"{name} should not be sent");
        }

        Assert.Empty(Differences(golden.RootElement, actual.RootElement, "$", SdkNullPropertiesNotSent));
    }

    // Sends through a real HttpClient handler to a local listener, as only the wire shows the framing and default headers
    [Fact]
    public async Task Headers_OnTheWireDifferFromTheSdkOnlyInTheNamedWays()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        Task<HttpListenerContext> accepted = listener.GetContextAsync();

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new RedirectToLocalhost(port)));
        var provider = new TaxJarSalesTaxProvider(null!, new Mock<ILogger<TaxJarSalesTaxProvider>>().Object, factory.Object);
        Task<SalesTaxCalculationResult> calculation = provider.RequestSalesTaxAsync(
            new TaxJarSettings { TestMode = false, LiveToken = "fake-live-token-0002" }, Guid.NewGuid(), SdkInput, CancellationToken.None);

        HttpListenerContext context = await accepted.WaitAsync(TimeSpan.FromSeconds(10));
        HttpListenerRequest request = context.Request;
        using var bodyReader = new MemoryStream();
        await request.InputStream.CopyToAsync(bodyReader);
        byte[] reply = Encoding.UTF8.GetBytes("""{ "tax": { "amount_to_collect": 0 } }""");
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(reply);
        context.Response.Close();
        await calculation.WaitAsync(TimeSpan.FromSeconds(10));

        // Same as the SDK sent
        Assert.Equal("POST", request.HttpMethod);
        Assert.Equal("/v2/taxes", request.RawUrl);
        Assert.Equal("Bearer fake-live-token-0002", request.Headers["Authorization"]);
        Assert.Equal("application/json; charset=utf-8", request.ContentType);

        // Framing: a Content-Length equal to the body, not chunked, as the SDK sent
        Assert.Equal(bodyReader.Length, request.ContentLength64);
        Assert.Equal(request.ContentLength64.ToString(), request.Headers["Content-Length"]);
        Assert.Null(request.Headers["Transfer-Encoding"]);

        // Headers the SDK didn't send in this form
        Assert.Equal("application/json", request.Headers["Accept"]);
        var userAgent = request.Headers["User-Agent"];
        Assert.NotNull(userAgent);
        Assert.StartsWith("Umbraco.Commerce.SalesTaxProviders.TaxJar/", userAgent);
        Assert.DoesNotContain(" ", userAgent);

        // Allowed differences. The SDK sent "TaxJar/.NET (<os>; <arch>; <runtime>) taxjar.net/4.0.0" as its User-Agent,
        // an Accept list of json and xml types ("application/json, text/json, text/x-json, text/javascript,
        // application/xml, text/xml") and "Accept-Encoding: gzip, deflate, br". The new request sends its own
        // User-Agent, only application/json in Accept, and no Accept-Encoding.
        Assert.Null(request.Headers["Accept-Encoding"]);
    }

    private sealed class RedirectToLocalhost(int port) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri($"http://localhost:{port}{request.RequestUri!.PathAndQuery}");
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static async Task<FixtureHttp.Received> SendAsync()
    {
        var handler = new FixtureHttp.Recorder(HttpStatusCode.OK, Encoding.UTF8.GetBytes("""{ "tax": { "amount_to_collect": 0 } }"""));
        TaxJarSalesTaxProvider provider = FixtureHttp.CreateProvider(handler, out _);

        await provider.RequestSalesTaxAsync(
            new TaxJarSettings { TestMode = false, LiveToken = "fake-live-token-0002" },
            Guid.NewGuid(),
            SdkInput,
            CancellationToken.None);

        return Assert.Single(handler.Requests);
    }

    // The input the golden file was captured from: whole quantity with a tax code, a discounted line, a null tax code
    private static TaxJarTaxRequest SdkInput() => new()
    {
        FromStreet = "1 From Street",
        FromCity = "Beverly Hills",
        FromState = "CA",
        FromCountry = "US",
        FromZip = "90210",
        ToStreet = "2 To Street",
        ToCity = "New York",
        ToState = "NY",
        ToCountry = "US",
        ToZip = "10001",
        Amount = 56.5m,
        Shipping = 5.5m,
        LineItems =
        [
            TaxJarSalesTaxProvider.BuildLineItem("SKU-1", 2m, "20010", 10m, 0m),
            TaxJarSalesTaxProvider.BuildLineItem("SKU-2", 1m, "40030", 19.99m, -4.5m),
            TaxJarSalesTaxProvider.BuildLineItem("SKU-3", 3m, null, 5.25m, 0m)
        ]
    };

    // Compares two parsed trees: same property names, same values, numbers by value (10 equals 10.0)
    private static List<string> Differences(JsonElement expected, JsonElement actual, string path, string[] ignoredRootProperties)
    {
        var differences = new List<string>();

        if (expected.ValueKind != actual.ValueKind)
        {
            differences.Add($"{path}: expected {expected.ValueKind} but was {actual.ValueKind}");
            return differences;
        }

        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                Dictionary<string, JsonElement> expectedProps = expected.EnumerateObject()
                    .Where(x => path != "$" || !ignoredRootProperties.Contains(x.Name))
                    .ToDictionary(x => x.Name, x => x.Value);
                Dictionary<string, JsonElement> actualProps = actual.EnumerateObject().ToDictionary(x => x.Name, x => x.Value);

                foreach (var name in expectedProps.Keys.Except(actualProps.Keys))
                {
                    differences.Add($"{path}.{name}: missing");
                }

                foreach (var name in actualProps.Keys.Except(expectedProps.Keys))
                {
                    differences.Add($"{path}.{name}: unexpected");
                }

                foreach (var name in expectedProps.Keys.Intersect(actualProps.Keys))
                {
                    differences.AddRange(Differences(expectedProps[name], actualProps[name], $"{path}.{name}", ignoredRootProperties));
                }

                break;

            case JsonValueKind.Array:
                if (expected.GetArrayLength() != actual.GetArrayLength())
                {
                    differences.Add($"{path}: expected {expected.GetArrayLength()} items but was {actual.GetArrayLength()}");
                    break;
                }

                for (var i = 0; i < expected.GetArrayLength(); i++)
                {
                    differences.AddRange(Differences(expected[i], actual[i], $"{path}[{i}]", ignoredRootProperties));
                }

                break;

            case JsonValueKind.Number:
                if (expected.GetDecimal() != actual.GetDecimal())
                {
                    differences.Add($"{path}: expected {expected.GetRawText()} but was {actual.GetRawText()}");
                }

                break;

            case JsonValueKind.String:
                if (expected.GetString() != actual.GetString())
                {
                    differences.Add($"{path}: expected \"{expected.GetString()}\" but was \"{actual.GetString()}\"");
                }

                break;

            default:
                // true, false, null: the kind is the value
                break;
        }

        return differences;
    }
}
