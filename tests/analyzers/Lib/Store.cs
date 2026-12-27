namespace Lib;

public sealed class SlowAttribute : Attribute;

public static class Store
{
    public static int Save(int value) => value;

    public static string Table() => "store";
}

public class legacyRow;
