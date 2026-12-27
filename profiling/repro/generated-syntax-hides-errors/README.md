# A syntax error in generated code hides the other errors

Found by `mise run fuzz -- --time 30m`, seed 4, on both SDKs, and cut down by hand. It was there before the merge of the first check. Fixed in `worker/src/Reuse/RootCheck.cs`; the test is `syntax_error_in_a_generated_file_keeps_errors_in_bodies` in `tests/e2e.rs`.

`App` has one wrong line, `Missing();`, and a source generator that writes a line with a syntax error. The standard compiler reports both errors. Before the fix `sfah check` reported only the one in the generated file, also with `--no-cache`. The exit code is 1 in both, so the answer is not a false "clean", but the agent does not see all errors.

```shell
git init -q                 # in a copy of this folder
sfah check App.slnx         # 2 errors; before the fix only CS1525 in Broken.g.cs
dotnet build App.slnx -p:SfahDisabled=true -p:UseSharedCompilation=false   # the same two
```
