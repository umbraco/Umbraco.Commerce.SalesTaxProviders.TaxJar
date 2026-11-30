using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.SalesTaxProviders;

namespace Umbraco.Commerce.SalesTaxProviders.TaxJar.Tests;

// Drives the HTTP exchange and the failure handling of CalculateSalesTaxAsync through RequestSalesTaxAsync.
// A whole CalculateSalesTaxAsync call needs an order, a calculation and the Commerce services, whose state
// can't be set from outside Umbraco.Commerce.Core, so the address guards and the request building above this
// seam are not covered here.
public class TaxJarSalesTaxProviderRequestTests
{
    private const string FakeSandboxToken = "fake-sandbox-token-0001";
    private const string FakeLiveToken = "fake-live-token-0002";

    private static readonly Guid CurrencyId = Guid.NewGuid();

    private const string FullResponse = """
        {
          "tax": {
            "order_total_amount": 100.0,
            "shipping": 5.0,
            "taxable_amount": 90.0,
            "amount_to_collect": 7.5,
            "rate": 0.08,
            "has_nexus": true,
            "freight_taxable": false,
            "tax_source": "destination",
            "jurisdictions": { "country": "US", "state": "CA", "county": "LOS ANGELES COUNTY", "city": "LOS ANGELES" },
            "breakdown": {
              "taxable_amount": 90.0,
              "tax_collectable": 7.5,
              "combined_tax_rate": 0.08,
              "state_taxable_amount": 90.0,
              "state_tax_rate": 0.06,
              "state_tax_collectable": 1.1,
              "county_taxable_amount": 90.0,
              "county_tax_rate": 0.01,
              "county_tax_collectable": 2.2,
              "city_taxable_amount": 90.0,
              "city_tax_rate": 0.0,
              "city_tax_collectable": 3.3,
              "special_district_taxable_amount": 90.0,
              "special_tax_rate": 0.01,
              "special_district_tax_collectable": 0.4,
              "country_taxable_amount": 90.0,
              "country_tax_collectable": 0.5,
              "line_items": [ { "id": "SKU-1", "tax_collectable": 7.5 } ]
            }
          }
        }
        """;

    // --- The request TaxJar receives ---

    [Theory]
    [InlineData(true, "https://api.sandbox.taxjar.com/v2/taxes", FakeSandboxToken)]
    [InlineData(false, "https://api.taxjar.com/v2/taxes", FakeLiveToken)]
    public async Task Request_GoesToTheRightEndpointWithTheRightToken(bool testMode, string expectedUrl, string expectedToken)
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, FullResponse);
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out _);

        await provider.RequestSalesTaxAsync(Settings(testMode), CurrencyId, TwoLineRequest, CancellationToken.None);

        StubHandler.Received received = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, received.Method);
        Assert.Equal(expectedUrl, received.Uri.AbsoluteUri);
        Assert.Equal("Bearer", received.Authorization?.Scheme);
        Assert.Equal(expectedToken, received.Authorization?.Parameter);
        Assert.Equal("application/json", received.ContentType);
    }

    [Fact]
    public async Task Request_BodyHasTheTaxJarFieldNamesAndValues()
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, FullResponse);
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out _);

        await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        using JsonDocument body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        JsonElement root = body.RootElement;

        Assert.Equal("US", root.GetProperty("from_country").GetString());
        Assert.Equal("90210", root.GetProperty("from_zip").GetString());
        Assert.Equal("CA", root.GetProperty("from_state").GetString());
        Assert.Equal("Beverly Hills", root.GetProperty("from_city").GetString());
        Assert.Equal("1 From Street", root.GetProperty("from_street").GetString());
        Assert.Equal("US", root.GetProperty("to_country").GetString());
        Assert.Equal("10001", root.GetProperty("to_zip").GetString());
        Assert.Equal("NY", root.GetProperty("to_state").GetString());
        Assert.Equal("New York", root.GetProperty("to_city").GetString());
        Assert.Equal("2 To Street", root.GetProperty("to_street").GetString());
        Assert.Equal(26m, root.GetProperty("amount").GetDecimal());
        Assert.Equal(5.5m, root.GetProperty("shipping").GetDecimal());

        JsonElement lines = root.GetProperty("line_items");
        Assert.Equal(2, lines.GetArrayLength());

        JsonElement first = lines[0];
        Assert.Equal("SKU-1", first.GetProperty("id").GetString());
        Assert.Equal(2, first.GetProperty("quantity").GetInt32());
        Assert.Equal("20010", first.GetProperty("product_tax_code").GetString());
        Assert.Equal(10m, first.GetProperty("unit_price").GetDecimal());
        Assert.Equal(0m, first.GetProperty("discount").GetDecimal());

        JsonElement second = lines[1];
        Assert.Equal("SKU-2", second.GetProperty("id").GetString());
        Assert.Equal(1, second.GetProperty("quantity").GetInt32());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("product_tax_code").ValueKind);
        Assert.Equal(10m, second.GetProperty("unit_price").GetDecimal());
        Assert.Equal(4m, second.GetProperty("discount").GetDecimal());
    }

    // --- The result built from a response ---

    [Fact]
    public async Task Response_IsMappedToAmountJurisdictionsAndAllFiveBreakdownLines()
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, FullResponse);
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        Assert.Equal(7.5m, result.Amount.Value);
        Assert.Equal(CurrencyId, result.Amount.CurrencyId);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["city"] = "LOS ANGELES",
                ["county"] = "LOS ANGELES COUNTY",
                ["state"] = "CA",
                ["country"] = "US"
            },
            result.Jurisdictions);

        // A different value per jurisdiction, so a mixed up field fails
        Dictionary<string, decimal> breakdown = result.Breakdown.ToDictionary(x => x.Jurisdiction, x => x.Amount.Value);
        Assert.Equal(5, result.Breakdown.Count());
        Assert.Equal(3.3m, breakdown["city"]);
        Assert.Equal(2.2m, breakdown["county"]);
        Assert.Equal(1.1m, breakdown["state"]);
        Assert.Equal(0.5m, breakdown["country"]);
        Assert.Equal(0.4m, breakdown["special_district"]);
        Assert.All(result.Breakdown, x => Assert.Equal(CurrencyId, x.Amount.CurrencyId));
        Assert.Equal(0, LogCount(logger, "Error") + LogCount(logger, "Warn"));
    }

    [Fact]
    public async Task Response_WithoutJurisdictionsOrBreakdown_GivesTheAmountAndZeroBreakdown()
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, """{ "tax": { "amount_to_collect": 0, "has_nexus": false } }""");
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        Assert.Equal(0m, result.Amount.Value);
        Assert.Equal(5, result.Breakdown.Count());
        Assert.All(result.Breakdown, x => Assert.Equal(0m, x.Amount.Value));
        Assert.Equal(0, LogCount(logger, "Error") + LogCount(logger, "Warn"));
    }

    // --- Failures give zero tax and the right log level ---

    [Fact]
    public async Task Response_WithoutTaxObject_GivesZeroTaxAndLogsAnError()
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, """{ "something": "else" }""");
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        AssertZeroTax(result);
        Assert.Equal(1, LogCount(logger, "Error"));
        Assert.Equal(0, LogCount(logger, "Warn"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ErrorStatus_GivesZeroTaxAndLogsAnErrorWithoutTheToken(HttpStatusCode status)
    {
        var handler = StubHandler.Responding(status, """{ "error": "Unauthorized", "detail": "Not authorized for route" }""");
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        AssertZeroTax(result);
        Assert.Equal(1, LogCount(logger, "Error"));
        Assert.Equal(0, LogCount(logger, "Warn"));
        Assert.DoesNotContain(FakeSandboxToken, LoggedText(logger));
        Assert.Contains(((int)status).ToString(), LoggedText(logger));
    }

    [Fact]
    public async Task ErrorStatusWithAnUnreadableBody_StillGivesZeroTaxAndLogsAnError()
    {
        var handler = StubHandler.Responding(HttpStatusCode.BadGateway, "<html>Bad gateway</html>");
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        AssertZeroTax(result);
        Assert.Equal(1, LogCount(logger, "Error"));
    }

    [Fact]
    public async Task ResponseThatIsNotJson_GivesZeroTaxAndLogsAnError()
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, "not json");
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        AssertZeroTax(result);
        Assert.Equal(1, LogCount(logger, "Error"));
        Assert.Equal(0, LogCount(logger, "Warn"));
    }

    [Fact]
    public async Task ConnectionFailure_GivesZeroTaxAndLogsAnError()
    {
        var handler = StubHandler.Throwing(new HttpRequestException("Name or service not known"));
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        AssertZeroTax(result);
        Assert.Equal(1, LogCount(logger, "Error"));
        Assert.Equal(0, LogCount(logger, "Warn"));
    }

    [Fact]
    public async Task FailureToBuildTheRequest_GivesZeroTaxAndLogsAnError()
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, FullResponse);
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(
            Settings(true),
            CurrencyId,
            () => throw new KeyNotFoundException("No calculation for the order line"),
            CancellationToken.None);

        AssertZeroTax(result);
        Assert.Equal(1, LogCount(logger, "Error"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Timeout_GivesZeroTaxAndLogsAWarning()
    {
        var handler = StubHandler.NeverResponding();
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger, TimeSpan.FromMilliseconds(50));

        // WaitAsync turns a missing timeout into a failure instead of a hang
        SalesTaxCalculationResult result = await provider
            .RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        AssertZeroTax(result);
        Assert.Equal(1, LogCount(logger, "Warn"));
        Assert.Equal(0, LogCount(logger, "Error"));
    }

    [Fact]
    public void Timeout_IsFifteenSecondsByDefault()
    {
        var provider = new TaxJarSalesTaxProvider(null!, new Mock<ILogger<TaxJarSalesTaxProvider>>().Object, new Mock<IHttpClientFactory>().Object);

        Assert.Equal(TimeSpan.FromSeconds(15), provider.RequestTimeout);
    }

    [Fact]
    public async Task CallerCancelling_IsNotMistakenForATimeoutOrAFailure()
    {
        var handler = StubHandler.NeverResponding();
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);
        using var cts = new CancellationTokenSource();

        Task<SalesTaxCalculationResult> calculation = provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, cts.Token);
        await handler.WaitUntilRequestedAsync();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => calculation.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, LogCount(logger, "Error") + LogCount(logger, "Warn"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task MissingToken_Throws(string? token)
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, FullResponse);
        TaxJarSalesTaxProvider provider = CreateProvider(handler, out _);
        var settings = new TaxJarSettings { TestMode = true, SandboxToken = token! };

        await Assert.ThrowsAsync<ArgumentException>(() => provider.RequestSalesTaxAsync(settings, CurrencyId, TwoLineRequest, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    // --- Construction ---

    [Fact]
    public async Task Container_PicksTheConstructorThatTakesTheHttpClientFactory()
    {
        var handler = StubHandler.Responding(HttpStatusCode.OK, FullResponse);
        var services = new ServiceCollection();
        services.AddSingleton(new UmbracoCommerceContext(null!, null!, null!, null!, null!, null!, null!));
        services.AddSingleton(new Mock<ILogger<TaxJarSalesTaxProvider>>().Object);
        services.AddSingleton(FactoryFor(handler));
        services.AddSingleton<TaxJarSalesTaxProvider>();
        using ServiceProvider serviceProvider = services.BuildServiceProvider();

        TaxJarSalesTaxProvider provider = serviceProvider.GetRequiredService<TaxJarSalesTaxProvider>();
        await provider.RequestSalesTaxAsync(Settings(true), CurrencyId, TwoLineRequest, CancellationToken.None);

        Assert.Single(handler.Requests);
    }

#pragma warning disable CS0618 // Calling the obsolete constructor is the point
    [Fact]
    public void ObsoleteConstructor_GetsAWorkingHttpClientFactory()
    {
        var provider = new TaxJarSalesTaxProvider(null!, new Mock<ILogger<TaxJarSalesTaxProvider>>().Object);

        Assert.NotNull(provider);
        Assert.NotNull(TaxJarSalesTaxProvider.LegacyHttpClientFactory.Value.CreateClient());
    }
#pragma warning restore CS0618

    // --- Helpers ---

    private static TaxJarSettings Settings(bool testMode) => new()
    {
        TestMode = testMode,
        SandboxToken = FakeSandboxToken,
        LiveToken = FakeLiveToken
    };

    // Two lines: SKU-1 is two units with no discount, SKU-2 one unit with a 4.00 discount and no tax code
    private static TaxJarTaxRequest TwoLineRequest() => new()
    {
        FromCountry = "US",
        FromZip = "90210",
        FromState = "CA",
        FromCity = "Beverly Hills",
        FromStreet = "1 From Street",
        ToCountry = "US",
        ToZip = "10001",
        ToState = "NY",
        ToCity = "New York",
        ToStreet = "2 To Street",
        Amount = 26m,
        Shipping = 5.5m,
        LineItems =
        [
            TaxJarSalesTaxProvider.BuildLineItem("SKU-1", 2m, "20010", 10m, 0m),
            TaxJarSalesTaxProvider.BuildLineItem("SKU-2", 1m, null, 10m, -4m)
        ]
    };

    private static IHttpClientFactory FactoryFor(StubHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        // No client timeout, so only the provider's own timeout can end a request that never answers
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan });
        return factory.Object;
    }

    private static TaxJarSalesTaxProvider CreateProvider(
        StubHandler handler,
        out Mock<ILogger<TaxJarSalesTaxProvider>> logger,
        TimeSpan? timeout = null)
    {
        logger = new Mock<ILogger<TaxJarSalesTaxProvider>>();

        // The base class only keeps the context, and RequestSalesTaxAsync never touches it
        var provider = new TaxJarSalesTaxProvider(null!, logger.Object, FactoryFor(handler));
        return timeout.HasValue ? new TaxJarSalesTaxProvider(null!, logger.Object, FactoryFor(handler)) { RequestTimeout = timeout.Value } : provider;
    }

    private static void AssertZeroTax(SalesTaxCalculationResult result)
    {
        Assert.Equal(0m, result.Amount.Value);
        Assert.Equal(CurrencyId, result.Amount.CurrencyId);
        Assert.Empty(result.Breakdown);
    }

    private static int LogCount(Mock<ILogger<TaxJarSalesTaxProvider>> logger, string method)
        => logger.Invocations.Count(x => x.Method.Name == method);

    // Everything handed to the logger, flattened, to check what was logged
    private static string LoggedText(Mock<ILogger<TaxJarSalesTaxProvider>> logger)
        => string.Join(
            "\n",
            logger.Invocations.SelectMany(x => x.Arguments).Select(x => x switch
            {
                object[] values => string.Join(" ", values),
                _ => x?.ToString()
            }));

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<CancellationToken, Task<HttpResponseMessage>> _respond;
        private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        public List<Received> Requests { get; } = [];

        public static StubHandler Responding(HttpStatusCode status, string body) => new(_ => Task.FromResult(
            new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

        public static StubHandler Throwing(Exception exception) => new(_ => throw exception);

        public static StubHandler NeverResponding() => new(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Unreachable");
        });

        public Task WaitUntilRequestedAsync() => _requested.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The request is disposed once SendAsync returns, so keep a copy of what matters
            Requests.Add(new Received(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization,
                request.Content?.Headers.ContentType?.MediaType,
                request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            _requested.TrySetResult();

            return await _respond(cancellationToken);
        }

        public sealed record Received(
            HttpMethod Method,
            Uri Uri,
            System.Net.Http.Headers.AuthenticationHeaderValue? Authorization,
            string? ContentType,
            string Body);
    }
}
