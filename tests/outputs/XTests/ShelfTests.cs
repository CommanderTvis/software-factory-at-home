using Core;
using Text;

namespace XTests;

public class ShelfTests
{
    [Fact]
    public void AddsPages() => Assert.Equal(7, new Shelf().Add("a", 3).Add("b", 4).Pages());

    [Theory]
    [InlineData(10, "small")]
    [InlineData(200, "medium")]
    [InlineData(900, "large")]
    public void NamesSize(int pages, string size) => Assert.Equal(size, Rates.Size(pages));

    [Fact]
    public void ReadsFiles()
    {
        Assert.NotEmpty(Printer.Greeting());
        Assert.NotEmpty(Printer.Notes());
        Assert.NotEmpty(Printer.Name("de"));
    }
}
