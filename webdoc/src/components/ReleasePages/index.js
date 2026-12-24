import { Children, isValidElement, useEffect } from "react";

import Link from "@docusaurus/Link";
import { useLocation } from "@docusaurus/router";
import { translate } from "@docusaurus/Translate";
import useIsBrowser from "@docusaurus/useIsBrowser";
import clsx from "clsx";

import styles from "./styles.module.css";

// The releases of a "What's new" page, a few at a time, with page numbers below.
//
// `plugins/remark-release-pages.mjs` puts this around the page's `## …` entries, one
// `<section data-release="<heading id>">` each, so the page itself stays plain Markdown.
//
// The address says which page is open and nothing else does: `?page=2`, or `#<heading id>`,
// which opens the page that release is on. So the table of contents, a link from another
// page and the Back button all work.

const PER_PAGE = 5;

export default function ReleasePages({ children }) {
  const releases = Children.toArray(children).filter(isValidElement);
  const pages = Math.ceil(releases.length / PER_PAGE);

  // The built HTML knows no `?` and no `#`, so the first render in the browser must not
  // look at them either, or React finds a page that differs from the HTML.
  const isBrowser = useIsBrowser();
  const { hash, search } = useLocation();
  const target = isBrowser ? decodeURIComponent(hash.slice(1)) : "";
  const linked = releases.findIndex((r) => r.props["data-release"] === target);
  const asked = isBrowser ? Number(new URLSearchParams(search).get("page")) : 1;
  const page =
    linked >= 0
      ? Math.floor(linked / PER_PAGE) + 1
      : Number.isInteger(asked) && asked >= 1 && asked <= pages
        ? asked
        : 1;

  // Docusaurus scrolls to the heading before the page that holds it is shown.
  useEffect(() => {
    if (linked >= 0) document.getElementById(target)?.scrollIntoView();
  }, [linked, target]);

  const isOpen = (i) => Math.floor(i / PER_PAGE) + 1 === page;
  return (
    <>
      {isBrowser
        ? releases.filter((_, i) => isOpen(i))
        : // Every release is in the built HTML, where a search engine reads it.
          releases.map((release, i) => (
            <div key={release.key} hidden={!isOpen(i)}>
              {release}
            </div>
          ))}
      {pages > 1 && <Pages page={page} pages={pages} />}
    </>
  );
}

function Pages({ page, pages }) {
  const newer = translate({
    id: "theme.blog.paginator.newerEntries",
    message: "Newer entries",
  });
  const older = translate({
    id: "theme.blog.paginator.olderEntries",
    message: "Older entries",
  });
  return (
    <nav
      className={styles.pages}
      aria-label={translate({
        id: "theme.blog.paginator.navAriaLabel",
        message: "Blog list page navigation",
      })}
    >
      <ul className="pagination">
        {page > 1 && (
          <PageLink to={page - 1} label={newer}>
            «
          </PageLink>
        )}
        {Array.from({ length: pages }, (_, i) => (
          <PageLink key={i} to={i + 1} current={i + 1 === page}>
            {i + 1}
          </PageLink>
        ))}
        {page < pages && (
          <PageLink to={page + 1} label={older}>
            »
          </PageLink>
        )}
      </ul>
    </nav>
  );
}

function PageLink({ to, label, current = false, children }) {
  const { pathname } = useLocation();
  return (
    <li
      className={clsx(
        "pagination__item",
        current && "pagination__item--active",
      )}
    >
      <Link
        className="pagination__link"
        to={to === 1 ? pathname : `${pathname}?page=${to}`}
        aria-label={label}
        aria-current={current ? "page" : undefined}
        onClick={() => window.scrollTo(0, 0)}
      >
        {children}
      </Link>
    </li>
  );
}
