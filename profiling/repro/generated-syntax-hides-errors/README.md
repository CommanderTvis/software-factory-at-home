# A syntax error in generated code hides the other errors

Found by `mise run fuzz -- --time 30m --sdk 11.0.100`, seed 4, and cut down by hand. Not fixed: it is in `worker/`.

`App` has one wrong line, `Missing();`, and a source generator that writes a line with a syntax error. The standard compiler reports both errors. `sfah check` reports only the one in the generated file, also with `--no-cache` (seen in the larger fuzzer case). The exit code is 1 in both, so the answer is not a false "clean", but the agent does not see all errors.

```shell
git init -q                 # in a copy of this folder
sfah check App.slnx         # 1 error: CS1525 in Broken.g.cs
dotnet build App.slnx -p:SfahDisabled=true -p:UseSharedCompilation=false   # also CS0103 in Code.cs
```
