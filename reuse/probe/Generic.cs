namespace Probe;

public interface IFactory<out T> where T : IArea { T Create(); }

public class Factory<T> : IFactory<T> where T : Shape, IArea { public virtual T Create() => throw new NotSupportedException(); }

public class CircleFactory : Factory<Circle> { public override Circle Create() => new(2); }

public class Box<T>(T value) where T : class { public T Value => value; public Box<U> Map<U>(Func<T, U> map) where U : class => new(map(value)); }
