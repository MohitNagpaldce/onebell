# Releasing

The release workflow publishes to PyPI and NuGet when a version tag is pushed. It uses trusted
publishing, so no passwords or keys are stored in GitHub.

One-time setup:

1. In the GitHub repository settings, create an environment named `release` and add yourself as a
   required reviewer. Add an environment secret `NUGET_USER` with your nuget.org profile name.
2. On [PyPI](https://pypi.org/manage/account/publishing/), add a pending publisher: project
   `onebell`, owner `MohitNagpaldce`, repository `onebell`, workflow `release.yml`, environment
   `release`.
3. On [nuget.org](https://www.nuget.org/), open **Trusted Publishing** from your user menu and add
   the same owner, repository, workflow and environment.

Each release:

1. Set the version in `python/pyproject.toml`, `python/src/onebell/__init__.py` and
   `dotnet/Directory.Build.props`, and update `CHANGELOG.md`.
2. Push a tag such as `v0.1.0`, then approve the run in GitHub.

A published version cannot be replaced on PyPI or NuGet, so check the build first.
