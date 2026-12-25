using POS.Shared;
using Xunit;

namespace POS.Tests;

public sealed class TaxCalculatorTests
{
    [Fact]
    public void RegularVatableSale_SplitsVatableAndVatCorrectly()
    {
        var lines = new[] { new TaxLineInput(1, 112m, 1, false) };
        var result = PosTaxCalculator.Calculate(lines, vatRegistered: true, 0.12m, DiscountType.None);

        Assert.Equal(112.00m, result.GrossSubtotal);
        Assert.Equal(0.00m, result.DiscountAmount);
        Assert.Equal(100.00m, result.VatableSales);
        Assert.Equal(12.00m, result.VatAmount);
        Assert.Equal(0.00m, result.VatExemptSales);
        Assert.Equal(112.00m, result.NetTotal);
    }

    [Fact]
    public void SeniorCitizenOnVatableMedicine_RemovesVatAndAppliesTwentyPercent()
    {
        var lines = new[] { new TaxLineInput(1, 112m, 1, false) };
        var result = PosTaxCalculator.Calculate(lines, vatRegistered: true, 0.12m, DiscountType.SeniorCitizen);

        Assert.Equal(112.00m, result.GrossSubtotal);
        Assert.Equal(20.00m, result.DiscountAmount);
        Assert.Equal(80.00m, result.VatExemptSales);
        Assert.Equal(0.00m, result.VatableSales);
        Assert.Equal(0.00m, result.VatAmount);
        Assert.Equal(80.00m, result.NetTotal);
    }

    [Fact]
    public void PwdOnVatExemptMedicine_AppliesTwentyPercentDirectly()
    {
        var lines = new[] { new TaxLineInput(1, 50m, 2, true) };
        var result = PosTaxCalculator.Calculate(lines, vatRegistered: true, 0.12m, DiscountType.PWD);

        Assert.Equal(100.00m, result.GrossSubtotal);
        Assert.Equal(20.00m, result.DiscountAmount);
        Assert.Equal(80.00m, result.VatExemptSales);
        Assert.Equal(0.00m, result.VatAmount);
        Assert.Equal(80.00m, result.NetTotal);
    }

    [Fact]
    public void SoloParentOnVatableItem_RemovesVatAndAppliesTenPercent()
    {
        var lines = new[] { new TaxLineInput(1, 112m, 1, false) };
        var result = PosTaxCalculator.Calculate(lines, vatRegistered: true, 0.12m, DiscountType.SoloParent);

        Assert.Equal(10.00m, result.DiscountAmount);
        Assert.Equal(90.00m, result.VatExemptSales);
        Assert.Equal(0.00m, result.VatAmount);
        Assert.Equal(90.00m, result.NetTotal);
    }

    [Fact]
    public void NonVatPharmacy_NeverComputesVat()
    {
        var lines = new[] { new TaxLineInput(1, 100m, 1, false) };
        var result = PosTaxCalculator.Calculate(lines, vatRegistered: false, 0.12m, DiscountType.SeniorCitizen);

        Assert.Equal(0.00m, result.VatAmount);
        Assert.Equal(0.00m, result.VatableSales);
        Assert.Equal(20.00m, result.DiscountAmount);
        Assert.Equal(80.00m, result.VatExemptSales);
        Assert.Equal(80.00m, result.NetTotal);
    }
}
