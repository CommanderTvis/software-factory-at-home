using Core;

namespace MTests;

[TestClass]
public class TitleTests
{
    [TestMethod]
    public void ListsTitles() => CollectionAssert.AreEqual(new[] { "a", "b" }, new Shelf().Add("a", 1).Add("b", 2).Titles().ToArray());
}
