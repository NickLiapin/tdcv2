/**
 * Split the "What's new: earlier versions" page into numbered pages on the site.
 *
 * The page is one file per language with one `## <date> — version x.y.z` heading per release,
 * and it stays that way: the GitHub copy in `docs/`, the release checks and the translation
 * checks all read it as plain Markdown. Only the site turns the pages. This plugin wraps
 * every heading and what follows it in a `<section>`, and all sections in `<ReleasePages>`
 * (`src/components/ReleasePages`), which shows a few at a time.
 *
 * It runs after Docusaurus's own plugins, so every heading already has its id and the table
 * of contents already lists every release.
 */

const PAGED = /[/\\]whats-new-archive\.mdx$/;

export default function remarkReleasePages() {
  return (tree, file) => {
    if (!PAGED.test(file.path ?? '')) return;
    const first = tree.children.findIndex(isRelease);
    if (first < 0) return;

    const sections = [];
    for (const node of tree.children.slice(first)) {
      if (isRelease(node)) sections.push(section(node.data.hProperties.id));
      sections.at(-1).children.push(node);
    }
    tree.children.splice(first, tree.children.length, {
      type: 'mdxJsxFlowElement',
      name: 'ReleasePages',
      attributes: [],
      children: sections,
    });
  };
}

const isRelease = (node) => node.type === 'heading' && node.depth === 2;

const section = (id) => ({
  type: 'mdxJsxFlowElement',
  name: 'section',
  attributes: [{ type: 'mdxJsxAttribute', name: 'data-release', value: id }],
  children: [],
});
