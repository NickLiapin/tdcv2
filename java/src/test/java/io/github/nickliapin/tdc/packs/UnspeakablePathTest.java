package io.github.nickliapin.tdc.packs;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNull;

import io.github.nickliapin.tdc.cli.Main;
import java.nio.file.Path;
import java.util.List;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

/**
 * A name the system does not allow a file to have is a file that is not there.
 *
 * <p>Java throws on such a name instead of answering "no". Windows forbids {@code ? : * | < >} and
 * the double quote, so a typo in a pack address, {@code value="person.last?ame"}, ended there in an
 * {@code InvalidPathException} where every other implementation reports TDC170 and the line. The
 * one character no system allows is NUL, which is what makes this run anywhere.
 */
class UnspeakablePathTest {

  @TempDir Path folder;

  @Test
  void aPackFolderDoesNotHaveIt() {
    PackSource packs = new PackSource.Directory(folder);
    assertFalse(packs.has("en/last\0ame.txt"));
    assertFalse(packs.hasTopLevel("e\0"));
    assertFalse(packs.hasCountry("u\0a"));
    assertNull(packs.locate("en/last\0ame.txt"));
  }

  @Test
  void theCommandLineSaysThereIsNoSuchConfig() {
    assertEquals(1, Main.run(List.of("a\0.tdc")));
    assertEquals(1, Main.run(List.of("check", "a\0.tdc")));
    assertEquals(1, Main.run(List.of("format", "a\0.tdc")));
  }
}
