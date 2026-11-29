# C# source analysis

From the `archify/` package directory:

```sh
node bin/archify.mjs code-analysis check /path/to/dotnet-repo --language csharp --out out/csharp --fail-on never
```

The diagram workflow accepts the same `--language csharp`. A mixed-language
repository keeps the existing one-adapter-per-run rule; choose the adapter
explicitly when automatic detection is ambiguous. Razor and Blazor `.razor`
files are outside this adapter revision.

## Toolchain and safety

C# analysis requires an installed .NET SDK 8 or newer. Put `dotnet` on `PATH`
or set `ARCHIFY_DOTNET` to the executable. When neither is available, analysis
fails with `extract/csharp-unavailable` and names both fixes.

On first use Archify compiles its own Roslyn helper in a digest-keyed
temporary cache. The helper target is `net8.0`, uses locked
`Microsoft.CodeAnalysis.CSharp` 5.6.0 dependencies, and rolls forward to a
newer installed runtime. The first build may need one NuGet restore of those
pinned helper dependencies; later runs reuse the cached assembly.

Only Archify's helper is compiled. The analyzed repository is never restored,
built, or executed. MSBuild targets, analyzers, source generators, repository
scripts and project code do not run. The helper receives captured source bytes
on standard input; it does not receive the analyzed repository path.

## Projects and source scope

The adapter captures `.cs`, `.csproj` and `.sln` paths under the analysis
root. Paths with a `bin` or `obj` segment are excluded as SDK build output and
reported in `languageScope.excludedFiles`. Other generated code, vendored code
and package caches follow the normal include/exclude and role configuration.
A repository-local package cache such as `.nuget/` is not special: exclude it
when it is not first-party source. Remember that config arrays replace the
default arrays as a whole; copy the default `exclude` list before adding one.

Project ownership is the nearest ancestor directory containing a `.csproj`.
This approximates SDK-style compile globbing. Explicit `Compile` items,
`Compile Remove/Update`, linked files, shared projects, imported props/targets
and multi-project directories are not reconstructed. Files outside every
project are loose files and remain visible in `languageScope.looseFiles`.
Ambiguous project ownership, project parse errors and declared references that
leave the captured scope also remain visible.

Declared `ProjectReference` entries guide cross-project Roslyn binding when
their paths are literal, unconditional and inside the analyzed root. References
using conditions, properties, item functions, wildcards or lists are not treated
as build truth. A declaration alone never creates a dependency edge.

## Dependency evidence

Roslyn builds one in-memory compilation per captured project, plus one for
loose files. References are the helper host's runtime assemblies and the
captured project compilations. A file edge exists only when semantic binding
resolves a written type or type-member reference in one captured file to a type
declared in another captured file.

Recorded forms include written type names, qualified names, member access,
constructor use, base types, implemented interfaces, generic type arguments,
attributes, casts and other positions Roslyn binds to a type. Aliases bind to
their target. A `using` directive alone is never evidence: only actual uses of
the imported names bind at their own sites. Comments and string literals are
not references. Type references within one file do not become file edges.

Third-party package types are not loaded. They stay in the unresolved external
evidence bucket and never become guessed edges. Names that bind to zero or
multiple captured declarations stay unresolved or ambiguous rather than being
guessed. The internal/external classification of an unbound name is a namespace
heuristic for coverage reporting only.

These are compile-time source relationships. Dependency cycles do not claim
type initialization order, runtime loading behavior or partial initialization.

## Function measurement

Implemented methods, constructors, destructors, operators, conversion
operators, accessors, expression-bodied properties/indexers and local functions
receive cyclomatic complexity, nesting depth, source range and a source digest.
Lambdas fold into the containing function like anonymous callbacks in the
JavaScript policy. Pattern combinators, when-clauses and field/property
initializer lambdas are outside the current measurement.

C# has no invocation call collection in this adapter revision. `calls` is
empty because the model is unavailable, not because the code has no calls.
Question-oriented caller/callee navigation is therefore unavailable for C#.

## Coverage and interpretation

`raw-facts.json` records every selected file, including files with parse
errors. `coverage.languageScope` records selected and excluded files, project
ownership, loose files, metadata digests, tool versions, helper reuse and the
limitations above. Test and generated roles follow the existing default role
policy and leave the module graph while remaining visible in raw coverage.

Large generated-but-checked-in sources, such as EF Core migration designer
files, are analyzed unless configuration excludes them or marks them generated.
They can dominate lines of code, complexity and coupling totals even though the
adapter measured them correctly. Treat the finding counts as static structural
signals inside the disclosed scope, not as proof of runtime behavior, build
correctness or complete dependency coverage.
