using System.Diagnostics.CodeAnalysis;

namespace Probe;

public class Person
{
    public required string First { get; init; }
    public string? Middle { get; set; }
    public string Last { get => field ?? ""; set; }

    [SetsRequiredMembers]
    public Person(string first) { First = first; Last = first; }

    public Person() { }

    public bool TryGet([NotNullWhen(true)] out string? value) { value = Middle; return value is not null; }

    [MemberNotNull(nameof(Middle))]
    public void Fill() => Middle = "";
}

public class Clerk : Person { public string Desk { get; set; } = ""; }
