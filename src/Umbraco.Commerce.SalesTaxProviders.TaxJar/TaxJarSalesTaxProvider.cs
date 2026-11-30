using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.SalesTaxProviders;

namespace Umbraco.Commerce.SalesTaxProviders.TaxJar
{
    [SalesTaxProvider("taxjar")]
    public class TaxJarSalesTaxProvider(
        UmbracoCommerceContext ctx,
        ILogger<TaxJarSalesTaxProvider> logger,
        IHttpClientFactory httpClientFactory)
        : SalesTaxProviderBase<TaxJarSettings>(ctx)
    {
        // HttpClient waits 100 seconds by default, far longer than a checkout should hang
        private const int RequestTimeoutMilliseconds = 15000;

        [Obsolete("Use the constructor that takes an IHttpClientFactory. Will be removed in v20.0.0")]
        public TaxJarSalesTaxProvider(
            UmbracoCommerceContext ctx,
            ILogger<TaxJarSalesTaxProvider> logger)
            : this(ctx, logger, LegacyHttpClientFactory.Value)
        { }

        // The obsolete constructor has no service provider to ask: this package doesn't reference the CMS, and
        // Commerce has no public service locator. It gets its own factory, which is only used by code that
        // constructs the provider by hand; the container always picks the constructor that takes a factory.
        internal static Lazy<IHttpClientFactory> LegacyHttpClientFactory { get; } = new(() =>
            new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>());

        // Same product name and version the package is released under; no machine or OS details
        internal static ProductInfoHeaderValue UserAgent { get; } = BuildUserAgent();

        private static ProductInfoHeaderValue BuildUserAgent()
        {
            const string product = "Umbraco.Commerce.SalesTaxProviders.TaxJar";

            // The informational version can end in "+<commit hash>", which isn't part of the version
            var version = typeof(TaxJarSalesTaxProvider).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];

            return !string.IsNullOrWhiteSpace(version) && ProductInfoHeaderValue.TryParse($"{product}/{version}", out ProductInfoHeaderValue? withVersion)
                ? withVersion
                : new ProductInfoHeaderValue(product, null);
        }

        // Written to bytes up front so the request carries a Content-Length, as the TaxJar SDK's did, rather than being
        // sent chunked. JsonContent.Create used JsonSerializerOptions.Web, so the body is unchanged.
        private static ByteArrayContent BuildJsonContent(TaxJarTaxRequest taxRequest)
        {
            var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(taxRequest, JsonSerializerOptions.Web));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            return content;
        }

        /// <summary>
        /// How long to wait for TaxJar before giving up. Only changed by tests.
        /// </summary>
        internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMilliseconds(RequestTimeoutMilliseconds);

        public override async Task<SalesTaxCalculationResult> CalculateSalesTaxAsync(
            SalesTaxProviderContext<TaxJarSettings> context, CancellationToken cancellationToken = default)
        {
            var zeroAmount = Amount.ZeroValue(context.Order.CurrencyId);

            // Ensure we have a valid address to calculate tax
            if (string.IsNullOrWhiteSpace(context.FromAddress.CountryIsoCode)
                || string.IsNullOrWhiteSpace(context.FromAddress.ZipCode)
                || !context.FromAddress.CountryIsoCode.Equals("US", System.StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(context.ToAddress.CountryIsoCode)
                || string.IsNullOrWhiteSpace(context.ToAddress.ZipCode)
                || !context.ToAddress.CountryIsoCode.Equals("US", System.StringComparison.OrdinalIgnoreCase))
            {
                return new SalesTaxCalculationResult(zeroAmount);
            }

            // Ensure the order is in USD
            CurrencyReadOnly currency = await ctx.Services.CurrencyService.GetCurrencyAsync(context.Order.CurrencyId);
            if (currency.Code.Equals("USD", System.StringComparison.OrdinalIgnoreCase) == false)
            {
                return new SalesTaxCalculationResult(zeroAmount);
            }

            // Resolve reusable data
            StoreReadOnly store = await ctx.Services.StoreService.GetStoreAsync(context.Order.StoreId);
            IEnumerable<TaxClassReadOnly> taxClasses = (await ctx.Services.TaxService.GetTaxClassesAsync(context.Order.StoreId)).ToList();
            TaxClassReadOnly? storeDefaultTaxClass = store.DefaultTaxClassId.HasValue
                ? taxClasses.FirstOrDefault(x => x.Id == store.DefaultTaxClassId.Value)
                : null;
            TaxSource? taxSource = context.Order.ShippingInfo.CountryId.HasValue
                ? new TaxSource(context.Order.ShippingInfo.CountryId.Value, context.Order.ShippingInfo.RegionId)
                : context.Order.PaymentInfo.CountryId.HasValue
                    ? new TaxSource(context.Order.PaymentInfo.CountryId.Value, context.Order.PaymentInfo.RegionId)
                    : null;

            // Without a country the order's tax codes can't be resolved
            if (taxSource == null)
            {
                logger.Debug("Unable to calculate TaxJar sales tax as the order has no shipping or payment country");
                return new SalesTaxCalculationResult(zeroAmount);
            }

            return await RequestSalesTaxAsync(
                context.Settings,
                context.Order.CurrencyId,
                () => new TaxJarTaxRequest
                {
                    // From Address
                    FromStreet = context.FromAddress.AddressLine1,
                    FromCity = context.FromAddress.City,
                    FromState = context.FromAddress.Region,
                    FromCountry = context.FromAddress.CountryIsoCode,
                    FromZip = context.FromAddress.ZipCode,

                    // To Address
                    ToStreet = context.ToAddress.AddressLine1,
                    ToCity = context.ToAddress.City,
                    ToState = context.ToAddress.Region,
                    ToCountry = context.ToAddress.CountryIsoCode,
                    ToZip = context.ToAddress.ZipCode,

                    // Subtotal
                    Amount = context.OrderCalculation.SubtotalPrice.Value.WithoutTax,

                    // Shipping
                    Shipping = context.OrderCalculation.ShippingTotalPrice.Value.WithoutTax,

                    // Order Lines
                    LineItems = context.Order.OrderLines.Select(x =>
                    {
                        OrderLineCalculation? orderLineCalc = context.OrderCalculation.OrderLines[x.Id];

                        // An order line's tax class that isn't found falls back to the store default
                        TaxClassReadOnly? taxClass = (x.TaxClassId.HasValue
                            ? taxClasses.FirstOrDefault(y => y.Id == x.TaxClassId.Value)
                            : null) ?? storeDefaultTaxClass;

                        return BuildLineItem(
                            x.Sku,
                            x.Quantity,
                            taxClass?.GetTaxCode(taxSource),
                            // TotalPrice.TotalAdjustment already includes the unit price adjustments (x quantity),
                            // so pair it with the unit price before adjustments to land on the line's total
                            orderLineCalc.UnitPrice.WithoutAdjustments.WithoutTax,
                            orderLineCalc.TotalPrice.TotalAdjustment.WithoutTax);

                    }).ToList()
                },
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends the request to TaxJar and maps the response to a result. A timeout or any other failure gives zero
        /// tax and is logged; only the caller cancelling is allowed to escape, as the work was abandoned rather than failed.
        /// </summary>
        /// <param name="settings">The provider's settings, which choose the endpoint and the token.</param>
        /// <param name="currencyId">The currency of the order, for the amounts in the result.</param>
        /// <param name="buildRequest">Builds the request. Called inside the try so that a failure to build it is handled like any other.</param>
        /// <param name="cancellationToken">Cancelled by the caller giving up; the request's own timeout is separate.</param>
        internal async Task<SalesTaxCalculationResult> RequestSalesTaxAsync(
            TaxJarSettings settings,
            Guid currencyId,
            Func<TaxJarTaxRequest> buildRequest,
            CancellationToken cancellationToken)
        {
            var zeroAmount = Amount.ZeroValue(currencyId);

            var token = settings.TestMode ? settings.SandboxToken : settings.LiveToken;
            var apiUrl = settings.TestMode ? "https://api.sandbox.taxjar.com" : "https://api.taxjar.com";

            if (string.IsNullOrWhiteSpace(token))
            {
                throw new ArgumentException("Please provide a TaxJar API key.", nameof(settings));
            }

            // Calculate tax
            try
            {
                TaxJarTaxRequest taxRequest = buildRequest();

                // Linked to the caller's token so that the timeout and the caller cancelling can be told apart
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(RequestTimeout);

                // The request carries its own address and token, so a pooled client is never configured per call
                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, new Uri($"{apiUrl}/v2/taxes"))
                {
                    Content = BuildJsonContent(taxRequest)
                };
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                httpRequest.Headers.UserAgent.Add(UserAgent);
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using HttpClient client = httpClientFactory.CreateClient();
                using HttpResponseMessage response = await client.SendAsync(httpRequest, timeout.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var error = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    throw new HttpRequestException(
                        $"TaxJar responded with {(int)response.StatusCode} {response.ReasonPhrase}: {error}",
                        null,
                        response.StatusCode);
                }

                TaxJarTaxResponse? taxResponse = await response.Content
                    .ReadFromJsonAsync<TaxJarTaxResponse>(timeout.Token)
                    .ConfigureAwait(false);

                TaxJarTax taxData = taxResponse?.Tax
                    ?? throw new InvalidOperationException("TaxJar responded without a tax object");

                // Format Result
                TaxJarJurisdictions? jurisdictions = taxData.Jurisdictions;
                TaxJarBreakdown breakdown = taxData.Breakdown ?? new TaxJarBreakdown();

                var result = new SalesTaxCalculationResult(new Amount(taxData.AmountToCollect, currencyId))
                {
                    Jurisdictions = new Dictionary<string, string>
                    {
                        { "city", jurisdictions?.City ?? string.Empty },
                        { "county", jurisdictions?.County ?? string.Empty },
                        { "state", jurisdictions?.State ?? string.Empty },
                        { "country", jurisdictions?.Country ?? string.Empty }
                    },
                    Breakdown = new []
                    {
                        new SalesTaxBreakdown(new Amount(breakdown.CityTaxCollectable, currencyId), "city"),
                        new SalesTaxBreakdown(new Amount(breakdown.CountyTaxCollectable, currencyId), "county"),
                        new SalesTaxBreakdown(new Amount(breakdown.StateTaxCollectable, currencyId), "state"),
                        new SalesTaxBreakdown(new Amount(breakdown.CountryTaxCollectable, currencyId), "country"),
                        new SalesTaxBreakdown(new Amount(breakdown.SpecialDistrictTaxCollectable, currencyId), "special_district"),
                    }
                };

                return result;

            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller gave up (a dropped request, say). Zero tax here would be stored as the order's tax.
                throw;
            }
            catch (Exception e) when (IsTimeout(e))
            {
                logger.Warn(e, "TaxJar didn't respond within {TimeoutSeconds} seconds; no sales tax was calculated", (int)RequestTimeout.TotalSeconds);

                return new SalesTaxCalculationResult(zeroAmount);
            }
            catch (Exception e)
            {
                logger.Error(e, "Failed to calculate sales tax using TaxJar API");

                return new SalesTaxCalculationResult(zeroAmount);
            }
        }

        /// <summary>
        /// A timed-out request surfaces as an <see cref="OperationCanceledException"/> (our timeout) or as one
        /// wrapping a <see cref="TimeoutException"/> (HttpClient's own timeout). The caller cancelling also
        /// surfaces as a cancellation, so callers of this must have ruled that out first.
        /// </summary>
        private static bool IsTimeout(Exception exception)
        {
            for (Exception? e = exception; e != null; e = e.InnerException)
            {
                if (e is OperationCanceledException or TimeoutException)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Builds a TaxJar line item so that quantity x unit price - discount is the order line's total.
        /// TaxJar only accepts whole quantities, so a fractional quantity (1.5 kg, say) is sent as one unit
        /// priced at the line's total, which keeps the taxable amount exact.
        /// TaxJar's discount is a positive amount off the line, while Commerce adjustments are negative for
        /// discounts and positive for surcharges, so <c>totalAdjustment</c> (the order line's total price adjustment)
        /// is negated into the discount, and a surcharge is added to the line's price instead.
        /// </summary>
        internal static TaxJarLineItem BuildLineItem(
            string sku,
            decimal quantity,
            string? productTaxCode,
            decimal unitPrice,
            decimal totalAdjustment)
        {
            var discount = totalAdjustment < 0 ? -totalAdjustment : 0m;
            var surcharge = totalAdjustment > 0 ? totalAdjustment : 0m;

            if (quantity == decimal.Truncate(quantity) && surcharge == 0)
            {
                return new TaxJarLineItem
                {
                    Id = sku,
                    Quantity = (int)quantity,
                    ProductTaxCode = productTaxCode,
                    UnitPrice = unitPrice,
                    Discount = discount
                };
            }

            return new TaxJarLineItem
            {
                Id = sku,
                Quantity = 1,
                ProductTaxCode = productTaxCode,
                UnitPrice = (unitPrice * quantity) + surcharge,
                Discount = discount
            };
        }
    }
}
