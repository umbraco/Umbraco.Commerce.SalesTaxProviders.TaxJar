using System.Net;
using Moq;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.SalesTaxProviders;

namespace Umbraco.Commerce.SalesTaxProviders.TaxJar.UnitTests;

// Runs responses TaxJar published (see Fixtures/README.md) through RequestSalesTaxAsync. The expected numbers are
// typed in from reading each fixture, not computed from it, so a mapping that reads the wrong field fails.
public class TaxJarSalesTaxProviderPublishedResponseTests
{
    private static readonly Guid CurrencyId = Guid.NewGuid();

    private static readonly Dictionary<string, string> NoJurisdictions = new()
    {
        ["city"] = string.Empty,
        ["county"] = string.Empty,
        ["state"] = string.Empty,
        ["country"] = string.Empty
    };

    private static readonly string[] BreakdownOrder = ["city", "county", "state", "country", "special_district"];

    public static TheoryData<string, decimal, Dictionary<string, string>, decimal[]> Responses => new()
    {
        // amount, jurisdictions, then breakdown lines: city, county, state, country, special_district

        // Fixture's breakdown has no country_tax_collectable, so the country line is 0
        { "docs-taxes-full-us.json", 1.35m, Place("LOS ANGELES", "LOS ANGELES", "CA", "US"), [0m, 0.04m, 0.94m, 0m, 0.38m] },
        { "docs-taxes-origin-based.json", 1.36m, Place("AUSTIN", "TRAVIS", "TX", "US"), [0.17m, 0m, 1.03m, 0m, 0.17m] },
        { "docs-taxes-shipping-exempt.json", 0.94m, Place("WORCESTER", "WORCESTER", "MA", "US"), [0m, 0m, 0.94m, 0m, 0m] },
        { "docs-taxes-clothing-exempt.json", 1.98m, Place("MAHOPAC", "PUTNAM", "NY", "US"), [0m, 1.52m, 0.32m, 0m, 0.14m] },
        { "docs-taxes-food-exempt.json", 0m, Place("LOS ANGELES", "LOS ANGELES", "CA", "US"), [0m, 0m, 0m, 0m, 0m] },
        { "sdk-taxes-us-special-district.json", 6.53m, Place("NEW YORK", "NEW YORK", "NY", "US"), [2.93m, 0.6m, 2.4m, 0m, 0.6m] },

        // No jurisdictions and no breakdown at all
        { "docs-taxes-no-nexus.json", 0m, NoJurisdictions, [0m, 0m, 0m, 0m, 0m] },

        // Canada: tax is 3.5 but TaxJar reports it as gst/pst/qst, which none of the five lines reads
        { "sdk-taxes-canada.json", 3.5m, Place(string.Empty, string.Empty, "ON", "CA"), [0m, 0m, 0m, 0m, 0m] },

        // Finland: country_tax_collectable 6.47 is read; the rest of the breakdown is unknown to the models
        { "sdk-taxes-international-fi.json", 6.47m, Place(string.Empty, string.Empty, string.Empty, "FI"), [0m, 0m, 0m, 6.47m, 0m] }
    };

    [Theory]
    [MemberData(nameof(Responses))]
    public async Task PublishedResponse_IsMappedToAmountJurisdictionsAndAllFiveBreakdownLines(
        string fixture,
        decimal expectedAmount,
        Dictionary<string, string> expectedJurisdictions,
        decimal[] expectedBreakdown)
    {
        var handler = new FixtureHttp.Recorder(HttpStatusCode.OK, FixtureHttp.Load(fixture));
        TaxJarSalesTaxProvider provider = FixtureHttp.CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(), CurrencyId, () => new TaxJarTaxRequest(), CancellationToken.None);

        Assert.Equal(expectedAmount, result.Amount.Value);
        Assert.Equal(CurrencyId, result.Amount.CurrencyId);
        Assert.Equal(expectedJurisdictions, result.Jurisdictions);

        // Unknown fields (shipping, line_items, gst, rates, ...) must be ignored without a logged failure
        Assert.Equal(0, logger.Invocations.Count(x => x.Method.Name is "Error" or "Warn"));

        Assert.Equal(BreakdownOrder, result.Breakdown.Select(x => x.Jurisdiction));
        Assert.Equal(expectedBreakdown, result.Breakdown.Select(x => x.Amount.Value));
    }

    [Fact]
    public async Task PublishedUnauthorizedBody_GivesZeroTaxAndLogsTheStatusAndMessageWithoutTheToken()
    {
        var handler = new FixtureHttp.Recorder(HttpStatusCode.Unauthorized, FixtureHttp.Load("sdk-error-401-unauthorized.json"));
        TaxJarSalesTaxProvider provider = FixtureHttp.CreateProvider(handler, out Mock<ILogger<TaxJarSalesTaxProvider>> logger);

        SalesTaxCalculationResult result = await provider.RequestSalesTaxAsync(Settings(), CurrencyId, () => new TaxJarTaxRequest(), CancellationToken.None);

        Assert.Equal(0m, result.Amount.Value);
        Assert.Empty(result.Breakdown);
        Assert.Equal(1, logger.Invocations.Count(x => x.Method.Name == "Error"));

        var logged = string.Join(
            "\n",
            logger.Invocations.SelectMany(x => x.Arguments).Select(x => x is object[] values ? string.Join(" ", values) : x?.ToString()));
        Assert.Contains("401", logged);
        Assert.Contains("Not authorized for route 'GET /v2/categories'", logged);
        Assert.DoesNotContain("fake-sandbox-token-0001", logged);
    }

    private static Dictionary<string, string> Place(string city, string county, string state, string country) => new()
    {
        ["city"] = city,
        ["county"] = county,
        ["state"] = state,
        ["country"] = country
    };

    private static TaxJarSettings Settings() => new() { TestMode = true, SandboxToken = "fake-sandbox-token-0001" };
}
