package io.github.nickliapin.tdc.lib;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Comparator;
import java.util.LinkedHashSet;
import java.util.Set;
import java.util.stream.Stream;

/**
 * The files a run makes for itself, and their removal however the run ends.
 *
 * <p>A hunt for repeated records over a large run keeps its piles on disk, and {@code -o} is
 * written beside its destination first. Both are gone when the run finishes or fails: the code that
 * made them removes them. A run stopped from outside, by Ctrl-C or a {@code kill}, never gets there,
 * so everything of the kind is written down here, and what is left of it goes when the JVM shuts
 * down.
 *
 * <p>The folders go where the system keeps temporary files and never beside the config: a config may
 * sit in a folder that cannot be written to, and the rows must not depend on that.
 */
public final class Scratch {
  private static final Set<Path> HELD = new LinkedHashSet<>();
  private static boolean watched;
  private static boolean stopped;

  private Scratch() {}

  /** {@code path} goes with the run if it is stopped before {@link #release}. */
  public static void hold(Path path) {
    synchronized (HELD) {
      watch();
      HELD.add(path);
    }
  }

  /** To be called before anything is made: what is made once the JVM shuts down is not removed. */
  private static void watch() {
    if (!watched) {
      watched = true;
      try {
        Runtime.getRuntime().addShutdownHook(new Thread(Scratch::removeAll, "tdcv2-clean-up"));
      } catch (IllegalStateException e) {
        stopped = true; // shutting down already
      }
    }
    waitIfStopped();
  }

  /** Work that makes a file. */
  @FunctionalInterface
  public interface Step<T> {
    T run() throws IOException;
  }

  /**
   * Runs {@code step}, and a stop waits for its end. One that came after a file was made and before
   * it was written down here left the file.
   */
  public static <T> T inOneStep(Step<T> step) throws IOException {
    synchronized (HELD) {
      watch();
      return step.run();
    }
  }

  /** {@code path} is gone, or is the run's output now: nothing is to be removed. */
  public static void release(Path path) {
    synchronized (HELD) {
      waitIfStopped();
      HELD.remove(path);
    }
  }

  /** The rest of a run that is being stopped is not to meet files that are gone. */
  private static void waitIfStopped() {
    while (stopped) {
      try {
        HELD.wait();
      } catch (InterruptedException e) {
        // The JVM is on its way out, whatever anybody asks of this thread.
      }
    }
  }

  private static void removeAll() {
    synchronized (HELD) {
      stopped = true;
      for (Path path : HELD) {
        // A file still being written into a folder can keep it from going at the first try.
        for (int attempt = 0; attempt < 20 && !remove(path); attempt++) {
          try {
            Thread.sleep(5);
          } catch (InterruptedException e) {
            break;
          }
        }
      }
    }
  }

  /** The file, or the folder and all in it; whether it is gone. */
  private static boolean remove(Path path) {
    if (Files.notExists(path)) {
      return true;
    }
    try (Stream<Path> inside = Files.walk(path)) {
      for (Path each : inside.sorted(Comparator.reverseOrder()).toList()) {
        Files.deleteIfExists(each);
      }
      return true;
    } catch (IOException | UncheckedIOException e) {
      return false;
    }
  }

  /**
   * Where the system keeps temporary files.
   *
   * <p>The JVM reads {@code TMPDIR} on no system, so it is read here, as the other implementations
   * read it, unless {@code -Djava.io.tmpdir} says something of its own.
   */
  static Path root(String property, String variable) {
    boolean systemsOwn = property.matches("/tmp|/var/folders/[^/]+/[^/]+/T/?");
    return Path.of(systemsOwn && variable != null && !variable.isEmpty() ? variable : property);
  }

  /**
   * A folder of the run's own among the system's temporary files, made when it is first asked for.
   */
  public static final class Folder implements AutoCloseable {
    private final String prefix;
    private Path path;

    public Folder(String prefix) {
      this.prefix = prefix;
    }

    public Path path() {
      if (path == null) {
        Path root = root(System.getProperty("java.io.tmpdir"), System.getenv("TMPDIR"));
        try {
          path =
              inOneStep(
                  () -> {
                    Path made = Files.createTempDirectory(root, prefix);
                    hold(made);
                    return made;
                  });
        } catch (IOException e) {
          boolean windows = System.getProperty("os.name").startsWith("Windows");
          throw new IllegalStateException(
              "cannot write temporary files to \"" + root + "\" — set "
                  + (windows ? "TEMP" : "TMPDIR") + " to a folder that can be written to");
        }
      }
      return path;
    }

    @Override
    public void close() {
      if (path != null) {
        remove(path);
        release(path);
        path = null;
      }
    }
  }
}
