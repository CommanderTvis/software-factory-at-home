# Separate object files: the design

The published NativeAOT compiler (ILC) reads the whole program and writes one object file. A change of one line starts everything again. In the mode described here every assembly gets its own object file, like in C or Rust, and only the files that a change can reach are compiled again. The mode is for daily development. Release builds stay as they are.

Measured times are in [docs/incremental-ilc.md](../../docs/incremental-ilc.md). This page explains how it works and why it is safe.

## Words

- Object file: native code of a part of the program, with names in place of addresses.
- Linker: the tool that joins object files and replaces names with addresses.
- Unit: what is compiled as one object file. An assembly is one unit; an own assembly above 256 KB is split into several, by type name. The first part also describes the whole assembly for reflection.
- Frozen assembly: one from the .NET runtime or a NuGet package. It changes only when the package version changes.
- Own assembly: any other one.
- Layer: the units of all frozen assemblies that the program references.
- Base: a program linked from the layer, with empty places for own code.

## What happens in a build

1. The driver (`ObjectsBuild.cs`) takes every assembly in the references, used or not, and looks for each unit in a cache shared by all worktrees. A unit fits if nothing that it read has changed. Unused assemblies cost time once; leaving them out would change the layer with the first call to a new library.
2. Missing units are compiled in parallel, each by its own ILC process. No process stays in memory.
3. Generic virtual methods need the whole program. A final step reads short lists written by every unit and compiles only what no unit has.
4. The link step (`ObjectsLink.cs`) copies the base and puts own object files into its empty places. A real linker runs only when the layer changes or own code outgrows its places.

## What assumed one object file

| Structure | In a normal build | Here |
|---|---|---|
| Type identity | One record per type, compared by address | Every unit writes the types it needs under the same name; the linker keeps one |
| Method table contents | Only methods that the program uses | All methods of the type, so that every unit writes the same table |
| Generic code | Compiled where the program needs it | Compiled in each unit that needs it, one copy is kept. Units skip what the layer already has |
| Generic dictionaries | Layout lists only what is used | Layout follows from the whole code of the type, so it is equal in every unit |
| Statics | One region per kind | One symbol per type; each module has its own table of thread statics |
| Interface dispatch | Slots computed from the whole program | Slots computed from the type alone, unused ones stay |
| Generic virtual methods | Found by a scan of the whole program | The final step in point 3 above |
| Reflection data | One table with positions inside it | Each unit describes its own assembly. Positions in other tables are symbols that the linker fills in, which needs a patched `System.Private.TypeLoader` |
| Constant strings | One frozen region | A section that the linker joins; the runtime gets its start and end |
| Module table | One entry | One entry per unit; the runtime already walks a list |
| Start-up code | Knows the whole program | Belongs to the unit with the entry point, which is compiled again when the references of an assembly change |
| Inlining and debug data | Any method, any type | Own methods are inlined only inside their unit, and debug data of a class stays in the unit that compiles it. Otherwise a new field would reach half of the program through small getters |
| Exception tables | One section | One piece per method, kept or dropped with its method |
| Method body folding, removal of unused code | Need the whole program | Off |

## How a stale file is found

While a unit compiles, the compiler records what it asked for: types, methods, fields, method bodies, lists of members, and names it did not find. The record is stored next to the object file. Before reuse each entry is compared with the present assembly by a hash of its content.

- A changed method body affects its own unit, and those that compiled a generic method from it.
- A changed field affects every unit that asked for the layout of that type.
- A new overload affects those that looked for that name, even if they found nothing then.
- Frozen assemblies are compared as whole files.

`ILC_OBJECTS=check` compiles everything own again from nothing and compares the bytes. `ILC_OBJECTS=all` does so for frozen units too.

## Compared with what exists

`IlcMultiModule` is the switch upstream has for one object file per assembly. It solves naming and merging, and this mode starts from its code. It has no cache and no dependency tracking. A web program does not link with it, because the shared part is built only from the base framework: object files for ASP.NET Core are missing. It also misses generic virtual methods that need two assemblies, and on Linux it puts all exception tables in one section, which breaks when a duplicate method is dropped.

ReadyToRun, the other native format of .NET, has version bubbles: sets of assemblies that are always replaced together. Inside a bubble the compiler may inline and use exact layouts. Across its border the code asks the runtime for addresses at first use, and checks such as `Check_TypeLayout` and `Check_IL_Body` reject code that no longer fits; the JIT then compiles it. A NativeAOT program has no JIT, so nothing can be repaired at run time. Here the same questions are asked at build time: the record of a unit does what those checks do, and the compiler replaces what no longer fits. Framework and package code is inlined into every unit. Own code is inlined only inside its unit: that is a choice for speed of rebuilds, not a limit.

In [dotnet/runtime#132977](https://github.com/dotnet/runtime/issues/132977) the maintainers discuss incremental NativeAOT builds. The issue is open without a date. They name three obstacles: generic virtual methods and reflection do not fit the model of C object files, keeping whole assemblies makes programs large, and the result differs from a release build. The first is solved here by the final step and the symbols for reflection data. The second is paid once per machine. The third stays true: test a release build before you ship.

## What differs from a release build

- The program is several times larger and holds code that a release build removes.
- Nothing is removed, so reflection finds members that a release build may lose. Trimming and AOT warnings are not reported in this mode, because they need the whole program. `mise run ilc:warnings -- <project>` reports those of a release build without compiling code.
- No optimisation uses knowledge of the whole program, and own code is not inlined between units, so it runs slower. Measure speed on a release build.
- Address randomisation of the program file is off.
- `System.Linq.Parallel` cannot be compiled alone: its generic operators nest without a limit. A program that uses it is built as a whole, and the log says so.
- Libraries, custom sections and other rare options also fall back to the whole build.
