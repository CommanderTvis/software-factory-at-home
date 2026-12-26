using System.Runtime.CompilerServices;

namespace Kit;

public class Work
{
    public Waiter GetAwaiter() => new();
}

public class Waiter : INotifyCompletion
{
    public bool IsCompleted => true;



    public string GetResult() => "done";

    public void OnCompleted(Action next) => next();
}

public class Feed
{
    public Feed GetAsyncEnumerator() => this;

    public string Current => "";

    public Work2 MoveNextAsync() => new();
}

public class Work2
{
    public Waiter2 GetAwaiter() => new();
}

public class Waiter2 : INotifyCompletion
{
    public bool IsCompleted => true;

    public bool GetResult() => false;

    public void OnCompleted(Action next) => next();
}
