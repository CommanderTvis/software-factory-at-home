using Core;
using Text;

namespace NTests;

public class PrinterTests
{
    [Test]
    public void Describes() => Assert.That(Printer.Describe(new Shelf().Add("Emma", 474)), Is.EqualTo("Emma (medium)"));

    [Test]
    public async Task Costs() => Assert.That(await Rates.CostAsync(new Shelf().Add("Emma", 10)), Is.EqualTo(10 * Rates.PerPage));
}
