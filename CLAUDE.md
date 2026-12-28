# Project guidance

## Stack
- Angular 21 client in `client/`: zoneless, standalone, state in `@ngrx/signals`, no SSR.
- Before writing or reviewing backend C#, load the `aspnetcore-developer` skill.
- Before writing or reviewing code in `client/`, load the `angular-developer` skill.

## Code style
- Zero-allocation rules apply to hot paths only: Ameto.Ingestion, Ameto.Otel decoders, Ameto.Storage, Ameto.Columnar, Ameto.Indexing, Ameto.Query, SSE writers.
- Outside hot paths (alerts, auth, settings and admin endpoints) plain C# is fine, including LINQ and anonymous-type `Results.*` responses.
- Hot or streaming JSON payloads use a source-generated `JsonSerializerContext`.

## Tests
- Run tests as CI does: `dotnet test -c Debug` at the repo root (all six projects, Ameto.Perf included).
- A new test removes its data directory with `TestDataDirectory.Delete` (`tests/Shared`), after disposing what it opened there; not with `Directory.Delete` under an empty `catch`, which leaves the directory in TEMP in silence. The older teardowns that still do are left as they are.

## Prohibitions
- Do not change the GC settings in `src/Ameto.Server/Ameto.Server.csproj`: Workstation GC is deliberate for small hosts.
- No MVC controllers: new endpoints go into a `*EndpointMapper.cs`.
