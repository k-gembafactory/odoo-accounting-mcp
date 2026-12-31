using OdooMcp.Partners;

namespace OdooMcp.Tests.Partners;

public sealed class MatriculeFiscaleTests
{
    [Theory]
    [InlineData("1234567J", "1234567J")]
    [InlineData("1234567/A/M/000", "1234567AM000")]
    [InlineData("1234567ABC000", "1234567ABC000")]
    [InlineData(" 1234567 a/m/000 ", "1234567AM000")]
    [InlineData("1234567j", "1234567J")]
    public void Normalize_ValidShapes_ReturnsTheCanonicalForm(string input, string expected)
    {
        MatriculeFiscale.Normalize(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("ABCDEFGJ")]
    [InlineData("1234567AB12")]
    [InlineData("1234567ABCD000")]
    [InlineData("")]
    [InlineData(null)]
    public void Normalize_InvalidShapes_ReturnsNull(string? input)
    {
        MatriculeFiscale.Normalize(input).Should().BeNull();
    }
}
