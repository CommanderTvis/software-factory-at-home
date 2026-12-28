// Отражение, атрибуты, перечисления, упаковка.
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;

var type = typeof(Sample);
Console.WriteLine($"{type.FullName} {type.BaseType} {type.IsSealed} {type.IsClass} {string.Join(',', type.GetInterfaces().Select(i => i.Name))} {type.Assembly.GetName().Name}");
foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.ToString(), StringComparer.Ordinal))
    Console.WriteLine($"  {member.MemberType} {member} {string.Join(',', member.GetCustomAttributes<NoteAttribute>().Select(a => a.ToString()))}");
var instance = Activator.CreateInstance(type, 5)!;
type.GetField("_hidden", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(instance, 42);
type.GetProperty("Name")!.SetValue(instance, "set");
Console.WriteLine($"{instance} {type.GetMethod("Add")!.Invoke(instance, [2, 3.5])} {type.GetMethod("Generic")!.MakeGenericMethod(typeof(string)).Invoke(null, ["x"])}");
object?[] byRef = [1, null];
Console.WriteLine($"{type.GetMethod("TryGet")!.Invoke(instance, byRef)} {byRef[1]}");
try
{
    type.GetMethod("Fail")!.Invoke(instance, null);
}
catch (TargetInvocationException e)
{
    Console.WriteLine($"{e.InnerException!.GetType().Name} {e.InnerException.Message}");
}
try
{
    type.GetMethod("Add")!.Invoke(instance, ["wrong", 1]);
}
catch (ArgumentException e)
{
    Console.WriteLine(e.Message);
}
Console.WriteLine($"{type.GetCustomAttribute<DescriptionAttribute>()!.Description} {type.GetMethod("Add")!.GetParameters()[1].Name} {type.GetMethod("Add")!.GetParameters()[1].DefaultValue} {type.GetConstructors().Length}");
Console.WriteLine($"{typeof(List<int>).GetGenericArguments()[0]} {typeof(List<>).IsGenericTypeDefinition} {typeof(int?).GetGenericTypeDefinition().Name} {Nullable.GetUnderlyingType(typeof(int?))} {typeof(int[,]).GetArrayRank()} {typeof(int).MakeArrayType()} {typeof(Dictionary<string, List<int>>)} {typeof(Sample.Nested).DeclaringType!.Name}");
Console.WriteLine($"{Type.GetType("System.Int32")} {Type.GetType("Missing.Type")} {type.IsAssignableTo(typeof(IDisposable))} {typeof(object).IsAssignableFrom(type)} {type.IsInstanceOfType(instance)} {typeof(IEnumerable<object>).IsAssignableFrom(typeof(string[]))} {Type.GetTypeCode(typeof(decimal))}");

Console.WriteLine("-- enums");
foreach (var color in Enum.GetValues<Color>())
    Console.Write($"{color}={(int)color}{(typeof(Color).GetField(color.ToString())!.GetCustomAttribute<DescriptionAttribute>() is { } note ? $"({note.Description})" : "")} ");
Console.WriteLine();
Console.WriteLine($"{Color.Red | Color.Blue} {(Color)8} {(Color)7} {Color.Red.HasFlag(Color.Blue)} {Enum.IsDefined(Color.Green)} {Enum.TryParse<Color>("red, blue", true, out var parsed)} {parsed} {Enum.GetUnderlyingType(typeof(Tiny))} {Tiny.Max:D} {Tiny.Max:X} {Enum.GetName(Tiny.Max)} {default(Color)} {Enum.Format(typeof(Color), 3, "F")} {Color.Green.CompareTo(Color.Blue)}");

Console.WriteLine("-- boxing");
object boxed = 5;
object other = 5;
int? nothing = null;
int? something = 7;
object? boxedNothing = nothing, boxedSomething = something;
Console.WriteLine($"{boxed.Equals(other)} {ReferenceEquals(boxed, other)} {boxedNothing is null} {boxedSomething!.GetType()} {(int?)boxedSomething} {boxed is long} {boxed is int and > 4} {(boxed as int?).HasValue} {(object)Color.Red is int} {Unbox<Color>(1)} {boxed.GetHashCode()}");
var mutable = new Mutable { Value = 1 };
object box = mutable;
((IChange)box).Change();
mutable.Change();
mutable.Change();
Console.WriteLine($"{((Mutable)box).Value} {mutable.Value} {Unsafe.Unbox<Mutable>(box).Value++} {((Mutable)box).Value} {box}");
Array array = Array.CreateInstance(typeof(string), 3);
array.SetValue("v", 1);
Console.WriteLine($"{array.GetValue(1)} {array.GetValue(0) is null} {array.Length} {array.GetType()} {Array.CreateInstance(typeof(int), [2, 3]).GetLength(1)}");
Console.WriteLine($"{instance.GetType() == type} {RuntimeHelpers.GetHashCode(instance) == RuntimeHelpers.GetHashCode(instance)} {typeof(Sample).GetHashCode() == type.GetHashCode()} {type.Name} {nameof(Sample.Nested)} {typeof(void)} {new { A = 1, B = "x" }} {(1, "a", 2.5).GetType().GetGenericArguments().Length} {type.Attributes.HasFlag(TypeAttributes.Sealed)}");
Console.WriteLine(string.Join(' ', typeof(Color).GetFields().Select(f => f.Name)) + " " + typeof(IChange).GetMethods().Length + " " + MethodBase.GetCurrentMethod()?.IsStatic);

static T Unbox<T>(object value) => (T)value;

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
internal sealed class NoteAttribute(string text, params int[] numbers) : Attribute
{
    public Type? Kind { get; set; }
    public override string ToString() => $"{text}[{string.Join('.', numbers)}]{Kind?.Name}";
}

[Description("described")]
internal sealed class Sample(int seed) : IDisposable
{
    private int _hidden = seed;
    [Note("property", 1, 2, Kind = typeof(int))]
    public string Name { get; set; } = "initial";
    public event Action? Happened;

    [Note("a")]
    [Note("b", 3)]
    public double Add(int a, double b = 1.5) => a + b + _hidden;
    public static string Generic<T>(T value) => $"{typeof(T).Name}:{value}";
    public bool TryGet(int key, out string value)
    {
        value = "got" + key;
        return true;
    }
    public void Fail() => throw new NotSupportedException("failed inside");
    public void Dispose() => Happened?.Invoke();
    public override string ToString() => $"{Name}/{_hidden}";

    internal enum Nested { One }
}

[Flags]
internal enum Color { None, [Description("warm")] Red = 1, Green = 2, Blue = 4 }

internal enum Tiny : byte { Min, Max = 255 }

internal interface IChange
{
    void Change();
}

internal struct Mutable : IChange
{
    public int Value;
    public void Change() => Value += 10;
}
