package traps;

import org.gradle.api.DefaultTask;
import org.gradle.api.file.DirectoryProperty;
import org.gradle.api.file.RegularFileProperty;
import org.gradle.api.provider.Property;
import org.gradle.api.tasks.*;
import org.gradle.work.DisableCachingByDefault;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;

/** Promises that its inputs are all declared and writes the path of its own output. */
@DisableCachingByDefault(because = "Not worth caching")
public abstract class Itself extends DefaultTask {
    @InputFile
    @PathSensitive(PathSensitivity.NONE)
    public abstract RegularFileProperty getNames();

    @OutputFile
    public abstract RegularFileProperty getOutput();

    @TaskAction
    public void run() throws IOException {
        Files.writeString(getOutput().get().getAsFile().toPath(), getOutput().get().getAsFile().getPath() + "\n");
    }
}
