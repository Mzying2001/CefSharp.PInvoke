# Contributing to CefSharp.PInvoke

## Report a bug or suggest a feature

Search [existing issues](https://github.com/Mzying2001/CefSharp.PInvoke/issues) before opening a new one. Use the Bug report form for reproducible problems or the Feature request form for new capabilities, including missing CefSharp APIs. When reporting a compatibility difference, include the CefSharp version and describe which behavior your application relies on.

## Build and verify locally

Follow [Build and test](docs/build-and-test.md) to set up your environment, build the project, and run the verification suites relevant to your changes.

On Windows x64, you can also [open the solution in Visual Studio](docs/build-and-test.md#visual-studio).

## Submit a pull request

1. Fork the repository and create a topic branch from `dev`.
2. Follow [`.editorconfig`](.editorconfig), and update the relevant tests and documentation alongside behavior changes.
3. Use [Conventional Commits](https://www.conventionalcommits.org/) with concise English summaries. Commit production code and test changes separately.
4. Open the PR against `dev`. Explain why the change is needed, link a related issue if applicable, and report the checks you ran with their platforms and results. Mention relevant checks you could not run and any changes existing consumers need to know about.
