package org.gradle.internal.sfah;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;

/**
 * Репозиторий worktree.
 *
 * @param folder корень worktree
 * @param own служебная папка самого worktree: в ней HEAD и index. У главного это .git, у остальных .git/worktrees/имя
 * @param common папка, общая для всех worktree
 */
public record Repository(Path folder, Path own, Path common) {
    /** Плагины, которые читают .git сами, в главном worktree и в остальных находят разное. */
    public boolean isMain() {
        return own.equals(common);
    }

    /** @return null вне git. */
    public static Repository of(Path folder) throws IOException {
        for (Path at = folder.toRealPath(); at != null; at = at.getParent()) {
            Path git = at.resolve(".git");
            if (Files.isDirectory(git)) {
                return new Repository(at, git, git);
            }
            if (Files.isRegularFile(git)) {
                String line = Files.readString(git).trim();
                if (!line.startsWith("gitdir: ")) {
                    return null;
                }
                Path own = at.resolve(line.substring("gitdir: ".length())).normalize();
                Path common = own.resolve("commondir");
                return new Repository(at, own, Files.exists(common) ? own.resolve(Files.readString(common).trim()).toRealPath() : own);
            }
        }
        return null;
    }
}
