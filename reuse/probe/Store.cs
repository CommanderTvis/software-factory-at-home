namespace Probe;

internal partial class Store : IDisposable
{
    public Store(int start) { _written = start; Hook(s_name); }

    public partial int Next(int x) => x + Shared;

    public int this[int index] => index;
    public int this[string name] => name.Length;

    public void Dispose() { }

    public event EventHandler? Changed;

    public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
}
