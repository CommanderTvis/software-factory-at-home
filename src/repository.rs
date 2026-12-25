//! Репозиторий git, к которому относится папка. Все его worktree, нынешние и будущие, узнаются по общей папке git.
//! git не запускается: те же несколько файлов читает и `sfah.targets` внутри MSBuild, и ответы должны совпадать.

use std::fs;
use std::path::{Component, Path, PathBuf};

use crate::paths;

#[derive(Debug, PartialEq)]
pub struct Repository {
    /// Общая папка git таким путём, каким его получит MSBuild: без `..`, но со ссылками.
    pub git: PathBuf,
    /// Она же без ссылок. Репозиторий один, каким бы путём в него ни вошли.
    pub real: PathBuf,
}

impl Repository {
    /// Репозиторий ближайшей сверху папки с `.git`. У подмодуля он свой. Вне git ответа нет.
    pub fn find(directory: &Path) -> Option<Self> {
        let git = directory.ancestors().find_map(|tree| {
            let entry = tree.join(".git");
            if entry.is_file() {
                // Второй worktree, подмодуль или --separate-git-dir: в файле путь к папке git.
                let text = fs::read_to_string(&entry).ok()?;
                Some(tree.join(text.replace("gitdir:", "").trim()))
            } else {
                entry.join("HEAD").is_file().then_some(entry)
            }
        })?;
        let git = match fs::read_to_string(git.join("commondir")) {
            Ok(common) => git.join(common.trim()),
            Err(_) => git,
        };
        let git = normal(&git);
        Some(Self {
            real: real(&git),
            git,
        })
    }
}

pub fn real(path: &Path) -> PathBuf {
    fs::canonicalize(path).map_or_else(|_| path.to_path_buf(), paths::plain)
}

/// Убирает `.` и `..` по тексту, как `Path.GetFullPath` в .NET.
fn normal(path: &Path) -> PathBuf {
    let mut result = PathBuf::new();
    for part in path.components() {
        match part {
            Component::CurDir => {}
            Component::ParentDir => {
                result.pop();
            }
            part => result.push(part),
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn worktrees_share_the_repository_and_a_submodule_does_not() {
        let temp = tempfile::tempdir().unwrap();
        let root = real(temp.path());
        let write = |path: &str, text: &str| {
            let path = root.join(path);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write("main/.git/HEAD", "");
        write("main/src/A.cs", "");
        write("main/.git/worktrees/second/commondir", "../..\n");
        let gitdir = root.join("main/.git/worktrees/second");
        write("second/.git", &format!("gitdir: {}\n", gitdir.display()));
        write("third/.git", "gitdir: ../main/.git/worktrees/second\n");
        write("main/.git/modules/sub/HEAD", "");
        write("main/sub/.git", "gitdir: ../.git/modules/sub\n");
        fs::create_dir(root.join("outside")).unwrap();

        let git = |path: &str| Repository::find(&root.join(path)).map(|found| found.git);
        let main = Some(root.join("main/.git"));
        assert_eq!(git("main/src"), main);
        assert_eq!(git("second"), main);
        assert_eq!(git("third"), main);
        assert_eq!(git("main/sub"), Some(root.join("main/.git/modules/sub")));
        assert_eq!(git("outside"), None);
    }
}
