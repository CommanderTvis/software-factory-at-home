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

/** An executable file with a value of the configuration. */
@DisableCachingByDefault(because = "Not worth caching")
public abstract class Launcher extends DefaultTask {
    @Input
    public abstract Property<String> getText();

    @OutputFile
    public abstract RegularFileProperty getOutput();

    @TaskAction
    public void run() throws IOException {
        File file = getOutput().get().getAsFile();
        Files.writeString(file.toPath(), "#!/bin/sh\necho " + getText().get() + "\n");
        file.setExecutable(true);
    }
}
