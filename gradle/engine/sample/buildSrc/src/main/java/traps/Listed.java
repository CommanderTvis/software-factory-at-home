package traps;

import org.gradle.api.artifacts.transform.*;
import org.gradle.api.file.FileSystemLocation;
import org.gradle.api.provider.Provider;
import org.gradle.api.tasks.PathSensitive;
import org.gradle.api.tasks.PathSensitivity;

import java.io.File;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Files;

/** Turns a library into a file with its name, as the Android plugin unpacks an aar. */
@CacheableTransform
public abstract class Listed implements TransformAction<TransformParameters.None> {
    @InputArtifact
    @PathSensitive(PathSensitivity.NAME_ONLY)
    public abstract Provider<FileSystemLocation> getInput();

    @Override
    public void transform(TransformOutputs outputs) {
        String name = getInput().get().getAsFile().getName();
        File output = outputs.file(name + ".txt");
        try {
            Files.writeString(output.toPath(), name + "\n");
        } catch (IOException error) {
            throw new UncheckedIOException(error);
        }
    }
}
