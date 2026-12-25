using Direct;
namespace Far;

public static class Program
{
    public static string Run(Derived derived) => derived.Inherited() + derived.Title + derived.Name();
}
