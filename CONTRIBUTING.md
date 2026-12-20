# Contributing

## Set up

```bash
cd compiler
pip install -r requirements.txt
python -m pytest -q
```

```bash
cd dotnet                                                         # needs the .NET 10 SDK
dotnet test
dotnet publish src/SpecCompiler.Cli -c Release -r win-x64 -o dist
python tests/parity/parity.py dist/speccompiler.exe 300           # same inputs through both compilers
```

All three must pass before a change is merged.

## Rules

1. **`spec/` is the contract.** Change the behaviour there first, then in both implementations, then in the tests.
2. **Golden files are not edited to make a test pass.** Regenerate a file under `examples/*/expected/` only when the specified behaviour changed, and say so in the pull request.
3. **The compiler is deterministic and calls no language model.** The same input gives the same bytes.
4. **Arabic is first-class.** A language feature works in Arabic, English and mixed sentences, with a test for each.
5. **The compiler never guesses.** Text outside the controlled language gets a diagnostic.
6. **Dependencies are MIT or Apache 2.0**, including transitive ones. Record a new one in the table in [`dotnet/README.md`](dotnet/README.md).

## Report a problem

Open an issue with the smallest project that shows it (`model.yaml` and one story), the command, the output, and which implementation you ran. Remove confidential business text first: issues are public.

By contributing you agree that your contribution is licensed under [Apache 2.0](LICENSE).
