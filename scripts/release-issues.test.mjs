// Which issues a release fixed, read from the commit messages between two tags. The words are
// GitHub's own closing keywords, so an issue counts here exactly when GitHub closed it.
import { test } from "node:test";
import assert from "node:assert/strict";

import { fixedIssues, entryMentions } from "./release-issues.mjs";

test("every closing keyword GitHub accepts, in any case, with or without a colon", () => {
  const messages = [
    "Refuse yyyy in date formats\n\nFixes #69",
    "close #1",
    "closes #2",
    "Closed #3",
    "fix #4",
    "FIXED #5",
    "resolve #6",
    "Resolves: #7",
    "resolved #8",
  ];
  assert.deepEqual(fixedIssues(messages), [1, 2, 3, 4, 5, 6, 7, 8, 69]);
});

test("several issues in one message, and the full issue URL", () => {
  assert.deepEqual(
    fixedIssues([
      "Fixes #12, fixes #10\n\nCloses https://github.com/NickLiapin/tdcv2/issues/11",
    ]),
    [10, 11, 12],
  );
});

test("a mention that does not close is not a fix", () => {
  assert.deepEqual(
    fixedIssues(["See #5", "Related to #6", "prefix #7", "bugfix #8"]),
    [],
  );
});

test("an issue fixed by two commits is listed once", () => {
  assert.deepEqual(fixedIssues(["Fixes #3", "Also fixes #3"]), [3]);
});

test("an entry mentions an issue as #N, not as part of a longer number", () => {
  const entry =
    "Dates refuse `yyyy` ([#69](https://github.com/NickLiapin/tdcv2/issues/69)).";
  assert.equal(entryMentions(entry, 69), true);
  assert.equal(entryMentions(entry, 6), false);
  assert.equal(entryMentions("see #690", 69), false);
});
