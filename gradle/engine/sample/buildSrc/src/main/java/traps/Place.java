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

/** Its input is an absolute path, and its output keeps the name of the folder. */
@DisableCachingByDefault(because = "Not worth caching")
public abstract class Place extends DefaultTask {
    @Input
    public abstract Property<String> getFolder();

    @OutputFile
    public abstract RegularFileProperty getOutput();

    @TaskAction
    public void run() throws IOException {
        Files.writeString(getOutput().get().getAsFile().toPath(), new File(getFolder().get()).getName() + "\n");
    }
}
