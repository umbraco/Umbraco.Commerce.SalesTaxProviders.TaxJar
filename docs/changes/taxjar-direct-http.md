# Call TaxJar directly, without the TaxJar library (v19 port)

Branch `v19/topic/taxjar-direct-http`, cut from `release/19.0.0`, merging into `release/19.0.0`.
Port of pull request #12, which merged into `hotfix/18.0.2`.

## Problem

The package depends on the `TaxJar` NuGet library, which brings in RestSharp. A site that
uses a newer RestSharp for something else gets a dependency clash and can't install the
package cleanly. #12 fixed this on v18 by calling TaxJar's web API directly. v19 has the
same dependency (`TaxJar` 5.0), so it has the same problem.

## Approach

Same as #12: replace the one library call (`TaxjarApi.TaxForOrderAsync`) with one
`HttpClient` call, `POST /v2/taxes` with a bearer token, JSON in and out through
`System.Text.Json`, using small internal request and response classes (`TaxJarTaxRequest.cs`, copied from v18's `TaxJarModels.cs` and renamed after its first
type, as SA1649 requires). The client comes from `IHttpClientFactory`, so the public constructor gains
a parameter; the old constructor stays, marked
`[Obsolete("Use the constructor that takes an IHttpClientFactory. Will be removed in v20.0.0")]`.
Behaviour matches v18: 15 second timeout (a warning in the log), caller cancellation rethrown,
other failures logged as errors with zero tax, a "no nexus" answer (no breakdown or
jurisdictions) gives the amount with zero breakdown lines, and `customer_id` and
`nexus_addresses` are no longer sent.

## What differs from v18

v19 already split the pure logic out of the provider into `TaxJarCalculation`, written on the
TaxJar 5.0 SDK types. The port keeps that structure:

- `TaxJarCalculation.BuildLineItem`, `BuildTaxRequest` and `MapResponse` now use the internal
  `TaxJarLineItem`, `TaxJarTaxRequest` and `TaxJarTax` instead of the SDK's `TaxLineItem`, `Tax`
  and `TaxResponseAttributes`. `MapResponse` tolerates a missing breakdown or jurisdictions, as v18 does.
- `CalculateSalesTaxAsync` keeps using `TaxJarCalculation` for the address, currency, tax
  source and tax class decisions, then hands the request builder to `RequestSalesTaxAsync`
  (the v18 method, unchanged apart from calling `MapResponse`). v18's inline copies of those
  decisions are not brought over.
- `BuildLineItem` stays on `TaxJarCalculation`, not on the provider.
- One test project, the existing `...UnitTests`. v18's request, published-response and SDK
  parity tests and its fixtures moved into it. The SDK-specific `TaxjarApiHttpTests` is gone.
  v18's `BuildLineItem` tests and its "no nexus" request test are not repeated: v19's
  `TaxJarCalculationTests`, a new mapping test and the published no-nexus fixture cover them.
- No pipeline change: v19 already runs tests.

## Tasks

- [x] Switch `TaxJarCalculation` to the internal DTOs; add `TaxJarTaxRequest.cs`.
- [x] Add the `HttpClient` call, constructors, User-Agent and timeout handling to the provider.
- [x] Remove the `TaxJar` package reference and version.
- [x] Move v18's tests and fixtures into `...UnitTests`; replace `TaxjarApiHttpTests`.
- [x] Confirm the packed package depends on `Umbraco.Commerce.Core` only.

## Out of scope

- Any change to how tax is calculated or what is sent to TaxJar.
- New settings (a configurable timeout, an API version header).

## Decisions

- The `Microsoft.Extensions.Http` reference stays, as on v18 (NU1510 follow-up is shared with v18).
- No real tax calculation has been made through the new call; the evidence is the same as v18's:
  TaxJar's published responses and the request captured from the TaxJar library.
- The parity test pins a request captured from TaxJar library 4.0.0, while v19 shipped 5.0.0. Both
  serialise the same models the same way (same 151 JSON names, same Newtonsoft call; only RestSharp moved),
  so the 4.0.0 capture is still the right reference.
