namespace Probe;

public class NullsUser
{
    public int Length(Person person) => person.TryGet(out var value) ? value.Length : person.Last.Length;

    public int Filled(Person person) { person.Fill(); return person.Middle.Length; }

    public int Risky(Person person) => person.Middle.Length;

    public Person Make() => new Clerk { First = "a", Desk = "b" };

    [Obsolete("old")]
    public static void Old() { }

    public void CallOld() => Old();
}
