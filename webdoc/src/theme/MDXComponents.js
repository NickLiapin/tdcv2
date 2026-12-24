import MDXComponents from "@theme-original/MDXComponents";

import ReleasePages from "@site/src/components/ReleasePages";

// What a page can use without importing it. `ReleasePages` is put into the page by
// `plugins/remark-release-pages.mjs`, so no page could import it.
export default { ...MDXComponents, ReleasePages };
