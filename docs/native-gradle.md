# Can Gradle start at once?

The best possible gain is large. The first build after a restart, with one line changed, takes 9.6 s to 22 s in two real projects. The work itself takes 0.36 s to 0.89 s once a daemon has done it several times. The rest, 96% of the wait, is starting Java programs and running code for the first time. For `help` in an empty project it is 6.5 s against 0.12 s.

The strongest cheap rival is the ahead-of-time cache of recent JDKs: a file of loaded classes that a JVM writes in one run and reads in the next. With the best JVM settings found for each project, it removes 26% to 39% of that loss without any change to Gradle. It does not reach the rest, because most of it is code that the JVM first interprets and only then compiles. A program compiled in advance has no such phase. So the rivals leave most of the gain on the table.

## Long-lived daemon

Consecutive builds with edits and periodic configuration-cache invalidations in a single native daemon process (Intel(R) Xeon(R) CPU @ 2.30GHz (4 cores, 15.6 GB)). Metaspace mark-and-sweep class unloading and `RuntimeCodeArena` keep both memory and Linux memory mappings flat.

| Project | Builds | Daemon PIDs | Early PSS | Late PSS | Peak PSS | Max mappings | Warm edit median |
|---|---|---|---|---|---|---|---|
| Kotlin, Boot | 55 | 1 | 905 MB | 896 MB | 929 MB | 521 | 0.87 s |

## Size and build time of the executables

Measured on Intel(R) Xeon(R) CPU @ 2.30GHz (4 cores, 15.6 GB); Intel(R) Xeon(R) Processor @ 2.10GHz (4 cores, 15.7 GB).

| Executable | Size | Build time | Classes compiled in advance |
|---|---|---|---|
| gradle-9.9.4 | 781 MB | 38 min | 27,000 |
| kotlin-compiler-embeddable-2.2.20 | 528 MB | 14 min | 11,791 |

## What users wait for today

Gradle 9.9.4 on JDK 25 with the configuration cache, parallel modules and a running daemon where the row says so. The projects are an empty one, [Spring PetClinic](https://github.com/spring-projects/spring-petclinic) in Java, and one in Kotlin that the [Kotlin measurements](gradle-kotlin.md) also use, a Spring service in one large module.

|  | Empty | Java | Service |
|---|---|---|---|
| `help`, first run on the machine | 11 s | – | – |
| `help`, no daemon | 6.5 s | 9.8 s | 15 s |
| `help`, warm daemon | 0.99 s | 1.2 s | 1.5 s |
| Clean build, no daemon | – | 23 s | 105 s |
| Clean build, warm daemon | – | 5.5 s | 29 s |
| One line changed, no daemon | – | 9.6 s | 22 s |
| The same with `--no-daemon` | – | 8.9 s | 22 s |
| One line changed, second build of a new daemon | – | 1.6 s | 7.4 s |
| One line changed, warm daemon | – | 1.2 s | 1.8 s |
| Nothing changed, configuration cache deleted, warm daemon | – | 2.8 s | 3.3 s |
| Nothing changed, warm daemon | – | 1.0 s | 1.1 s |
| Two worktrees at once, no daemon | – | 14 s | 34 s |
| The same again, both daemons running | – | 3.5 s | 4.7 s |

Medians of 2 to 3 rounds on 4 cores with a 14 GB limit (Intel(R) Xeon(R) Processor @ 2.80GHz (4 cores, 15.7 GB)); "warm" is the fourth and fifth repeat of the same work. The files are already in memory, so this is not the cost of the disk. An idle daemon with its compiler keeps 1.1 GB to 5.7 GB, and two builds at once need up to 1.2 GB to 1.9 GB.

## Where the time goes

One line changed, without a daemon and then with a warm one:

|  | Java, first | warm | Service, first | warm |
|---|---|---|---|---|
| Starting the client | 0.94 s | 0.89 s | 1.0 s | 0.86 s |
| Starting the daemon | 2.1 s | 0.00 s | 2.4 s | 0.00 s |
| Loading the saved configuration | 3.5 s | 0.08 s | 4.0 s | 0.11 s |
| Tasks | 2.6 s | 0.24 s | 14 s | 0.73 s |
| Finishing | 0.46 s | 0.06 s | 0.66 s | 0.06 s |

Even with a warm daemon, 0.86 s to 0.89 s of every build goes to starting the small client program, so a native client would help every build.

The first build of a new daemon, seen from inside the JVM:

|  | First | Warm | JVM start | Class loading | Slow new code | Classes |
|---|---|---|---|---|---|---|
| `help`, empty | 6.7 s | 1.2 s | 0.10 s | 2.8 s | 2.5 s | 13,129 |
| `help`, empty, with the cache | 4.7 s | 0.86 s | 0.11 s | 1.5 s | 2.2 s | 12,524 |
| One line, Java | 9.1 s | 1.4 s | 0.09 s | 3.1 s | 4.6 s | 14,664 |
| One line, Java, with the cache | 8.2 s | 1.2 s | 0.12 s | 2.1 s | 4.8 s | 14,577 |
| One line, service | 23 s | 2.6 s | 0.10 s | 5.3 s | 15 s | 19,368 |
| One line, service, with the cache | 15 s | 2.4 s | 0.12 s | 3.4 s | 9.4 s | 18,648 |

"Slow new code" is what remains of the difference between the first and the warm build. Class loading is summed over the threads of the daemon. These runs were made apart from the others, so the times differ a little.

## What the cheap rivals reach

| One line changed, no daemon | Empty, `help` | Java | Service |
|---|---|---|---|
| Stock | 6.5 s | 9.6 s | 22 s |
| Only the fast compiler of the JVM | 6.6 s | 8.6 s | 18 s |
| Cache of JDK 25 | 4.7 s | 7.3 s | 14 s |
| Cache of JDK 25, only the fast compiler | 4.6 s | 7.1 s | 14 s |
| Cache of JDK 27 | 4.4 s | 8.0 s | 16 s |

| Clean build, no daemon | Java | Service |
|---|---|---|
| Stock | 23 s | 105 s |
| Only the fast compiler of the JVM | 21 s | 88 s |
| Cache of JDK 25 | 18 s | 83 s |
| Cache of JDK 25, only the fast compiler | 19 s | 83 s |
| Cache of JDK 27 | 19 s | 76 s |

The cache belongs to one JDK and one class path, and here it was trained on the measured project itself, its best case. It takes 122 MB to 298 MB per project.

Two more were tried and do not work with the stock daemon. The older class data sharing refuses programs with a Java agent, and the daemon has one: `Must enable AllowArchivingWithJavaAgent in order to run Java agent during CDS dumping`. CRaC, a snapshot of a running JVM, refuses while the daemon holds files and connections open: `CheckpointOpenFileException: /home/caches/9.9.4/fileContent/fileContent.lock`.
