using Core;
using Xunit;

public class GreeterTests
{
    [Fact]
    public void GreetsTheName()
    {
        Assert.Equal("hello, sfah", Greeter.Hello("sfah"));
    }
}
