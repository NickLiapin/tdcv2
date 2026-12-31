package io.github.nickliapin.tdc.output;

import io.github.nickliapin.tdc.lib.Scratch;
import java.io.Closeable;
import java.io.IOException;
import java.io.OutputStream;
import java.nio.file.AtomicMoveNotSupportedException;
import java.nio.file.FileAlreadyExistsException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.StandardOpenOption;

/**
 * Writing a run's output so a failed run leaves the destination as it found it.
 *
 * <p>The output is written to {@code <path>.partial} beside the destination and moved over it only
 * on {@link #commit()}; closed without a commit, or stopped, the partial file is removed and the
 * destination is untouched. Two runs that write one destination at once have a partial file each —
 * the second takes {@code <path>.2.partial} — so neither can put its rows into the other's. The move
 * is within one directory, so within one filesystem, and therefore atomic: a reader sees the old
 * file or the new one, never half of either.
 *
 * <p>Measured before this class, on all five implementations: a run that failed with {@code -o
 * out.csv} destroyed an existing {@code out.csv} — four truncated it to nothing, one deleted it.
 *
 * <p>A symbolic link is resolved first and its TARGET written, so the link stays a link. A
 * destination that exists and is not a regular file ({@code -o /dev/stdout}, a named pipe) cannot
 * be replaced by a move, so it is written directly, by the name it was given — and so is one whose
 * directory refuses a file beside it ({@code /dev/stdout} redirected to a file resolves to {@code
 * /dev/fd/1}). Both are written exactly as they were before this class.
 */
public final class AtomicFile implements Closeable {
  private final OutputStream out;
  private final Path temp;
  private final Path target;
  private boolean done;

  private AtomicFile(OutputStream out, Path temp, Path target) {
    this.out = out;
    this.temp = temp;
    this.target = target;
  }

  /** The partial file beside a destination: the {@code n}th, when earlier ones are other runs'. */
  public static Path partialPath(Path path, int n) {
    return path.resolveSibling(path.getFileName() + (n == 1 ? "" : "." + n) + ".partial");
  }

  /** Open {@code path} for a run's output. */
  public static AtomicFile open(Path path) throws IOException {
    boolean exists = Files.exists(path);
    // What a link leads to is asked before its name is: on Linux /dev/stdout leads to a pipe, and
    // the name behind it, /proc/self/fd/pipe:[22826], is no file.
    boolean replaceable = !exists || Files.isRegularFile(path);
    Path target = exists && replaceable ? path.toRealPath() : path;
    if (replaceable) {
      for (int n = 1; ; n++) {
        Path temp = partialPath(target, n);
        OutputStream out;
        try {
          // Made here or not at all: a file already there is another run's.
          out =
              Scratch.inOneStep(
                  () -> {
                    OutputStream made =
                        Files.newOutputStream(
                            temp, StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE);
                    Scratch.hold(temp);
                    return made;
                  });
        } catch (FileAlreadyExistsException e) {
          continue;
        } catch (IOException e) {
          // No file can be made beside it: written in place, below.
          break;
        }
        if (exists) {
          keepPermissions(target, temp);
        }
        return new AtomicFile(out, temp, target);
      }
    }
    return new AtomicFile(Files.newOutputStream(path), null, target);
  }

  /** A file written again stays as closed, or as open, as it was. */
  private static void keepPermissions(Path target, Path temp) {
    try {
      Files.setPosixFilePermissions(temp, Files.getPosixFilePermissions(target));
    } catch (IOException | UnsupportedOperationException e) {
      // Windows, and a filesystem without permissions, have none to keep.
    }
  }

  /** Where the output goes until it is committed. */
  public OutputStream stream() {
    return out;
  }

  /** The finished output takes the destination's place. */
  public void commit() throws IOException {
    out.close();
    done = true;
    if (temp == null) {
      return;
    }
    Scratch.inOneStep(
        () -> {
          // First, or the name would be free for another run while this one still meant to remove it.
          Scratch.release(temp);
          try {
            moveOver();
          } catch (IOException e) {
            Files.deleteIfExists(temp);
            throw e;
          }
          return null;
        });
  }

  private void moveOver() throws IOException {
    try {
      Files.move(
          temp, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
    } catch (AtomicMoveNotSupportedException e) {
      Files.move(temp, target, StandardCopyOption.REPLACE_EXISTING);
    }
  }

  /** Without a commit: the partial file goes, and the destination stays as it was. */
  @Override
  public void close() throws IOException {
    if (done) {
      return;
    }
    done = true;
    try {
      out.close();
    } finally {
      if (temp != null) {
        Files.deleteIfExists(temp);
        Scratch.release(temp);
      }
    }
  }
}
