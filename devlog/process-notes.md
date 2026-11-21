## What worked and what we would improve

- **Worked:** building against the reference oracle and the black-box suite from the first hour.
  Every failure the suite found (a YAML number type, ICU switched off, TRACE on `/metrics`, the
  webhook connection pool) had one root cause and a one-place fix.
- **Worked:** reproducing a flaky failure outside the app. The lost webhook deliveries looked like
  a dispatcher bug; a 30-line client against the suite's receiver showed the shared connection
  pool was the cause in two minutes.
- **Worked:** independent reviews with no access to the builder's reasoning. They found no booking
  bug, but they caught a confounded headline (the stampede measured the gate as much as optimism)
  and a size comparison that did not compare like with like.
- **Improve:** the .NET 10 test stack has three sharp edges (MTP opt-in, coverlet.MTP, Stryker's
  MSBuild path). They are now encoded in scripts; a family template would save the next twin the
  half hour.
- **Improve:** shell heredocs keep mangling C# escapes. Write C# with the editor from the start.
