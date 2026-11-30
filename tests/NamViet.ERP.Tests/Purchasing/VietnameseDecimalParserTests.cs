using NamViet.ERP.Api.Application.Services.Purchasing;

namespace NamViet.ERP.Tests.Purchasing;

public class VietnameseDecimalParserTests
{
    [Theory]
    [InlineData("1,5", 1.5)]
    [InlineData("1.500", 1500)]
    [InlineData("1.500,25", 1500.25)]
    [InlineData("1,500.25", 1500.25)]
    [InlineData("1500", 1500)]
    [InlineData("1.500.000", 1500000)]
    [InlineData("1,500,000", 1500000)]
    [InlineData("0.500", 0.5)]
    [InlineData("12.5", 12.5)]
    [InlineData(" 2.500,75 đ ", 2500.75)]
    public void ParseNullable_parses_vietnamese_and_invariant_formats(string raw, decimal expected)
    {
        var result = VietnameseDecimalParser.ParseNullable(raw);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    public void ParseNullable_returns_null_for_invalid_input(string? raw)
    {
        var result = VietnameseDecimalParser.ParseNullable(raw);
        Assert.Null(result);
    }
}
