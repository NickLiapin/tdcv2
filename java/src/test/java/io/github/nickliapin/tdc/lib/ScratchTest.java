package io.github.nickliapin.tdc.lib;

import static org.junit.jupiter.api.Assertions.assertEquals;

import java.nio.file.Path;
import org.junit.jupiter.api.Test;

/** Which folder is the system's one for temporary files. */
class ScratchTest {

  @Test
  void theVariableIsReadWhereThePropertyIsTheSystemsOwn() {
    assertEquals(Path.of("/data/tmp"), Scratch.root("/tmp", "/data/tmp"));
    assertEquals(Path.of("/data/tmp"), Scratch.root("/var/folders/q1/abc/T/", "/data/tmp"));
  }

  @Test
  void aPropertySetForTheJvmComesFirst() {
    assertEquals(Path.of("/fast"), Scratch.root("/fast", "/data/tmp"));
    assertEquals(
        Path.of("/var/folders/q1/abc/T/mine"),
        Scratch.root("/var/folders/q1/abc/T/mine", "/data/tmp"));
  }

  @Test
  void withoutTheVariableThePropertyIsTheAnswer() {
    assertEquals(Path.of("/tmp"), Scratch.root("/tmp", null));
    assertEquals(Path.of("/tmp"), Scratch.root("/tmp", ""));
  }
}
