# Different diagnostics

The answer of `sfah check` is compared with: the full check inside the worker. SDK 10.0.404, seed 6004. Steps before shrinking: 232, after: 2, runs: 727.

What happened: Roslyn reports a generator that failed in `Initialize` only in the run where it failed. The check of an edit continued with the generator state of the root, and warning CS8784 disappeared.

Fixed: a state with a failed generator is not continued, the generators start again (`RunGenerators` in `worker/src/RoslynCompiler.cs`). The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, earlier state: 
2. worktree 0, type operator: Contracts/Storage.cs: Handler<T>: public static bool operator true(Handler<T> value) => true; public static bool operator false(Handler<T> value) => false;

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: {root}/-----
missing: {root}/System.NullReferenceException: Object reference not set to an instance of an object.
missing: {root}/warning CS8784: Generator 'NamesGenerator' failed to initialize. It will not contribute to the output and compilation errors may occur as a result. Exception was of type 'NullReferenceException' with message 'Object reference not set to an instance of an object.'.
```
