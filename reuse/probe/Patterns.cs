using System.Runtime.CompilerServices;

namespace Probe;

public class Steps
{
    public Cursor GetEnumerator() => new();

    public class Cursor
    {
        private int _left = 3;
        public Shape Current => new Circle(_left);
        public bool MoveNext() => _left-- > 0;
    }
}

public class Halves { }

public ref struct Guard { public void Dispose() { } }

public class Later
{
    public Awaiter GetAwaiter() => new();

    public class Awaiter : INotifyCompletion
    {
        public bool IsCompleted => true;
        public int GetResult() => 1;
        public void OnCompleted(Action continuation) => continuation();
    }
}
