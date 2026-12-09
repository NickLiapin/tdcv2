import clsx from 'clsx';
import Link from '@docusaurus/Link';
import useDocusaurusContext from '@docusaurus/useDocusaurusContext';
import Head from '@docusaurus/Head';
import Layout from '@theme/Layout';
import HomepageFeatures from '@site/src/components/HomepageFeatures';

import Heading from '@theme/Heading';
import styles from './index.module.css';

function HomepageHeader() {
  const {siteConfig} = useDocusaurusContext();
  return (
    <header className={clsx('hero hero--primary', styles.heroBanner)}>
      <div className="container">
        <Heading as="h1" className="hero__title">
          {siteConfig.title}
        </Heading>
        <p className="hero__subtitle">{siteConfig.tagline}</p>
        <div className={styles.buttons}>
          <Link
            className="button button--secondary button--lg"
            to="/docs/intro">
            Get Started →
          </Link>
        </div>
      </div>
    </header>
  );
}

const DESCRIPTION =
  'A synthetic test-data generator: fields that agree, exact shares, and the same file on ' +
  'every run. TypeScript, Python, Java, C#, Rust.';

/**
 * What the site is, said in schema.org terms, so a search engine or an AI answer
 * engine can tell a program apart from an article about one: its name, that it is
 * free, and where each of the five packages is downloaded. No version: it would go
 * stale on the next release, and the registries say it better.
 */
const SOFTWARE = {
  '@context': 'https://schema.org',
  '@type': 'SoftwareApplication',
  name: 'TDC — The Data Constructor',
  alternateName: 'tdcv2',
  description: DESCRIPTION,
  applicationCategory: 'DeveloperApplication',
  applicationSubCategory: 'Synthetic test-data generator',
  operatingSystem: 'Windows, macOS, Linux',
  url: 'https://nickliapin.github.io/tdcv2/',
  license: 'https://opensource.org/licenses/MIT',
  offers: {'@type': 'Offer', price: '0', priceCurrency: 'USD'},
  sameAs: [
    'https://github.com/NickLiapin/tdcv2',
    'https://www.npmjs.com/package/tdcv2',
    'https://pypi.org/project/tdcv2/',
    'https://crates.io/crates/tdcv2',
    'https://www.nuget.org/packages/Tdcv2',
    'https://central.sonatype.com/artifact/io.github.nickliapin/tdcv2',
  ],
};

export default function Home() {
  const {siteConfig} = useDocusaurusContext();
  return (
    <Layout title={siteConfig.title} description={DESCRIPTION}>
      <Head>
        <script type="application/ld+json">{JSON.stringify(SOFTWARE)}</script>
      </Head>
      <HomepageHeader />
      <main>
        <HomepageFeatures />
      </main>
    </Layout>
  );
}
