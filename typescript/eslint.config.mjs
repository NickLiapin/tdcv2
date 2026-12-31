// @ts-check
import eslint from '@eslint/js';
import globals from 'globals';
import tseslint from 'typescript-eslint';
import prettierConfig from 'eslint-config-prettier';

export default tseslint.config(
  {
    // ESLint is only for source TypeScript; meta-config files and generated
    // outputs are out of scope.
    ignores: [
      'dist/**',
      'coverage/**',
      'node_modules/**',
      '**/generated/**',
      // Written by scripts/generate-quick-types.mjs: 3957 addresses, one
      // property each. Nothing in it is a style decision.
      '**/quick/addresses.ts',
      // Written by scripts/generate-examples.mjs from data/examples — three
      // worked example files as one string constant each.
      '**/cli/examples.generated.ts',
      'eslint.config.mjs',
      // The one file here that is deliberately CommonJS: what a `require()`
      // reaches so it gets an explanation instead of Node's confusing
      // ERR_PACKAGE_PATH_NOT_EXPORTED. Outside tsconfig by design, which is
      // exactly what the type-aware parser refuses to read.
      'esm-only.cjs',
      // The types the require() side gets. Not part of the compiled sources — it
      // describes what require() DOES (throw), so the project service has no
      // tsconfig that owns it.
      //
      // `**/` is load-bearing. lint-staged runs eslint from the REPO ROOT with
      // --config typescript/eslint.config.mjs, so a bare `esm-only.d.cts`
      // resolves against the root and matches nothing — the ignore looked
      // present and did nothing. It only surfaced when prettier reformatted the
      // file and the hook linted it for the first time.
      '**/esm-only.d.cts',
    ],
  },
  eslint.configs.recommended,
  ...tseslint.configs.strictTypeChecked,
  ...tseslint.configs.stylisticTypeChecked,
  prettierConfig,
  {
    languageOptions: {
      parserOptions: {
        projectService: true,
        tsconfigRootDir: import.meta.dirname,
      },
    },
    rules: {
      // Project-wide discipline per docs/vision/19-engineering-discipline.md:
      // no source file exceeds 1000 lines (blank lines and comments excluded).
      'max-lines': ['error', { max: 1000, skipBlankLines: true, skipComments: true }],

      // `any` requires conscious justification via an eslint-disable comment.
      '@typescript-eslint/no-explicit-any': 'error',

      // Encourage explicit return types on exported API for documentation value.
      '@typescript-eslint/explicit-module-boundary-types': 'warn',

      // Allow unused args prefixed with `_` (common intent: "I know, kept for signature").
      '@typescript-eslint/no-unused-vars': [
        'error',
        { argsIgnorePattern: '^_', varsIgnorePattern: '^_' },
      ],
    },
  },
  {
    files: ['**/src/**/*.ts'],
    ignores: ['**/src/output/write-all.ts'],
    rules: {
      // A bare `writeSync` may write part of what it was given and only say so in its result.
      'no-restricted-imports': [
        'error',
        {
          paths: [
            {
              name: 'node:fs',
              importNames: ['writeSync'],
              message: 'Use writeAllSync or writeAllStringSync from src/output/write-all.ts.',
            },
          ],
        },
      ],
    },
  },
  {
    // Build scripts are plain ESM run by node, not part of the type-checked
    // project — the type-aware rules need a tsconfig they are deliberately not
    // in. They still get the core rules, which is the point of linting them.
    // `.cjs` is here for the one script that is plain CommonJS: the quantile
    // signature check, which came in from the Studio side and is meant to be
    // copied to each port as-is. The test fixture `.mjs` files are the same
    // kind of thing: the http test service's server, loaded by a worker thread
    // as Node finds it.
    files: ['scripts/**/*.mjs', 'scripts/**/*.cjs', 'test/**/*.mjs'],
    extends: [tseslint.configs.disableTypeChecked],
    languageOptions: {
      globals: globals.node,
      parserOptions: { projectService: false, project: false },
    },
    rules: {
      // A `.cjs` script IS CommonJS; `require` is how it loads anything.
      '@typescript-eslint/no-require-imports': 'off',
    },
  },
  {
    // Tests may be slightly more relaxed. Pattern uses `**/test/` so it
    // matches whether ESLint was invoked from the typescript/ workspace
    // or from the repo root (as lint-staged does).
    files: ['**/test/**/*.ts'],
    rules: {
      '@typescript-eslint/no-non-null-assertion': 'off',
      '@typescript-eslint/no-unsafe-assignment': 'off',
    },
  },
);
