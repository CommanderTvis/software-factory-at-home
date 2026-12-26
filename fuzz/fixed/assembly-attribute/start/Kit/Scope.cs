namespace Kit;

public class Scope : IDisposable
{
    public static int Opened;

    public void Dispose() => GC.SuppressFinalize(this);
}

public ref struct Guard
{
    public void Dispose()
    {
    }
}

public class AsyncScope
{
    public Task DisposeAsync() => Task.CompletedTask;
}
