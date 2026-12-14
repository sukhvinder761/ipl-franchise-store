using IPLStore.Domain.Rules;
using Xunit;

namespace IPLStore.UnitTests;

public sealed class StoreRulesTests
{
    [Theory]
    [InlineData("0.01", true)]
    [InlineData("1999.00", true)]
    [InlineData("1999.99", true)]
    [InlineData("1999.999", false)]
    [InlineData("-1", false)]
    public void Price_allows_at_most_two_decimals_and_no_negatives(string price, bool valid) =>
        Assert.Equal(valid, StoreRules.IsValidPrice(decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData(null, 12)]
    [InlineData(0, 12)]
    [InlineData(1, 1)]
    [InlineData(50, 50)]
    [InlineData(51, 50)]
    [InlineData(int.MaxValue, 50)]
    public void Page_size_is_capped(int? requested, int expected) => Assert.Equal(expected, StoreRules.ClampPageSize(requested));

    [Theory]
    [InlineData(0, "OutOfStock")]
    [InlineData(1, "LowStock")]
    [InlineData(5, "LowStock")]
    [InlineData(6, "InStock")]
    public void Stock_status_boundaries(int stock, string expected) => Assert.Equal(expected, StoreRules.StockStatus(stock));

    [Theory]
    [InlineData("0", "0")]
    [InlineData("998.99", "99")]
    [InlineData("999.00", "0")]
    [InlineData("10494.00", "0")]
    public void Shipping_is_free_from_999(string subtotal, string fee) =>
        Assert.Equal(decimal.Parse(fee), StoreRules.Shipping(decimal.Parse(subtotal, System.Globalization.CultureInfo.InvariantCulture)));
}
