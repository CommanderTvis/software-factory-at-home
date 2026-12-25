# The worker loses its socket

Found by the fuzzer: SDK 10.0.404, seed 7100, edit 81. The reference check returned exit code 2: «воркер не ответил: Connection reset by peer» (the worker did not answer). The daemon replaced the worker three times in 30 seconds.

The cause is in `worker/src/Server.cs`. All `NamedPipeServerStream` objects with the same name share one socket, and .NET deletes it together with the last of them. `Accept` creates the next pipe only after it has handed the current one to the request thread. If a short request (`stats` from the daemon itself) finishes sooner, there is no socket for a while. The daemon gets "No such file or directory" or "Connection reset", decides that the worker has crashed, and kills it. The warm cache is lost, checks in progress start over, and after a second failure in a row `sfah check` answers with exit code 2. This happens mostly on a loaded machine.

Fixed on the main branch the way it was proposed here: the next pipe is created before work on the current one begins. The snapshot this hunt ran on does not have the fix yet.

There is no case for `replay` here: the bug does not depend on file contents. To reproduce: `dotnet run --file repro.cs -- path/to/sfah`. The script asks the worker for `stats` from two threads for five seconds. Exit code 1 means there were failures.
