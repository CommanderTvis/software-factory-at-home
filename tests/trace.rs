//! Прямые проверки библиотеки слежки (`engine/trace`): перехват файловых, каталожных, сетевых и системных вызовов на Linux и macOS.
#![cfg(any(target_os = "linux", target_os = "macos"))]

mod common;

use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

use tempfile::TempDir;

const TRACER: (&str, &str) = if cfg!(target_os = "macos") {
    ("libsfah_trace.dylib", "DYLD_INSERT_LIBRARIES")
} else {
    ("libsfah_trace.so", "LD_PRELOAD")
};

fn tracer_path() -> PathBuf {
    let workers = common::dist_program()
        .parent()
        .unwrap()
        .join("../libexec/sfah/workers");
    if let Ok(entries) = fs::read_dir(&workers)
        && let Some(found) = entries
            .flatten()
            .map(|entry| entry.path().join(TRACER.0))
            .find(|library| library.is_file())
    {
        return found;
    }
    let fallback = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("target/trace/release")
        .join(TRACER.0);
    assert!(
        fallback.is_file(),
        "tracer library not found in {} or {}",
        workers.display(),
        fallback.display()
    );
    fallback
}

/// Собирает небольшую программу на C во временной папке, запускает её под слежкой и возвращает множество записей (`r/путь`, `w/путь`, ...).
fn run_probe(source: &str, extra_flags: &[&str], work: &Path) -> (String, HashSet<String>) {
    let dir = TempDir::new().unwrap();
    let code = dir.path().join("probe.c");
    let bin = dir.path().join("probe");
    let traces = dir.path().join("traces");
    fs::create_dir(&traces).unwrap();
    fs::write(&code, source).unwrap();

    let compile = Command::new("cc")
        .arg("-O1")
        .args(extra_flags)
        .args([code.to_str().unwrap(), "-o", bin.to_str().unwrap()])
        .output()
        .unwrap();
    assert!(
        compile.status.success(),
        "cc failed:\n{}",
        String::from_utf8_lossy(&compile.stderr)
    );

    let run = Command::new(&bin)
        .arg(work)
        .env(TRACER.1, tracer_path())
        .env("SFAH_TRACE_DIR", &traces)
        .output()
        .unwrap();
    assert!(
        run.status.success(),
        "probe failed ({:?}):\nstdout: {}\nstderr: {}",
        run.status,
        String::from_utf8_lossy(&run.stdout),
        String::from_utf8_lossy(&run.stderr),
    );

    let mut records = HashSet::new();
    for entry in fs::read_dir(&traces).unwrap() {
        let bytes = fs::read(entry.unwrap().path()).unwrap();
        for part in bytes.split(|byte| *byte == 0) {
            if !part.is_empty() {
                records.insert(String::from_utf8_lossy(part).into_owned());
            }
        }
    }
    (String::from_utf8_lossy(&run.stdout).into_owned(), records)
}

fn has(records: &HashSet<String>, kind: char, path: &Path) -> bool {
    let target = format!("{kind}{}", path.display());
    records.contains(&target)
}

/// Временные папки и файлы из mkdtemp/mkstemp/mkstemps/mkostemp/mkostemps пишутся в запись с настоящим именем, а не с XXXXXX.
#[test]
fn trace_records_temp_files_and_directories() {
    let temp = TempDir::new().unwrap();
    let work = common::real(temp.path());
    let (stdout, records) = run_probe(
        r#"
#define _GNU_SOURCE
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

int main(int argc, char **argv) {
    char p1[512], p2[512], p3[512], p4[512], p5[512];
    snprintf(p1, sizeof(p1), "%s/dir-XXXXXX", argv[1]);
    snprintf(p2, sizeof(p2), "%s/f1-XXXXXX", argv[1]);
    snprintf(p3, sizeof(p3), "%s/f2-XXXXXX.tmp", argv[1]);
    snprintf(p4, sizeof(p4), "%s/f3-XXXXXX", argv[1]);
    snprintf(p5, sizeof(p5), "%s/f4-XXXXXX.bin", argv[1]);

    if (!mkdtemp(p1)) return 1;
    int fd2 = mkstemp(p2); if (fd2 < 0) return 2; close(fd2);
    int fd3 = mkstemps(p3, 4); if (fd3 < 0) return 3; close(fd3);
    int fd4 = mkostemp(p4, O_CLOEXEC); if (fd4 < 0) return 4; close(fd4);
    int fd5 = mkostemps(p5, 4, O_CLOEXEC); if (fd5 < 0) return 5; close(fd5);

    printf("%s\n%s\n%s\n%s\n%s\n", p1, p2, p3, p4, p5);
    return 0;
}
"#,
        &[],
        &work,
    );
    let paths: Vec<PathBuf> = stdout.lines().map(PathBuf::from).collect();
    assert_eq!(paths.len(), 5, "{stdout}");
    for path in &paths {
        assert!(
            has(&records, 'w', path),
            "missing w for {} in {:?}",
            path.display(),
            records
        );
        assert!(!path.to_string_lossy().contains("XXXXXX"));
    }
}

/// fdopendir на дескрипторе, открытом без O_DIRECTORY, и glob записывают перечисление папки (`d`).
#[test]
fn trace_records_fdopendir_and_glob() {
    let temp = TempDir::new().unwrap();
    let work = common::real(temp.path());
    let dir_fd = work.join("by_fd");
    let dir_glob = work.join("by_glob");
    fs::create_dir(&dir_fd).unwrap();
    fs::create_dir(&dir_glob).unwrap();
    fs::write(dir_glob.join("a.txt"), "hi").unwrap();

    let (_, records) = run_probe(
        r#"
#include <dirent.h>
#include <fcntl.h>
#include <glob.h>
#include <stdio.h>
#include <unistd.h>

int main(int argc, char **argv) {
    char p1[512], p2[512];
    snprintf(p1, sizeof(p1), "%s/by_fd", argv[1]);
    snprintf(p2, sizeof(p2), "%s/by_glob/*.txt", argv[1]);

    // Намеренно без O_DIRECTORY: без перехвата fdopendir слежка видела бы только `r`.
    int fd = open(p1, O_RDONLY);
    if (fd < 0) return 1;
    DIR *d = fdopendir(fd);
    if (!d) return 2;
    closedir(d);

    glob_t g;
    if (glob(p2, 0, NULL, &g) != 0) return 3;
    globfree(&g);
    return 0;
}
"#,
        &[],
        &work,
    );
    assert!(
        has(&records, 'd', &dir_fd),
        "missing d for {} in {:?}",
        dir_fd.display(),
        records
    );
    assert!(
        has(&records, 'd', &dir_glob),
        "missing d for {} in {:?}",
        dir_glob.display(),
        records
    );
}

/// mkfifo, statfs, statvfs, pathconf, lutimes и posix_spawn_file_actions_addopen оставляют след, а sendto/sendmsg отмечают сеть.
#[test]
fn trace_records_metadata_spawn_addopen_and_udp() {
    let temp = TempDir::new().unwrap();
    let work = common::real(temp.path());
    let link_target = work.join("target.txt");
    let symlink_path = work.join("link.txt");
    let stat_file = work.join("stat.txt");
    let fifo_path = work.join("pipe.fifo");
    let spawn_out = work.join("spawned.out");
    fs::write(&link_target, "x").unwrap();
    fs::write(&stat_file, "y").unwrap();
    std::os::unix::fs::symlink(&link_target, &symlink_path).unwrap();

    let (_, records) = run_probe(
        r#"
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <spawn.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <sys/time.h>
#include <sys/wait.h>
#include <unistd.h>
#ifdef __APPLE__
#include <sys/mount.h>
#else
#include <sys/vfs.h>
#endif

extern char **environ;

int main(int argc, char **argv) {
    char fifo[512], st[512], linkp[512], out[512];
    snprintf(fifo, sizeof(fifo), "%s/pipe.fifo", argv[1]);
    snprintf(st, sizeof(st), "%s/stat.txt", argv[1]);
    snprintf(linkp, sizeof(linkp), "%s/link.txt", argv[1]);
    snprintf(out, sizeof(out), "%s/spawned.out", argv[1]);

    if (mkfifo(fifo, 0600) != 0) return 1;
    struct statfs sfs;
    if (statfs(st, &sfs) != 0) return 2;
    struct statvfs svfs;
    if (statvfs(st, &svfs) != 0) return 3;
    (void)pathconf(st, _PC_NAME_MAX);
    struct timeval tv[2] = { { 1700000000, 0 }, { 1700000000, 0 } };
    if (lutimes(linkp, tv) != 0) return 4;

    posix_spawn_file_actions_t actions;
    posix_spawn_file_actions_init(&actions);
    if (posix_spawn_file_actions_addopen(&actions, 1, out, O_WRONLY | O_CREAT | O_TRUNC, 0600) != 0) return 5;
    pid_t pid = 0;
    char *child[] = { "/usr/bin/true", NULL };
    if (access("/usr/bin/true", X_OK) != 0) child[0] = "/bin/true";
    if (posix_spawn(&pid, child[0], &actions, NULL, child, environ) == 0) {
        int status = 0;
        waitpid(pid, &status, 0);
    }
    posix_spawn_file_actions_destroy(&actions);

    int sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (sock >= 0) {
        struct sockaddr_in addr;
        memset(&addr, 0, sizeof(addr));
        addr.sin_family = AF_INET;
        addr.sin_port = htons(9);
        addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        const char msg[1] = { 'x' };
        (void)sendto(sock, msg, 1, 0, (struct sockaddr *)&addr, sizeof(addr));
        close(sock);
    }
    return 0;
}
"#,
        &[],
        &work,
    );
    assert!(has(&records, 'w', &fifo_path), "{records:?}");
    assert!(has(&records, 's', &stat_file), "{records:?}");
    assert!(has(&records, 'w', &symlink_path), "{records:?}");
    assert!(has(&records, 'w', &spawn_out), "{records:?}");
    assert!(records.contains("n/network"), "{records:?}");
}

/// На Linux copy_file_range и renameat2(RENAME_EXCHANGE) отмечают оба файла.
#[test]
#[cfg(target_os = "linux")]
fn trace_records_linux_copy_and_exchange() {
    let temp = TempDir::new().unwrap();
    let work = common::real(temp.path());
    let src = work.join("src.bin");
    let dst = work.join("dst.bin");
    let left = work.join("left.txt");
    let right = work.join("right.txt");
    fs::write(&src, "hello").unwrap();
    fs::write(&dst, "").unwrap();
    fs::write(&left, "L").unwrap();
    fs::write(&right, "R").unwrap();

    let (_, records) = run_probe(
        r#"
#define _GNU_SOURCE
#include <fcntl.h>
#include <stdio.h>
#include <unistd.h>

int main(int argc, char **argv) {
    char a[512], b[512], l[512], r[512];
    snprintf(a, sizeof(a), "%s/src.bin", argv[1]);
    snprintf(b, sizeof(b), "%s/dst.bin", argv[1]);
    snprintf(l, sizeof(l), "%s/left.txt", argv[1]);
    snprintf(r, sizeof(r), "%s/right.txt", argv[1]);

    int in = open(a, O_RDONLY);
    int out = open(b, O_WRONLY);
    if (in < 0 || out < 0) return 1;
    if (copy_file_range(in, NULL, out, NULL, 5, 0) < 0) return 2;
    close(in);
    close(out);

    if (renameat2(AT_FDCWD, l, AT_FDCWD, r, RENAME_EXCHANGE) != 0) return 3;
    return 0;
}
"#,
        &[],
        &work,
    );
    assert!(has(&records, 'r', &src), "{records:?}");
    assert!(has(&records, 'w', &dst), "{records:?}");
    assert!(has(&records, 'w', &left), "{records:?}");
    assert!(has(&records, 'w', &right), "{records:?}");
}

/// На macOS проверяются вызовы $NOCANCEL, $DARWIN_EXTSN, xattr, chflags, fcopyfile, fts_open, getattrlistbulk, removefile, renamex_np и dlopen.
#[test]
#[cfg(target_os = "macos")]
fn trace_records_macos_specific_calls() {
    let temp = TempDir::new().unwrap();
    let work = common::real(temp.path());
    let f_nocancel = work.join("nocancel.txt");
    let f_openat = work.join("openat.txt");
    let f_creat = work.join("creat.txt");
    let f_fopen = work.join("fopen.txt");
    let f_xattr = work.join("xattr.txt");
    let f_flags = work.join("flags.txt");
    let f_copy_src = work.join("copy_src.txt");
    let f_copy_dst = work.join("copy_dst.txt");
    let f_swap_a = work.join("swap_a.txt");
    let f_swap_b = work.join("swap_b.txt");
    let f_rm = work.join("removed.txt");
    let d_fts = work.join("fts_dir");
    let d_bulk = work.join("bulk_dir");
    let dylib_src = work.join("tiny.c");
    let dylib_path = work.join("libtiny.dylib");

    fs::write(&f_xattr, "x").unwrap();
    fs::write(&f_flags, "f").unwrap();
    fs::write(&f_copy_src, "copy").unwrap();
    fs::write(&f_swap_a, "A").unwrap();
    fs::write(&f_swap_b, "B").unwrap();
    fs::write(&f_rm, "rm").unwrap();
    fs::create_dir(&d_fts).unwrap();
    fs::create_dir(&d_bulk).unwrap();
    fs::write(&dylib_src, "int sfah_tiny(void) { return 42; }\n").unwrap();
    let build_dylib = Command::new("cc")
        .args([
            "-shared",
            "-o",
            dylib_path.to_str().unwrap(),
            dylib_src.to_str().unwrap(),
        ])
        .status()
        .unwrap();
    assert!(build_dylib.success());

    let (_, records) = run_probe(
        r#"
#define __DARWIN_NON_CANCELABLE 1
#define _DARWIN_C_SOURCE 1
#include <arpa/inet.h>
#include <copyfile.h>
#include <dlfcn.h>
#include <fcntl.h>
#include <fts.h>
#include <netinet/in.h>
#include <removefile.h>
#include <stdio.h>
#include <string.h>
#include <sys/attr.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/xattr.h>
#include <unistd.h>

int main(int argc, char **argv) {
    char p[512], q[512];
    snprintf(p, sizeof(p), "%s/nocancel.txt", argv[1]);
    int fd = open(p, O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (fd < 0) return 1;
    close(fd);

    snprintf(p, sizeof(p), "%s/openat.txt", argv[1]);
    fd = openat(AT_FDCWD, p, O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (fd < 0) return 10;
    close(fd);

    snprintf(p, sizeof(p), "%s/creat.txt", argv[1]);
    fd = creat(p, 0600);
    if (fd < 0) return 2;
    close(fd);

    snprintf(p, sizeof(p), "%s/fopen.txt", argv[1]);
    FILE *fp = fopen(p, "w");
    if (!fp) return 3;
    fclose(fp);

    snprintf(p, sizeof(p), "%s/xattr.txt", argv[1]);
    setxattr(p, "user.sfah", "1", 1, 0, 0);
    char buf[16];
    getxattr(p, "user.sfah", buf, sizeof(buf), 0, 0);
    listxattr(p, buf, sizeof(buf), 0);
    removexattr(p, "user.sfah", 0);

    snprintf(p, sizeof(p), "%s/flags.txt", argv[1]);
    lchflags(p, 0);

    snprintf(p, sizeof(p), "%s/copy_src.txt", argv[1]);
    snprintf(q, sizeof(q), "%s/copy_dst.txt", argv[1]);
    int in = open(p, O_RDONLY);
    int out = open(q, O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (in < 0 || out < 0) return 4;
    fcopyfile(in, out, NULL, COPYFILE_DATA);
    close(in);
    close(out);

    snprintf(p, sizeof(p), "%s/swap_a.txt", argv[1]);
    snprintf(q, sizeof(q), "%s/swap_b.txt", argv[1]);
    if (renamex_np(p, q, RENAME_SWAP) != 0) return 5;

    snprintf(p, sizeof(p), "%s/removed.txt", argv[1]);
    if (removefile(p, NULL, 0) != 0) return 6;

    snprintf(p, sizeof(p), "%s/fts_dir", argv[1]);
    char *roots[2] = { p, NULL };
    FTS *fts = fts_open(roots, FTS_PHYSICAL | FTS_NOCHDIR, NULL);
    if (!fts) return 7;
    fts_close(fts);

    snprintf(p, sizeof(p), "%s/bulk_dir", argv[1]);
    int dfd = open(p, O_RDONLY);
    if (dfd < 0) return 8;
    struct attrlist al;
    memset(&al, 0, sizeof(al));
    al.bitmapcount = ATTR_BIT_MAP_COUNT;
    al.commonattr = ATTR_CMN_RETURNED_ATTRS | ATTR_CMN_NAME;
    char bulk[512];
    (void)getattrlistbulk(dfd, &al, bulk, sizeof(bulk), 0);
    close(dfd);

    snprintf(p, sizeof(p), "%s/libtiny.dylib", argv[1]);
    void *h = dlopen(p, RTLD_NOW);
    if (!h) return 9;
    dlclose(h);

    int sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (sock >= 0) {
        struct sockaddr_in addr;
        memset(&addr, 0, sizeof(addr));
        addr.sin_family = AF_INET;
        addr.sin_port = htons(9);
        addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        char payload[1] = { 'x' };
        (void)sendto(sock, payload, 1, 0, (struct sockaddr *)&addr, sizeof(addr));
        struct iovec iov = { .iov_base = payload, .iov_len = 1 };
        struct msghdr msg;
        memset(&msg, 0, sizeof(msg));
        msg.msg_name = &addr;
        msg.msg_namelen = sizeof(addr);
        msg.msg_iov = &iov;
        msg.msg_iovlen = 1;
        (void)sendmsg(sock, &msg, 0);
        close(sock);
    }

    FILE *pp = popen("true", "r");
    if (pp) pclose(pp);

    return 0;
}
"#,
        &[],
        &work,
    );
    assert!(has(&records, 'w', &f_nocancel), "{records:?}");
    assert!(has(&records, 'w', &f_openat), "{records:?}");
    assert!(has(&records, 'w', &f_creat), "{records:?}");
    assert!(has(&records, 'w', &f_fopen), "{records:?}");
    assert!(has(&records, 'w', &f_xattr), "{records:?}");
    assert!(has(&records, 'r', &f_xattr), "{records:?}");
    assert!(has(&records, 'u', &f_flags), "{records:?}");
    assert!(has(&records, 'r', &f_copy_src), "{records:?}");
    assert!(has(&records, 'w', &f_copy_dst), "{records:?}");
    assert!(has(&records, 'w', &f_swap_a), "{records:?}");
    assert!(has(&records, 'w', &f_swap_b), "{records:?}");
    assert!(has(&records, 'u', &f_rm), "{records:?}");
    assert!(has(&records, 'd', &d_fts), "{records:?}");
    assert!(has(&records, 'd', &d_bulk), "{records:?}");
    assert!(has(&records, 'r', &dylib_path), "{records:?}");
    assert!(records.contains("n/network"), "{records:?}");
    assert!(records.contains("!/bin/sh"), "{records:?}");
}

/// Программа системы запускается из-под слежки любым вызовом и библиотеки не получает. На macOS без SIP она с ней не запускалась вовсе.
#[test]
#[cfg(target_os = "macos")]
fn trace_is_not_passed_to_system_programs() {
    let temp = TempDir::new().unwrap();
    let work = common::real(temp.path());
    let (stdout, records) = run_probe(
        r#"
#include <spawn.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/wait.h>
#include <unistd.h>

extern char **environ;

int main(void) {
    char *arguments[] = {"sh", "-c", "echo ${DYLD_INSERT_LIBRARIES-none} $KEPT", 0};
    setenv("KEPT", "kept", 1);
    for (int way = 0; way < 5; way++) {
        pid_t child = 0;
        int status = 0;
        if (way == 0 && posix_spawn(&child, "/bin/sh", 0, 0, arguments, environ)) return 1;
        if (way == 1 && posix_spawnp(&child, "sh", 0, 0, arguments, environ)) return 2;
        if (way > 1 && !(child = fork())) {
            if (way == 2) execve("/bin/sh", arguments, environ);
            if (way == 3) execv("/bin/sh", arguments);
            if (way == 4) execvp("sh", arguments);
            _exit(9);
        }
        if (waitpid(child, &status, 0) != child || status) return 10 + way;
    }
    execv("/no/such/program", arguments);
    puts(getenv("DYLD_INSERT_LIBRARIES") ? "still here" : "lost");
    return 0;
}
"#,
        &[],
        &work,
    );
    assert_eq!(stdout, format!("{}still here\n", "none kept\n".repeat(5)));
    assert!(has(&records, '!', Path::new("/bin/sh")), "{records:?}");
}
