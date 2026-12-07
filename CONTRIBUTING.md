# Contributing to PowerTraces

## Branches

- Work on a branch, never directly on `main`. Name it by what it does: `feature/otlp-collector`,
  `fix/dashboard-login-redirect`, `docs/collector-ports`.
- Keep a branch to one topic. Two unrelated changes are two pull requests.

## Commits

- Commit under your own name and email.
- Write the subject as what the change does, in the imperative, under about 72 characters:
  "Exclude requests from export by regular expression", not "Changes" or "Fixed stuff".
- Use the body to say why, and anything a reviewer or a future reader needs to know (a behaviour
  change, a trade-off, what was left out).
- Don't add `Co-Authored-By:` or other trailers that name tools or bots. Commit messages and
  author names mustn't mention "Claude" (the CI checks this).
- Don't commit build output (`bin/`, `obj/`), secrets, connection strings or local settings.
  The one exception to build output is the dashboard's `wwwroot`, which is committed on purpose.

## Pull requests

- Fill in the template: what and why, changes, breaking changes, how it was tested.
- **CI must pass**: the .NET build for every target framework, packing, the dashboard's type check,
  lint and build, and the commit check.
- At least one review before merging.
- **Squash and merge**, with the pull request's title as the commit title. `main` gets one commit per
  pull request, and branch names don't end up in its history.
- A change to the dashboard UI includes the rebuilt `wwwroot` (`yarn build` in
  `src/PowerTraces.Dashboard/ClientWeb`).

## Compatibility

- Keep each package's target frameworks: the base and database packages `netstandard2.1;net8.0`,
  the dashboard and PowerTraces.AspNetCore `net6.0`–`net10.0`, the collector `net8.0`–`net10.0`.
  Code that needs a newer API goes behind `#if` or a shim in `src/Shared/Compat.cs`.
- Don't break public APIs or configuration keys without a reason. When a break is needed, list it
  under "Breaking changes" so the version can be bumped to match.
- Every setting should work both in code and from configuration (`PowerTraces:...`).
- A configuration mistake must never stop the app. Turn off the part it affects (or skip the bad
  entry), and report it through `PowerTracesProblems` with a message that says how to fix it. It
  then shows in the log and on the dashboard. A broken security setting fails closed: the part it
  protects refuses requests rather than opening up.
- Never set the same thing up twice: adding or mapping a part again must not add a second
  exporter or the same routes twice.

## Docs

- Update the README of every package the change touches, and the main README when it changes
  how the packages are set up together.
- Examples use the builder (`services.AddPowerTraces(...)`, `app.MapPowerTraces()`).

## Versions and releases

- All packages share one version, in `src/Directory.Build.props`.
- Publishing is manual: the "Publish NuGet packages" workflow, run from the Actions tab.
