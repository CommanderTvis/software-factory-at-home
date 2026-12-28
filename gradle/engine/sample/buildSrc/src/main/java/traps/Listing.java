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

/** One file for every line of the input. */
@DisableCachingByDefault(because = "Not worth caching")
public abstract class Listing extends DefaultTask {
    @InputFile
    @PathSensitive(PathSensitivity.NONE)
    public abstract RegularFileProperty getNames();

    @OutputDirectory
    public abstract DirectoryProperty getOutput();

    @TaskAction
    public void run() throws IOException {
        File folder = getOutput().get().getAsFile();
        for (File old : folder.listFiles()) {
            old.delete();
        }
        for (String name : Files.readAllLines(getNames().get().getAsFile().toPath())) {
            Files.writeString(new File(folder, name + ".txt").toPath(), name + "\n");
        }
    }
}
