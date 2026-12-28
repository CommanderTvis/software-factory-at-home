package org.gradle.internal.sfah;

/** Что лежит на полке рядом с файлами записи configuration cache. */
public final class Record {
    /** Состав записи. */
    public static final String VALUES = "values";
    /** Папка, соседям по которой годится запись. Нет файла — годится всем. */
    public static final String PARENT = "parent";
    /** Файлы, которые настройка создаёт в чистом worktree: без них запись не годится. */
    public static final String FILES = "files";
    /** Файлы, созданные настройкой с путём worktree внутри: при выдаче путь заменяется. */
    public static final String RELOCATED = "relocated";
    /** Запись от папки не зависит. Внутри — каким worktree она годится. */
    public static final String PROVEN = "proven";
    /** Запись не переносится. Внутри — причины. */
    public static final String REFUSED = "refused";

    /** Запись исходного worktree: вместо неё соседям достанется запись чистой копии. */
    public static final String CHECKED = "checked";

    public static final String ANY = "any";
    /** Всем, кроме главного. */
    public static final String LINKED = "linked";

    private Record() {
    }
}
