## What and why

<!-- What does this change, and what problem does it solve? Link the issue if there is one. -->

## Changes

<!-- The main changes, one line each. Name the packages they touch (PowerTraces, .MSSQL, .Dashboard, .Collector, ...). -->

-

## Breaking changes

<!-- Anything an app using the packages has to change: public APIs, behaviour, configuration keys,
     package dependencies or their minimum versions. Write "None" if there are none. -->

None

## How it was tested

<!-- What you ran and what you saw: which databases, target frameworks, browsers, OTLP clients.
     Say what wasn't tested, too. -->

-

## Checklist

- [ ] `dotnet build PowerTraces.sln` passes for every target framework, with no new warnings
- [ ] Dashboard UI changed → `yarn build` run in `src/PowerTraces.Dashboard/ClientWeb` and `wwwroot` committed
- [ ] New settings work both in code and from `appsettings.json` (`PowerTraces:...`)
- [ ] Existing public APIs still work, or the break is listed above
- [ ] READMEs updated (the main one and each package's, where it applies)
- [ ] No secrets, connection strings, API keys or personal data in code, docs or tests
- [ ] Commits follow [CONTRIBUTING.md](../CONTRIBUTING.md)
