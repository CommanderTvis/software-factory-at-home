package app;

import java.nio.file.Files;
import java.nio.file.Path;

/** Copies a file that lies outside the project, and nobody declares it. */
public final class Look {
    public static String at() throws Exception {
        return Files.readString(Path.of("../../outside.txt")).trim();
    }

    public static void main(String[] arguments) throws Exception {
        Files.writeString(Path.of(arguments[0]), at() + "\n");
    }
}
