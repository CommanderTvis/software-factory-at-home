// Коллекции и LINQ: порядок, счётчики, перечисление во время изменений, сравнители.
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;

var random = new Random(42);
var numbers = Enumerable.Range(0, 2000).Select(_ => random.Next(-500, 500)).ToArray();

Section("list");
var list = new List<int>(numbers);
list.Sort();
list.RemoveAll(n => n % 3 == 0);
list.InsertRange(5, [1000, 1001, 1002]);
list.Reverse(2, 10);
Console.WriteLine($"{list.Count} {list.Sum()} {string.Join(',', list.Take(20))} {list.BinarySearch(20, 100, 7, null) >= 0} {list.FindLastIndex(n => n < 0)}");
list.RemoveRange(0, 1000);
list.TrimExcess();
Console.WriteLine($"{list.Count} {list.Capacity} {list.IndexOf(499)} {list.Exists(n => n == 1)}");

Section("dictionary");
var counts = new Dictionary<int, int>();
foreach (var n in numbers)
    counts[n] = counts.GetValueOrDefault(n) + 1;
for (var i = -500; i < 500; i += 7)
    counts.Remove(i);
Console.WriteLine($"{counts.Count} {string.Join(' ', counts.Take(12).Select(p => $"{p.Key}:{p.Value}"))} {counts.Values.Max()}");
var words = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
foreach (var (word, index) in "the quick brown fox jumps over The lazy dog and THE cat".Split(' ').Select((w, i) => (w, i)))
{
    if (!words.TryGetValue(word, out var places))
        words.Add(word, places = []);
    places.Add(index);
}
foreach (var (word, places) in words.OrderByDescending(w => w.Value.Count).ThenBy(w => w.Key, StringComparer.Ordinal))
    Console.Write($"{word}={string.Join('/', places)} ");
Console.WriteLine();
var structKeys = new Dictionary<(int, string), double> { [(1, "a")] = 1.5, [(1, "b")] = 2.5, [(2, "a")] = 3.5 };
Console.WriteLine($"{structKeys[(1, "b")]} {structKeys.ContainsKey((2, "b"))} {structKeys.Remove((1, "a"), out var removed)} {removed}");
var custom = new Dictionary<Point, string>(new Nearby()) { [new Point(1, 1)] = "one" };
Console.WriteLine($"{custom.ContainsKey(new Point(3, 2))} {custom.ContainsKey(new Point(11, 1))}");

Section("sets and queues");
var set = new HashSet<string>(["b", "a", "c", "a"]);
set.SymmetricExceptWith(["c", "d"]);
Console.WriteLine($"{string.Join(',', set)} {set.IsSupersetOf(["a"])} {set.SetEquals(["d", "a", "b"])}");
var sorted = new SortedSet<int>(numbers);
Console.WriteLine($"{sorted.Count} {sorted.Min} {sorted.Max} {string.Join(',', sorted.GetViewBetween(-5, 5))}");
var tree = new SortedDictionary<string, int>(StringComparer.Ordinal) { ["z"] = 1, ["A"] = 2, ["m"] = 3 };
Console.WriteLine(string.Join(',', tree));
var queue = new Queue<int>();
for (var i = 0; i < 100; i++)
{
    queue.Enqueue(i);
    if (i % 3 == 0)
        queue.Dequeue();
}
var stack = new Stack<int>(queue);
Console.WriteLine($"{queue.Peek()} {queue.Count} {stack.Pop()} {stack.Count}");
var heap = new PriorityQueue<string, int>();
foreach (var n in numbers.Take(50))
    heap.Enqueue($"n{n}", n);
Console.WriteLine(string.Join(' ', Enumerable.Range(0, 10).Select(_ => heap.Dequeue())));
var linked = new LinkedList<int>([1, 2, 3]);
linked.AddAfter(linked.Find(2)!, 9);
linked.RemoveFirst();
Console.WriteLine(string.Join(',', linked));

Section("changed while enumerating");
try
{
    foreach (var n in list)
        list.Add(n);
}
catch (InvalidOperationException error)
{
    Console.WriteLine(error.Message);
}

Section("linq");
var people = new[] { new Person("Ann", 30, "x"), new Person("Bob", 25, "y"), new Person("Cid", 30, "y"), new Person("Dan", 25, "x"), new Person("Eve", 41, "z") };
var pets = new[] { ("Rex", "Ann"), ("Tom", "Bob"), ("Kit", "Ann"), ("Zed", "Nobody") };
Console.WriteLine(string.Join(' ', from p in people orderby p.Age, p.Name descending select p.Name));
Console.WriteLine(string.Join(' ', people.GroupBy(p => p.Age).Select(g => $"{g.Key}:{string.Join('+', g.Select(p => p.Name))}")));
Console.WriteLine(string.Join(' ', from p in people join pet in pets on p.Name equals pet.Item2 into owned from o in owned.DefaultIfEmpty(("-", "")) select $"{p.Name}/{o.Item1}"));
Console.WriteLine(string.Join(' ', numbers.Where(n => n > 0).Distinct().OrderBy(n => n % 10).ThenByDescending(n => n).Skip(5).Take(10)));
Console.WriteLine(numbers.Aggregate(17L, (a, n) => unchecked(a * 31 + n)));
Console.WriteLine($"{numbers.Average():F6} {numbers.Min()} {numbers.Max()} {numbers.Count(n => n % 2 == 0)} {numbers.Any(n => n == 499)} {numbers.All(n => n < 500)}");
Console.WriteLine(string.Join(' ', numbers.Chunk(700).Select(c => c.Length)));
Console.WriteLine(string.Join(' ', people.Select(p => p.Team).Zip(numbers, (t, n) => t + n)));
Console.WriteLine(string.Join(' ', new[] { 1, 2, 3 }.SelectMany(a => new[] { 'a', 'b' }, (a, b) => $"{a}{b}")));
Console.WriteLine(string.Join(' ', numbers.Take(8).Union(numbers.Skip(4).Take(8)).Except(numbers.Take(2)).Intersect(numbers)));
Console.WriteLine($"{people.MaxBy(p => p.Age)} {people.MinBy(p => p.Name)} {people.ToLookup(p => p.Team)["y"].Count()} {people.CountBy(p => p.Team).Count()}");
Console.WriteLine(string.Join(' ', Fibonacci().TakeWhile(n => n < 1000).Reverse().Index().Select(p => $"{p.Index}={p.Item}")));
Console.WriteLine($"{Enumerable.Empty<int>().DefaultIfEmpty(3).Single()} {new[] { 1, 2 }.SequenceEqual([1, 2])} {Try(() => new int[0].First())} {Try(() => numbers.Single())}");
Console.WriteLine(string.Join(' ', new object[] { 1, "a", 2.5, 3 }.OfType<int>()) + " " + Try(() => new object[] { 1, "a" }.Cast<int>().Sum()));

Section("other kinds");
var immutable = ImmutableList.CreateRange(numbers.Take(10)).Add(7).RemoveAt(0).SetItem(1, 77);
var dictionary = ImmutableDictionary<string, int>.Empty.Add("a", 1).SetItem("b", 2).Remove("a");
Console.WriteLine($"{string.Join(',', immutable)} {dictionary.Count} {ImmutableArray.Create(3, 1, 2).Sort()[0]}");
var frozen = people.ToFrozenDictionary(p => p.Name, p => p.Age);
Console.WriteLine($"{frozen["Eve"]} {frozen.ContainsKey("eve")} {new[] { "aa", "bb", "ccc" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase).Contains("BB")}");
var concurrent = new ConcurrentDictionary<int, int>();
Parallel.For(0, 1000, i => concurrent.AddOrUpdate(i % 10, 1, (_, old) => old + 1));
Console.WriteLine(string.Join(' ', concurrent.OrderBy(p => p.Key)));
var observable = new ObservableCollection<int>();
observable.CollectionChanged += (_, e) => Console.Write($"{e.Action}@{e.NewStartingIndex},{e.OldStartingIndex} ");
observable.Add(1);
observable.Insert(0, 2);
observable.Move(0, 1);
observable.RemoveAt(0);
Console.WriteLine();
var bits = new System.Collections.BitArray(70);
bits[3] = bits[69] = true;
Console.WriteLine($"{bits.Cast<bool>().Count(b => b)} {bits.Not()[3]}");
int[,] grid = new int[4, 5];
for (var i = 0; i < 4; i++)
    for (var j = 0; j < 5; j++)
        grid[i, j] = i * j;
int[][] jagged = [[1], [2, 3], []];
Console.WriteLine($"{grid.Cast<int>().Sum()} {grid.GetLength(1)} {grid[3, 4]} {jagged.Sum(r => r.Length)} {Try(() => grid[4, 0])}");
var array = (string[])["pear", "apple", "fig"];
Array.Sort(array, [3, 1, 2]);
Console.WriteLine($"{string.Join(',', array)} {Array.IndexOf(array, "fig")} {Array.Exists(array, s => s.Length == 3)} {Array.ConvertAll(array, s => s.Length).Sum()}");

static IEnumerable<int> Fibonacci()
{
    var (a, b) = (0, 1);
    while (true)
    {
        yield return a;
        (a, b) = (b, a + b);
    }
}

static string Try<T>(Func<T> action)
{
    try
    {
        return $"{action()}";
    }
    catch (Exception error)
    {
        return $"{error.GetType().Name}: {error.Message}";
    }
}

static void Section(string name) => Console.WriteLine($"-- {name}");

internal sealed record Person(string Name, int Age, string Team);

internal readonly struct Point(int x, int y)
{
    public int X { get; } = x;
    public int Y { get; } = y;
}

internal sealed class Nearby : IEqualityComparer<Point>
{
    public bool Equals(Point a, Point b) => a.X / 10 == b.X / 10 && a.Y / 10 == b.Y / 10;
    public int GetHashCode(Point p) => HashCode.Combine(p.X / 10, p.Y / 10);
}
