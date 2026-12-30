/**
 * Stands in for `html-minifier-terser`, which Docusaurus and html-webpack-plugin load and this
 * site never calls: `future.v4` in docusaurus.config.js has SWC minify the HTML.
 *
 * Every published version of the package (up to 8.0.0) has eight open advisories, GHSA-8hjf-fpv2-qp3w
 * and GHSA-fqqw-8w82-9whr among them, and none has a fix. Its successor, `html-minifier`, cannot take
 * the name: it has no CommonJS entry, and Docusaurus loads this one with `require`.
 *
 * Remove this folder, the dependency and the override once Docusaurus stops asking for the package.
 */
exports.minify = async () => {
  throw new Error(
    'html-minifier-terser is a stub here (webdoc/stubs/html-minifier-terser): ' +
      'the HTML is minified by SWC. Keep `future.faster.swcHtmlMinimizer` on.',
  );
};
