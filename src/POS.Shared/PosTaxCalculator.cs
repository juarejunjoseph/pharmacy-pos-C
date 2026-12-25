namespace POS.Shared;

public static class PosTaxCalculator
{
    public static TaxComputationResult Calculate(
        IReadOnlyList<TaxLineInput> lines,
        bool vatRegistered,
        decimal vatRate,
        DiscountType discountType,
        decimal promoDiscountAmount = 0m)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (vatRate < 0m || vatRate > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(vatRate), "VAT rate must be between 0 and 1.");
        }

        if (promoDiscountAmount < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(promoDiscountAmount), "Promo discount cannot be negative.");
        }

        var grossSubtotal = 0m;
        var discountTotal = 0m;
        var vatableSales = 0m;
        var vatExemptSales = 0m;
        var zeroRatedSales = 0m;
        var vatAmount = 0m;

        var vatDivisor = 1m + vatRate;

        foreach (var line in lines)
        {
            if (line.QuantityInBaseUnits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(lines), "Line quantity must be positive.");
            }

            if (line.UnitPricePerBaseUnit < 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(lines), "Line unit price cannot be negative.");
            }

            var lineGross = RoundMoney(line.UnitPricePerBaseUnit * line.QuantityInBaseUnits);
            grossSubtotal += lineGross;

            if (!vatRegistered || vatRate == 0m)
            {
                var statutoryRate = GetStatutoryDiscountRate(discountType);
                var lineDiscount = statutoryRate > 0m ? RoundMoney(lineGross * statutoryRate) : 0m;
                var lineNet = lineGross - lineDiscount;
                discountTotal += lineDiscount;
                vatExemptSales += lineNet;
                continue;
            }

            if (line.IsVatExempt)
            {
                var statutoryRate = GetStatutoryDiscountRate(discountType);
                var lineDiscount = statutoryRate > 0m ? RoundMoney(lineGross * statutoryRate) : 0m;
                var lineNet = lineGross - lineDiscount;
                discountTotal += lineDiscount;
                vatExemptSales += lineNet;
                continue;
            }

            switch (discountType)
            {
                case DiscountType.SeniorCitizen:
                case DiscountType.PWD:
                {
                    var vatExcl = RoundMoney(lineGross / vatDivisor);
                    var lineDiscount = RoundMoney(vatExcl * 0.20m);
                    var lineNet = vatExcl - lineDiscount;
                    discountTotal += lineDiscount;
                    vatExemptSales += lineNet;
                    break;
                }
                case DiscountType.SoloParent:
                {
                    var vatExcl = RoundMoney(lineGross / vatDivisor);
                    var lineDiscount = RoundMoney(vatExcl * 0.10m);
                    var lineNet = vatExcl - lineDiscount;
                    discountTotal += lineDiscount;
                    vatExemptSales += lineNet;
                    break;
                }
                case DiscountType.NAAC:
                {
                    var vatExcl = RoundMoney(lineGross / vatDivisor);
                    var lineDiscount = RoundMoney(vatExcl * 0.20m);
                    var lineNet = vatExcl - lineDiscount;
                    discountTotal += lineDiscount;
                    vatableSales += lineNet;
                    vatAmount += RoundMoney(lineNet * vatRate);
                    break;
                }
                default:
                {
                    var lineVatable = RoundMoney(lineGross / vatDivisor);
                    var lineVat = lineGross - lineVatable;
                    vatableSales += lineVatable;
                    vatAmount += lineVat;
                    break;
                }
            }
        }

        if (discountType == DiscountType.Promo && promoDiscountAmount > 0m)
        {
            var cappedPromo = Math.Min(RoundMoney(promoDiscountAmount), grossSubtotal);
            discountTotal += cappedPromo;

            var remainingGross = Math.Max(0m, grossSubtotal - discountTotal);
            if (!vatRegistered || vatRate == 0m)
            {
                vatExemptSales = remainingGross;
                vatableSales = 0m;
                vatAmount = 0m;
            }
            else if (grossSubtotal > 0m)
            {
                var ratio = remainingGross / grossSubtotal;
                vatableSales = RoundMoney(vatableSales * ratio);
                vatExemptSales = RoundMoney(vatExemptSales * ratio);
                vatAmount = RoundMoney(vatableSales * vatRate);
                var computed = vatableSales + vatExemptSales + vatAmount;
                var diff = remainingGross - computed;
                if (diff != 0m)
                {
                    if (vatableSales > 0m)
                    {
                        vatableSales += diff;
                    }
                    else
                    {
                        vatExemptSales += diff;
                    }
                }
            }
        }

        var netTotal = RoundMoney(vatableSales + vatExemptSales + zeroRatedSales + vatAmount);

        return new TaxComputationResult(
            GrossSubtotal: RoundMoney(grossSubtotal),
            DiscountAmount: RoundMoney(discountTotal),
            NetTotal: netTotal,
            VatableSales: RoundMoney(vatableSales),
            VatExemptSales: RoundMoney(vatExemptSales),
            ZeroRatedSales: RoundMoney(zeroRatedSales),
            VatAmount: RoundMoney(vatAmount));
    }

    private static decimal GetStatutoryDiscountRate(DiscountType discountType) => discountType switch
    {
        DiscountType.SeniorCitizen => 0.20m,
        DiscountType.PWD => 0.20m,
        DiscountType.NAAC => 0.20m,
        DiscountType.SoloParent => 0.10m,
        _ => 0m
    };

    public static decimal RoundMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
