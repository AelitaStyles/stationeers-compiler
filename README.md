# stationeers-compiler

Optimising IC10 compiler, TMP syntax highlighter, linter, reference VM, and CLI/LSP (`ic10c`) for Stationeers.

Forked from the IC10 minification and tokenisation logic in [StationeersIC10Editor](https://github.com/aproposmath/StationeersIC10Editor) by [aproposmath](https://github.com/aproposmath) (MIT).

## Components

- `src/`: `net48`-compatible library (`Stationeers.Compiler`). `#include` preprocessor, CFG/SSA/dataflow/peephole/e-graph passes, loop unrolling, switch-to-`poke` LUT lowering, block outlining, register allocator, source maps, `Ic10SyntaxHighlighter`, `Ic10Linter`, and `Ic10ChipProfile`.
- `src/Vm/`: `Ic10ReferenceVm` for deterministic multi-tick execution and differential testing.
- `cli/`: `ic10c` (`net10.0`, `RollForward=Major`):
  - `ic10c compile <file|-> [-o <out>] [--no-minify] [--fast] [--chip <name>] [-I <dir>] [--stats] [--sourcemap]`
  - `ic10c lint <file...|-> [--chip <name>] [-I <dir>] [--vt10] [--json] [--strict]`
  - `ic10c run <file|-> [--ticks N] [--compile] [--verify] [--chip <name>] [--vt10] [--device d0:Prop=Val]`
  - `ic10c lsp [--chip <name>] [-I <dir>] [--vt10]` (JSON-RPC 2.0 over stdio: diagnostics, hover, definition, document symbols, completion)
- `tests/`: xUnit suite covering compiler passes, VM equivalence, linter, and LSP.

Chip profiles: `vanilla`, `ic08`, `ic10`, `ic8s`, `ic20`, `ic1s`, `ic2s`, `ic1x`.

## Mod Import

Source-links `src/` (excluding `src/Vm/`) directly into a `net48` mod assembly:

```xml
<Import Project="../stationeers-compiler/StationeersCompiler.props" />
```

## Build & Test

```bash
dotnet build Stationeers.Compiler.csproj -c Release
dotnet build cli/Stationeers.Compiler.Cli.csproj -c Release
dotnet test tests/Stationeers.Compiler.Tests.csproj -c Release
```

## License

MIT. See [LICENSE](LICENSE).
