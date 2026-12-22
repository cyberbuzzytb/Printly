# Contributing to Printly

Thanks for helping! Printly is a free, open-source project by MiniTools.Team.

## Reporting bugs and asking for features

To report how your printer works, the quickest way is **Test your printer** in Printly's settings: it prints a test page and fills in the report. Otherwise, open an issue with:

- your Printly version and platform (Windows 10/11 or your Linux distribution);
- the phone or tablet and OS version you printed from (iPhone, iPad or Android);
- the printer model;
- what you expected and what happened.

On Windows, the settings page has **Copy problem report**; paste that report into the issue. It contains no document contents. For security problems, follow [SECURITY.md](SECURITY.md) instead.

## Changing the code

1. Fork the repository and create a branch.
2. Build and test as described under **Build** in the [README](README.md). The core tests run on any OS: `dotnet test tests/Printly.Core.Tests -c Release`.
3. Keep changes focused, and add or update tests for protocol and decoder changes.
4. Open a pull request describing what changed and how you tested it (ideally with a real phone and printer).

## Clean-room rule

Printly is built only from public specifications and its own testing. Do not contribute code, assets, decompiled output or other material taken from proprietary print-server products.

## License

By contributing, you agree that your contribution is licensed under the same license as Printly (see [LICENSE](LICENSE)).
