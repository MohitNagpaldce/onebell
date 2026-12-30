# Contributing

The two versions share the test data in `testdata/`. Each file holds the replies a service sends
and the notifications that must come out. When you change how a service is read, change its file
first, then make both versions pass.

```bash
cd python && pip install -e ".[dev]" && ruff check . && ruff format --check . && mypy && pytest
cd dotnet && dotnet test
```

To add a service, add its test data, a source class in both languages, a setup guide in `docs/`, and
a row in the README tables.

Never put real messages, names or tokens in test data or issues.
