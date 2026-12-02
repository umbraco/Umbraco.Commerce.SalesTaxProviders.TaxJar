namespace Umbraco.Commerce.SalesTaxProviders.TaxJar.Tests;

public class TaxJarSalesTaxProviderBuildLineItemTests
{
    [Fact]
    public void WholeQuantity_IsSentAsIs()
    {
        TaxJarLineItem result = TaxJarSalesTaxProvider.BuildLineItem("SKU-1", 3m, "20010", 10m, 0m);

        Assert.Equal("SKU-1", result.Id);
        Assert.Equal(3, result.Quantity);
        Assert.Equal("20010", result.ProductTaxCode);
        Assert.Equal(10m, result.UnitPrice);
        Assert.Equal(0m, result.Discount);
    }

    [Fact]
    public void FractionalQuantity_IsSentAsOneUnitPricedAtTheLineTotal()
    {
        TaxJarLineItem result = TaxJarSalesTaxProvider.BuildLineItem("SKU-2", 1.5m, "20010", 10m, 0m);

        Assert.Equal("SKU-2", result.Id);
        Assert.Equal(1, result.Quantity);
        Assert.Equal("20010", result.ProductTaxCode);
        Assert.Equal(15m, result.UnitPrice);
        Assert.Equal(0m, result.Discount);
    }

    [Fact]
    public void Discount_NegativeAdjustmentBecomesPositiveDiscount()
    {
        TaxJarLineItem result = TaxJarSalesTaxProvider.BuildLineItem("SKU-3", 2m, "20010", 10m, -4m);

        Assert.Equal("SKU-3", result.Id);
        Assert.Equal(2, result.Quantity);
        Assert.Equal("20010", result.ProductTaxCode);
        Assert.Equal(10m, result.UnitPrice);
        Assert.Equal(4m, result.Discount);
    }

    [Fact]
    public void FractionalQuantityWithDiscount_KeepsTheDiscount()
    {
        TaxJarLineItem result = TaxJarSalesTaxProvider.BuildLineItem("SKU-4", 1.5m, null, 10m, -3m);

        Assert.Equal(1, result.Quantity);
        Assert.Null(result.ProductTaxCode);
        Assert.Equal(15m, result.UnitPrice);
        Assert.Equal(3m, result.Discount);
    }

    [Fact]
    public void Surcharge_IsFoldedIntoThePriceAsOneUnit()
    {
        TaxJarLineItem result = TaxJarSalesTaxProvider.BuildLineItem("SKU-5", 2m, "20010", 10m, 5m);

        Assert.Equal("SKU-5", result.Id);
        Assert.Equal(1, result.Quantity);
        Assert.Equal("20010", result.ProductTaxCode);
        Assert.Equal(25m, result.UnitPrice);
        Assert.Equal(0m, result.Discount);
    }
}
