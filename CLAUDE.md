# Project guidance

## Stack
- Angular 21 client in `client/`: zoneless, standalone, state in `@ngrx/signals`, no SSR.
- Before writing or reviewing backend C#, load the `aspnetcore-developer` skill.
- Before writing or reviewing code in `client/`, load the `angular-developer` skill.

## Code style
- Zero-allocation rules apply to hot paths only: Ameto.Ingestion, Ameto.Otel decoders, Ameto.Storage, Ameto.Columnar, Ameto.Indexing, Ameto.Query, SSE writers.
- Outside hot paths (alerts, auth, settings and admin endpoints) plain C# is fine, including LINQ and anonymous-type `Results.*` responses.
- Hot or streaming JSON payloads use a source-generated `JsonSerializerContext`.

## Branches and releases
- A feature's PR goes into the open release branch `release/v<version>`, never into `main`; branch from it too. Only a release branch is merged into `main`, and that merge publishes the version. The steps: `docs/RELEASING.md`.
- Each release has a Claude session of its own, titled `Release v<version>`. Each feature of the release is a separate session started from that one, as its child, in a worktree of its own cut from the release branch. No feature is written in the release's session, and none is started from elsewhere.
- CI on a feature's PR builds the solution and runs only the test classes the PR adds or changes. Before handing it over, run the tests that stand on the changed code yourself.

## Tests
- The full run, which CI does on a release's PR: `dotnet test -c Debug` at the repo root (all seven projects, Ameto.Perf included).
- A new test removes its data directory with `TestDataDirectory.Delete` (`tests/Shared`), after disposing what it opened there; not with `Directory.Delete` under an empty `catch`, which leaves the directory in TEMP in silence. The older teardowns that still do are left as they are.

## Prohibitions
- Do not change the GC settings in `src/Ameto.Server/Ameto.Server.csproj`: Workstation GC is deliberate for small hosts.
- No MVC controllers: new endpoints go into a `*EndpointMapper.cs`.
