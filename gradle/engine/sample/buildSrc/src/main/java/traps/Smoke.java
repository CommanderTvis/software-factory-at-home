package traps;

import org.gradle.api.DefaultTask;
import org.gradle.api.file.RegularFileProperty;
import org.gradle.api.provider.Property;
import org.gradle.api.tasks.*;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;

/** A check of a plugin: it promises that its inputs are complete and reads a file outside the project. */
@CacheableTask
public abstract class Smoke extends DefaultTask implements VerificationTask {
    @Input
    public abstract Property<String> getFolder();

    @OutputFile
    public abstract RegularFileProperty getOutput();

    @TaskAction
    public void run() throws IOException {
        Files.writeString(getOutput().get().getAsFile().toPath(), Files.readString(new File(getFolder().get(), "../outside.txt").toPath()));
    }
}
