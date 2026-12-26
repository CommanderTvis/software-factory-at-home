# Different diagnostics

The answer of `sfah check` is compared with: sfah check --no-cache. SDK 11.0.100, seed 40003. Steps before shrinking: 96, after: 2, runs: 105. Shrinking ran out of time, the case may not be minimal. The full check itself gives different answers.

What happened: when two candidates have the same name, the compiler adds where each comes from. The answer named a file in the cache and a path that does not exist, `/_sfah/...`, instead of the paths of the project.

Fixed: the answer names the same paths as stock `csc` (`RestorePaths` in `worker/src/SolutionRunner.cs`), and a file with such a message is always checked again, because the place may move (`worker/src/Reuse/Overlaid.cs`). The case stays as a check.

Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.

## Steps

The initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.

1. worktree 0, earlier state: 
2. worktree 0, file: move: Contracts/Extensions.cs: copy of Core/Extensions.cs

Step descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.

## Difference

```
missing: {root}/App/Program.cs(11,24): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
missing: {root}/App/Program.cs(8,49): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
missing: {root}/Core/Rules.cs(17,42): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Short(string, int) [/_sfah/Core/Extensions.cs(11)]' and 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]'
missing: {root}/Services/Checkout.cs(13,27): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
missing: {root}/Services/Checkout.cs(49,44): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/oracle0/full/home0/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
extra:   {root}/App/Program.cs(11,24): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
extra:   {root}/App/Program.cs(8,49): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
extra:   {root}/Core/Rules.cs(17,42): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Short(string, int) [/_sfah/Core/Extensions.cs(11)]' and 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]'
extra:   {root}/Services/Checkout.cs(13,27): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Total(Shop.Contracts.Order) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
extra:   {root}/Services/Checkout.cs(49,44): error CS0121: The call is ambiguous between the following methods or properties: 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/12/1265b25d1bffd01ec8043234eae5c69af5d1c6795dc60b3dcc2fb8ad8b6e49e1]' and 'Shop.Core.OrderExtensions.Short(string, int) [/tmp/sfah-fuzz-YHOZgy/shrink/try105/home/cache/objects/cd/cd25f1c57cebb77353b0798f1e1113f6f3baf778a64aa8fa2bc46a1e804ad7d5]'
```
