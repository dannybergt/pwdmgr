// Flat config (ESLint 10 supports flat config only — no `.eslintrc*` fallback).
//
// Deckel: `tseslint.configs.recommended` is the non-type-checked preset (syntactic rules
// only, no `parserOptions.project`). Switch to `tseslint.configs.recommendedTypeChecked`
// when the first bug slips through that only type information would have caught.
import js from "@eslint/js";
import tseslint from "typescript-eslint";
import reactHooks from "eslint-plugin-react-hooks";

export default tseslint.config(
  {
    ignores: [
      "dist",
      "coverage",
      "*.tsbuildinfo",
      "node_modules",
      "playwright-report",
      "test-results",
    ],
  },
  js.configs.recommended,
  tseslint.configs.recommended,
  {
    files: ["**/*.{ts,tsx}"],
    plugins: {
      "react-hooks": reactHooks,
    },
    rules: {
      // Deckel: eslint-plugin-react-hooks >=6 folded the React Compiler rule family
      // (immutability, purity, static-components, ...) into `configs.recommended`; this
      // project does not use the React Compiler, so only the two hook-correctness rules are
      // wired in directly instead of pulling the whole preset. Revisit — pull
      // `reactHooks.configs.recommended` instead — if/when the React Compiler is adopted.
      "react-hooks/rules-of-hooks": "error",
      "react-hooks/exhaustive-deps": "error",
      // The codebase already uses a leading underscore for intentionally-unused parameters
      // that exist only to satisfy a call signature (e.g. a mocked `fetch`'s `init` arg kept
      // so `spy.mock.calls` stays correctly typed for a security assertion). Recognise it
      // instead of forcing awkward rewrites.
      "@typescript-eslint/no-unused-vars": ["error", { argsIgnorePattern: "^_" }],
    },
  },
);
