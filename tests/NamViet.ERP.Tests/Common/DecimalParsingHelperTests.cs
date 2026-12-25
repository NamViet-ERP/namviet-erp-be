using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Tests.Common;

public class DecimalParsingHelperTests
{
    [Theory]
    [InlineData("5,000", 5000)]
    [InlineData("15,000", 15000)]
    [InlineData("95,000", 95000)]
    [InlineData("2,450,000", 2450000)]
    [InlineData("2.450.000", 2450000)]
    [InlineData("5.000", 5000)]
    [InlineData("15.000", 15000)]
    [InlineData("125,000.50", 125000.50)]
    [InlineData("125.000,50", 125000.50)]
    [InlineData("2,450,000.50", 2450000.50)]
    [InlineData("2.450.000,50", 2450000.50)]
    [InlineData("125000,5", 125000.5)]
    [InlineData("125000.50", 125000.50)]
    [InlineData("0,500", 0.5)]
    [InlineData("0.500", 0.5)]
    [InlineData("-5,000", -5000)]
    [InlineData("-500000", -500000)]
    [InlineData("15,000 VNĐ", 15000)]
    [InlineData("2.450.000 đ", 2450000)]
    [InlineData("0", 0)]
    public void TryParseDecimal_ValidInputs_ReturnsExpectedDecimal(string input, decimal expected)
    {
        var ok = DecimalParsingHelper.TryParseDecimal(input, out var actual);

        Assert.True(ok, $"Expected '{input}' to parse successfully.");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("mot trieu")]
    [InlineData("1.2.3")]
    [InlineData("1,2,3")]
    [InlineData("1,23.5")]
    [InlineData("VND")]
    public void TryParseDecimal_InvalidInputs_ReturnsFalse(string? input)
    {
        var ok = DecimalParsingHelper.TryParseDecimal(input, out _);

        Assert.False(ok, $"Expected '{input}' to fail parsing.");
    }
}
