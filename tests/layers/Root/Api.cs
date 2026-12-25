using System.Text;
namespace Root;

public static class Api
{
    public static string Pick(object value) => $"object {value}";
    public static int Measure(string text) => text.Length;
    public static int Spare() => 1;
    public static string Join(string text) => new StringBuilder(text).ToString();
}

public abstract class Base
{
    public string Inherited() => "root";
    public virtual string Title => "base";
}
