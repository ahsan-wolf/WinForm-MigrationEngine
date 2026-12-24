# C# → TypeScript transpiler (`Migrator.Transpiler`)

A standalone library and CLI verb that converts **custom C#** (methods, classes, whole files or folders, not only forms) into TypeScript.
It knows nothing about WinForms, the IR or any application (CLAUDE.md 0.4 / 0.5): its only dependency is Roslyn, and its behaviour comes from
the C# itself (symbols, types, overloads from the semantic model) and from data files.

```bash
migrator transpile --source <file|folder> --out <dir> [--compile-gate] [--rules <transpile-bcl.json>] [--server-rules <server-bound.json>] [--no-server-split] [--tsc <path>]
migrator transpile --code "class A { int F(int x) => x / 2; }" --out <dir>
```

Output (`<out>`): one `.ts` per `.cs` (same relative path), `lib/cs-runtime.ts` (the runtime, copied), `tsconfig.json`, `TRANSPILE_REPORT.md`,
and, for data-access methods, `server/` (see below). Nothing is pushed anywhere, nothing is executed.

## What is translated

| Area | C# | TypeScript |
|---|---|---|
| Variables | locals, `const`, static fields, instance fields, `readonly` | `let` / `const`, `static`, `readonly` (a static readonly assigned in a static constructor loses `readonly`) |
| Numbers | `int short byte float double` | `number`; `/` and `%` on integers → `csIntDiv` / `csIntMod` (known from the semantic model, not guessed) |
| | `long decimal` | `number` + report note (precision) |
| | `char` | one-character `string`; `(int)c`, `(char)n`, `c + 1` convert explicitly |
| Text and others | `string`, `bool`, `DateTime`, `TimeSpan` (ms), `Guid`, `object` (`unknown`), `T?` (`T \| null`), tuples (`[A, B]`) | native types / runtime helpers |
| Arrays | `T[]`, `T[,]`, `T[][]`, initializers | arrays, `csNewArray`, `csNewArrayND` |
| Collections | `List Dictionary HashSet Queue Stack LinkedList`, `Collection<T>`, `StringBuilder`, `KeyValuePair`, strongly typed collections (`class X : List<Y>`) | `CsList CsDictionary CsHashSet CsQueue CsStack CsLinkedList CsStringBuilder` … (user classes can extend them) |
| LINQ (method syntax) | `Where Select OrderBy ThenBy GroupBy Sum Max Any First …` | `csAsList(x).Where(…)` (eager) |
| Classes | classes, abstract / static / sealed, structs (copy on assignment via `Clone()`), records (positional + `with`), enums, nested types (`Outer_Inner`) | `class`, `enum` |
| Inheritance | `: Base`, `base(...)`, `virtual / override / abstract`, interfaces, explicit interface implementation | `extends`, `super`, `implements` (interface tests: `csImplements`) |
| Members | fields, auto / computed properties, indexers (`get_Item` / `set_Item`), operators (`op_Addition`), static constructors, constructor overloads (`Create_N` factories) | accessors, `static { }`, factories |
| Access | `public private protected internal protected internal` | 1:1; `internal` → `public` + `/** @internal */` |
| Methods | overloads (`Foo`, `Foo_2`), optional / named / `params` arguments, `ref` / `out` (`Ref<T>`, `csRef`), local functions, expression bodies, generics + constraints, iterators (`yield` → eager generator) | methods / arrow functions |
| Events and delegates | `delegate`, `event`, `+=` / `-=`, `?.Invoke`, `Action Func EventHandler`, lambdas, anonymous methods, method groups | function types, `CsEvent<[args]>` (`add / remove / Invoke`) |
| Control flow | `if / else if / else`, `switch` (constant labels → `switch`; patterns, `when` → labelled block), `for while do foreach`, `break continue return`, `?:`, `??`, `?.` | same, with exact C# semantics |
| Errors | `try / catch (T e) [when …] / finally`, `throw`, `using` | `try / catch ($e)` + `csCatch` (maps JS errors to the .NET exception classes of the runtime), `Dispose()` in `finally` |
| Patterns | `is T x`, `as`, type / constant / relational / `and or not` / property / positional patterns, switch expressions | tests with hoisted bindings |
| String and Math | `Trim Split Substring IndexOf Replace PadLeft Contains StartsWith Format Join …`, `Math.*` (banker's `Round`), `Convert.*`, `int.Parse / TryParse`, interpolation incl. `{x:0.00}`, `Console`, basic `DateTime` / `TimeSpan` | templates in `rules/transpile-bcl.json` |

## Library mapping is data

`rules/transpile-bcl.json` maps .NET types to runtime classes (`types`) and members to templates (`members`: `{0}` receiver, `{1}…` arguments,
`{*}`, `{,*}`; keys `Type.Member`, `Type.Member/<argc>`, `Type.Member/<argc>:enum`). Extend a copy per project and pass it with `--rules`
(its entries win). A member without a rule becomes `recv.Name(args)` + `// TODO: wire to real API — call to {Type}.{Method} not resolvable from IR`
and an entry in the report; a mapped runtime type keeps its member names 1:1.

## Database methods are split (`LoadActors()` style)

A method whose body uses a marker of `rules/server-bound.json` (`SqlConnection`, `ConfigurationManager`, file system, …; `--server-rules` for a copy)
is **not** translated to browser code. Instead:

- `server/<Class>.Server.cs`: the original C# body, with UI sinks (`gvActors.DataSource = dt`, `txtName.Text = …`) lifted into a result record
  (`DataTable` → rows through `ServerSupport.Normalize`), `return x` → `result.Result`; `server/operations.json` lists `POST /api/<Class>/<Method>`
  (`{state,args}` → `{result,state,messages}`, same contract as `migrate --target dotnet-api`).
- TypeScript: `async LoadActors(searchTerm)` calling `csApi(...)`, assigning the sinks to fields of the class (`gvActors_DataSource`), marked
  `// SERVER-BOUND — runs in dotnet-api`. Connection strings and secrets are never emitted to TypeScript.
- Members of the form the body needs (fields, helpers, settings) must exist on the server: listed as `// TODO` in the server file. Adopting these files
  into `migrate --target dotnet-api` automatically is a follow-up.
- `--no-server-split` translates such methods like any other (they then carry `unmapped` TODOs).

## Honesty, report and compile gate

- Untranslatable code stays as a commented original with `// TODO: not translated — {reason}` and an entry in `TRANSPILE_REPORT.md`
  (Complete / Partial / Not translated per member, with every issue). Never silently dropped (CLAUDE.md 6).
- Unresolved base classes (a framework type that is not part of the input) become an open `declare class` placeholder; unmapped library types used only
  as types become `type X = any`; both are marked and reported.
- `--compile-gate` runs `tsc` (strict except `strictNullChecks`) over the output, maps every error to the member it is in and demotes that member to a
  stub (signature + `throw` + the commented original). Several rounds; errors outside members are listed in the report. `tsc` is found next to
  `node_modules/typescript` (walking up from the output and the tool), `WFM_TSC`, or `--tsc`.

## Known limits (carried into every report)

- `int` arithmetic does not wrap at 32 bits; `long` / `decimal` are doubles (a note appears in the report). An `is int` test is "whole number".
- Array index out of range does not throw (JavaScript arrays grow); `List<T>[i]` and `Dictionary[k]` do.
- LINQ is eager (no deferred execution); query syntax (`from … select`) is not supported.
- No culture-aware comparison / formatting (invariant behaviour).
- Partial classes: only the parts in the same file are translated. Struct copy is shallow.
- Not supported: `goto`, `unsafe`, pointers, reflection, `dynamic`, `lock` semantics (body only), index / range operators (`^1`, `a[..n]`), list patterns,
  `async` streams, top-level statements, user-defined conversion operators, constructor overloads of generic classes.
- Postfix `++` / `--` on indexers and chars yields the new value.
- WinForms forms: the generated pages come from `migrate`; the transpiler is for code that is not tied to controls. Control references in a form's
  code become `this.<control>` on an open placeholder base class (marked).

## Layout of the project

`src/Migrator.Transpiler`: `Transpiler.cs` (public API, driver, compile gate, report) · `Translator*.cs` (partial class: core and naming, Declarations,
Statements, Expressions, Calls, Patterns, Server) · `BclRules.cs` · `Runtime/cs-runtime.ts` (embedded; copied to `<out>/lib`). No other project
references it except `Migrator.Cli` (the `transpile` verb). To extend: add rule entries (data), runtime helpers (`Runtime/cs-runtime.ts`), or a case in the
matching `Translator.*.cs`.
