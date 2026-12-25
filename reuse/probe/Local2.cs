namespace Probe.Inner
{
    file class Helper { public static string One => ""; }

    /// <summary><see cref="Users.All"/> и <see cref="Probe.Maths.Square(int)"/></summary>
    internal class Local2 : Probe.Users { public string Get() => Helper.One + Limits.Name; }
}
