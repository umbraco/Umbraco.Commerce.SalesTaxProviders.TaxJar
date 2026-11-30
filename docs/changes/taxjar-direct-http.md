# Call TaxJar directly, without the TaxJar library

Branch `v18/topic/taxjar-direct-http`, cut from `main`, merging into `hotfix/18.0.2`.
Source: community pull request #2 (by Bakersbakebread), rebuilt on current `main`. Asked in chat.

## Problem

The package depends on the `TaxJar` NuGet library, which brings in RestSharp. A site that
uses a newer RestSharp for something else gets a dependency clash and can't install the
package cleanly. Pull request #2 fixed this by calling TaxJar's web API directly, but it was
written in March and predates six fixes to the same code, so it can't merge.

## Approach

Replace the one library call (`TaxjarApi.TaxForOrderAsync`) with one `HttpClient` call:
`POST /v2/taxes` with a bearer token, JSON in and out through `System.Text.Json`, using small
internal request and response classes. Everything around that call stays as it is on `main`:
the address and currency checks, the tax class fallback, the line item maths
(`BuildLineItem`), the 15 second timeout, the result shape and the logging. The client comes
from `IHttpClientFactory` (`Microsoft.Extensions.Http` is already referenced), which is why
the public constructor gains a parameter; the old constructor stays, marked obsolete. This
keeps the contributor's idea and shape, and is smaller than their diff where `main` has
moved on.

What changes, file by file:

```
src/Umbraco.Commerce.SalesTaxProviders.TaxJar/
├── TaxJarSalesTaxProvider.cs    edited: about 60 of 215 lines
│     constructor                + IHttpClientFactory; old one kept, [Obsolete]
│     client creation            TaxjarApi          -> HttpClient, bearer token, 15 s timeout
│     the call                   TaxForOrderAsync   -> PostAsJsonAsync("/v2/taxes")
│     response                   SDK types          -> internal models, null-safe
│     IsTimeout                  SDK wrapper check  -> plain timeout / cancellation check
│     BuildLineItem              returns the internal line item type, same maths
├── TaxJarModels.cs              new: about 130 lines, internal request and response classes
└── *.csproj                     - PackageReference TaxJar
Directory.Packages.props         - PackageVersion TaxJar
tests/…Tests/                    new project: about 150 lines (none exists today)
```

No settings, screens, stored data or translations change.

## Tasks

- [x] Add a test project (`tests/Umbraco.Commerce.SalesTaxProviders.TaxJar.Tests`, xUnit, in
      the solution and run by the pipeline) with tests that pin today's behaviour of
      `BuildLineItem`: whole quantity, fractional quantity, discount, surcharge.
- [x] Add `TaxJarModels.cs` and switch `CalculateSalesTaxAsync` to `HttpClient`, keeping the
      15 second timeout, the timeout warning, and all five breakdown lines including
      `special_district`. Add the `IHttpClientFactory` constructor; keep the old one
      `[Obsolete("Use the constructor that takes an IHttpClientFactory. Will be removed in v20.0.0")]`,
      resolving the factory itself. Tests with a stub HTTP handler: the request JSON TaxJar
      receives, a full response mapped to the result, a response with no `tax`, an error
      status, and a timeout each giving zero tax with the right log level.
- [x] Remove the `TaxJar` package reference and version line. Confirm the built package no
      longer lists `TaxJar` or `RestSharp` as dependencies, and that `dotnet pack` passes
      package validation.
- [x] ~~Smoke test against the TaxJar sandbox through a real checkout.~~ Not possible: no sandbox
      access. Replaced by tests on known data: TaxJar's published example responses, and the
      request captured from the TaxJar library 4.0.0, which the new request must match.

## Out of scope

- Any change to how tax is calculated or what is sent to TaxJar.
- New settings (a configurable timeout, an API version header).
- The 17.x and 19 lines. They are ported after this merges.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 30-11-2026: When the caller cancels the request (the shopper has gone), the provider now stops and rethrows the cancellation. Before, the library was never given the cancellation, so the call ran on and tax was stored for an abandoned request. Core already cancels on the same path just before calling the provider (change-build, task 2, agent)
- 30-11-2026: A TaxJar answer with no breakdown or jurisdictions (TaxJar's documented "no nexus" answer) now returns its tax amount with zero breakdown lines. Before, it threw inside the provider, logged an Error and returned zero tax. The stored tax is the same; the false Error log per order is gone (change-build, task 2, agent)
- 30-11-2026: The obsolete two-argument constructor builds its own private `IHttpClientFactory`. The package has no CMS reference, so `StaticServiceProvider` isn't available, and Commerce's own service locator is internal. Only code that constructs the provider by hand uses it (change-build, task 2, agent)
- 30-11-2026: `customer_id` and `nexus_addresses` are left out of the request. The library sent them as null; TaxJar documents both as optional. The library's User-Agent header is not sent (change-build, task 2, agent)

## Follow-ups

- Make the wire test retry on a fresh port if its chosen port is taken before it starts listening.

- Cap the length of a TaxJar error body before it reaches the log.
- Remove the `Microsoft.Extensions.Http` reference (NU1510: the framework already provides it).

- Port to `support/17.x` and `release/19.0.0` once merged. `release/19.0.0` looks to be
  missing the six tax fixes that `main` has; check that first.

## Log

PR: https://github.com/umbraco/Umbraco.Commerce.SalesTaxProviders.TaxJar/pull/12 (draft)

Demo site: none in this repo.

- Task 1: `e5d5071`. 5 tests pass against the current code; four mutations of `BuildLineItem` each made them fail. Review passed. The pipeline still skips tests (`run_tests: skip`); switched on in task 2.
- Task 2: `331bc5d`. 25 tests pass (20 new, against a stub HTTP handler). Review passed; three mutations each failed one test. A probe to the TaxJar sandbox with an invalid token got TaxJar's own 401, so the request reaches and is parsed by TaxJar. `CalculateSalesTaxAsync` is not driven end to end: Core's order types can't be built outside Core.
- Task 3: `4e024ec`. Packed package depends on `Umbraco.Commerce.Core` only; `TaxJar` and `RestSharp` are gone. Review passed.
- Task 4: replaced, decided by Matt on 30-11-2026: no end-to-end test is possible, merge on known data and watch for issues. `6e6b76c` adds 12 tests on nine published TaxJar responses and on the request the TaxJar library 4.0.0 really sent (captured off the wire). They found the new request went out chunked, with no Content-Length, Accept or User-Agent; `1a220a4` fixes that. 37 tests pass. Review passed. No real tax calculation has been made through the new call.
