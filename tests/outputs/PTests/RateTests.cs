using Core;

namespace PTests;

[TestClass]
public class RateTests
{
    [TestMethod]
    public void NamesSize() => Assert.AreEqual("large", Rates.Size(1000));
}
