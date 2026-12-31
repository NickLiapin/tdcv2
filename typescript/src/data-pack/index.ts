/**
 * Data packs — self-describing data modules.
 *
 * Public surface: parse a pack file, scan directories into a registry,
 * and locate the bundled pack directory.
 */

export { parsePackFile, type ParsedPackFile } from './parse.js';
export { packFault, packHasWeightedChoice, packNeedsWholeColumn, type PackDraw } from './reach.js';
export {
  parseGeneratorSpec,
  PRIMITIVE_GENERATOR_TYPES,
  type GeneratorBody,
  type GeneratorParseResult,
  type ParsedGenerator,
} from './generator.js';
export {
  scanPacks,
  scanListedPacks,
  listPacks,
  type PackListing,
  clearPackCache,
  pathToAddress,
  bundledPacksDir,
  bundledPacks,
  type PackEntry,
  type PackRegistry,
  generatorPacks,
  packFacts,
  packParameterNames,
  packParameterWidths,
  unusablePacks,
  type PackLookup,
  type ScanResult,
} from './load.js';
export {
  localeSteps,
  packNamed,
  CANONICAL_LOCALES,
  CANONICAL_COUNTRIES,
  RTL_LOCALES,
  RESERVED_BUCKETS,
  directionOf,
  resolvePackAddress,
  parseLocaleManifest,
  MANIFEST_FILENAME,
  type Direction,
  type LocaleManifest,
} from './locales.js';
