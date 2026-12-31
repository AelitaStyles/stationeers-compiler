# Contributing

## Workflow
- **Bug fixes & small changes**: open a PR directly.
- **New APIs or breaking changes**: open an issue first.

## Building & Testing
This kit is distributed via `StationeersCompiler.props / Stationeers.Compiler.csproj`.
- Match existing code style in `src/`.
- Run the kit's unit tests (`dotnet test -c Release`) and verify consuming mods build with 0 warnings and 0 errors.
- Check headless / batch-mode and thread-safety invariants where applicable.

## AI Policy
Applies to maintainers and contributors alike:
- **Code**: AI coding tools are allowed for drafting, refactoring, and debugging, but design, review, and in-game testing must be human-led. If you submit AI-assisted code, you must understand every line, test it in-game, and answer review questions; PRs that fail this will be closed.
- **Art, models & audio**: No AI-generated assets. All visual and audio assets must be human-made or properly licensed.

## Licence
Contributions are licensed under the [MIT License](LICENSE).
