package traps;

import org.gradle.api.DefaultTask;
import org.gradle.api.file.ConfigurableFileCollection;
import org.gradle.api.file.RegularFileProperty;
import org.gradle.api.provider.Property;
import org.gradle.api.tasks.*;
import org.gradle.work.DisableCachingByDefault;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;

/** Writes where in the Gradle user home the transformed libraries are. The Android plugin fails if they are outside it. */
@DisableCachingByDefault(because = "Not worth caching")
public abstract class Transformed extends DefaultTask {
    @InputFiles
    @PathSensitive(PathSensitivity.NAME_ONLY)
    public abstract ConfigurableFileCollection getFiles();

    @Internal
    public abstract Property<String> getHome();

    @OutputFile
    public abstract RegularFileProperty getOutput();

    @TaskAction
    public void run() throws IOException {
        StringBuilder text = new StringBuilder();
        for (File file : getFiles()) {
            Path place = Path.of(getHome().get()).relativize(file.toPath());
            text.append(place.toString().replaceAll("[0-9a-f]{32}", "#")).append('\n');
        }
        Files.writeString(getOutput().get().getAsFile().toPath(), text);
    }
}
