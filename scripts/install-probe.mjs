/**
 * The config every install check runs, and the names it has to print.
 *
 * The answer is written down rather than computed, because an install check must not need a
 * second implementation beside it. It used to be written down in each check, where nothing
 * read it between releases: a change that moved the values left it stale until the day of the
 * release. `typescript/test/cli/install-probe.test.ts` compares it with the reference on every run.
 */

/** A pack address needs both things a package can forget: the parser, and the starter packs. */
export const CONFIG =
  '<tdc><env count="3" seed="s" local="en"><sequence name="V">' +
  '<gen type="template" value="person.lastName"/></sequence></env>' +
  '<block><line><data>${{V}}</data></line></block></tdc>';

/** The three rows, on one line. */
export const EXPECTED = 'Wade Coleman Donovan';
