# Sharing the store between machines: a design note

Nothing here is built. The store of the prototype is a folder on one machine. This note says what would have to change before results can come from another machine, and in which order.

## What is already right for it

A result is used only if its record fits: compiler, flags, contents of every source, variables the code read, and the dependencies by content or interface. The store proposes, the record decides. That stays true when the proposal comes over a network, so a wrong or stale index costs time and never an answer.

## What is missing

The compiler is identified in the record by the size and time of our own two programs. Another machine needs their content hash, the content hash of rustc and the target.

External crates are not in the store as results. A new worktree gets them with the copy of `target`, judged by the name cargo gives the unit. The name covers version, features, profile and rustc, but not the system: the same `openssl-sys` differs on two machines. Remote sharing therefore needs results of external crates with records of their own. For crates with a build script the record has to contain what the script was seen to read outside its package: headers, `pkg-config` answers, tools, variables. Until that is noted, such crates stay local.

Results that contain a path of the machine do not travel. In the store `located` marks the workspace folder. The home folder, `CARGO_HOME` and `target` have to be looked for in the same way. Debug information of external crates names `CARGO_HOME`, so machines with different home folders would share few of them; stock cargo has the same problem and `trim-paths` is its answer.

Linked programs depend on the linker and on system libraries. They are large and cheap to make again compared with moving them, so only libraries, metadata and build script outputs should travel.

## Lookup

The key of a request is what is known before the compilation: unit name, compiler, flags, contents of the package, identities of the dependencies. The same key serves to wait for a neighbour that already compiles. One request per cargo command asks for all keys of the workspace, not one request per crate.

With `check` a dependency counts by its interface hash. That hash is known only when the dependency is there, so a chain of crates would need one round trip per level. The answer to a key can carry the interface hash: then the client walks the graph without downloading anything, and downloads only the ends it needs.

A download competes with the compilation. Below a size and time measured for the connection the local compiler wins, and a result that arrives late is dropped. Corgi races the two in this way.

## Trust

Whoever can write to the shared store can put code into every developer's program. So only CI writes, from protected branches, and everybody else reads. Each result is signed by CI, and the client checks the signature and the content hash before the files enter the local store. Hashes alone protect against damage, not against an attacker.

A pull request from a fork must neither write nor be able to read a private store.

CI has to rebuild a random share of what it reads and compare. A difference blocks the key and is reported.

## Tests

A cached test result says that a program was seen to pass. It is the last thing to share, if at all: the trace has to cover the machine as well, and a passed test cannot be checked by looking at the file.

## Order

1. Content hashes instead of times for our programs and the compiler.
2. Records for external crates, with what build scripts were seen to read.
3. A read-only store in a second folder, filled by copying: this tests everything except the network.
4. HTTP reads with signatures, then writes from CI.

Whether it is worth it depends on how often a machine meets code that it never compiled. For many worktrees on one machine the local store answers nearly everything. The gain is in fresh cloud machines and after a pull.
