# stationeers-compiler

IC10 compiler, highlighter, linter, reference VM, and `ic10c` CLI/LSP. Forked from [StationeersIC10Editor](https://github.com/aproposmath/StationeersIC10Editor) by [aproposmath](https://github.com/aproposmath) (MIT).

## Layout

- `StationeersCompiler.props`: MSBuild source-link import for `net48` mods (`src/**/*.cs`, excludes `src/Vm/**`).
- `Stationeers.Compiler.csproj`: Standalone `net10.0` library (includes `src/Vm/Ic10ReferenceVm.cs`).
- `cli/`: `ic10c` (`compile`, `lint`, `run`, `lsp`).
- `tests/`: xUnit tests (`Ic10CompilerTests.cs`, `Ic10LinterAndLspTests.cs`).

## Rules

- Keep `src/` `net48`-compatible with zero Unity or Stationeers assembly references.
- Roslyn and Sonar complexity rules (`CA1502`, `CA1505`, `CA1506`, `S3776`, `S1144`, `S1481`, `S2583`) are build errors.

## Commands

```bash
dotnet build Stationeers.Compiler.csproj -c Release
dotnet build cli/Stationeers.Compiler.Cli.csproj -c Release
dotnet test tests/Stationeers.Compiler.Tests.csproj -c Release
```
