# Fixtures

Real TaxJar data for `POST /v2/taxes`, so the tests run against shapes TaxJar published rather than ones we made up.
Do not edit a fixture's values. Two of the SDK files start with a UTF-8 byte order mark (as published); the tests drop it before use.

## Responses from the TaxJar API reference

Source: https://developers.taxjar.com/api/reference/ , section "Calculate sales tax for an order" (`#post-calculate-sales-tax-for-an-order`), the JSON blocks under "Response Example" and each "Response Scenario". Retrieved 30-11-2026. The site is static HTML with no published version, so there is no tag or commit; the text is the JSON as rendered on the page (HTML tags stripped, entities decoded, nothing else changed).

| File | Page scenario |
| --- | --- |
| `docs-taxes-full-us.json` | Response Example (Los Angeles, CA; `line_items`; special district) |
| `docs-taxes-origin-based.json` | Response Scenario: Origin-Based Sourcing (Austin, TX) |
| `docs-taxes-shipping-exempt.json` | Response Scenario: Shipping Exemptions (Worcester, MA) |
| `docs-taxes-clothing-exempt.json` | Response Scenario: Clothing Exemptions (Mahopac, NY) |
| `docs-taxes-food-exempt.json` | Response Scenario: Food & Grocery Exemptions (Los Angeles, CA) |
| `docs-taxes-no-nexus.json` | Response Scenario: No Nexus (no `jurisdictions`, no `breakdown`) |

## Responses from the official .NET SDK test suite

Source: https://github.com/taxjar/taxjar.net , tag `v4.0.0` (tag object `1dc5987111b52af256a33f42463268646c6ee98b`, commit `e952305b5eb8c5a697038b6bbb80f94621f69e58`), files under `src/Taxjar.Tests/Fixtures/`, copied byte for byte.

These files are Copyright (c) 2016 TaxJar and used under the MIT License (`LICENSE.txt` in that repository at `v4.0.0`).

| File | Source file |
| --- | --- |
| `sdk-taxes-us-special-district.json` | `taxes.json` (New York, NY; `shipping` and `line_items` breakdowns) |
| `sdk-taxes-canada.json` | `taxes_canada.json` (ON; `gst`, `pst`, `qst` breakdown) |
| `sdk-taxes-international-fi.json` | `taxes_international.json` (Finland; country breakdown) |

## Error body

`sdk-error-401-unauthorized.json` is not a file in either source. TaxJar's API reference lists error codes but shows no error body. The SDK's test `Client.cs` (same tag, `src/Taxjar.Tests/Client.cs` line 140, `returns_exception_with_invalid_api_token`) has WireMock reply 401 with the anonymous object
`{ error = "Unauthorized", detail = "Not authorized for route 'GET /v2/categories'", status = 401 }`. The file is that object as compact JSON, which is what WireMock puts on the wire. The route in the message is `/v2/categories`, as in the SDK test.

## Request golden file

`sdk-4.0.0-taxes-request.json` is the body NuGet package `TaxJar` 4.0.0 (RestSharp 108.0.3, Newtonsoft.Json 13.0.3) really sends for `TaxForOrderAsync`, captured on 30-11-2026.
How: a throwaway console app outside the repo built a `Taxjar.Tax` (the type the provider passed before the SDK was removed) with US from and to addresses, `Amount` 56.5, `Shipping` 5.5, and three `TaxLineItem`s (SKU-1: quantity 2, tax code, no discount; SKU-2: quantity 1 with a 4.5 discount; SKU-3: quantity 3, null `product_tax_code`).
It created `new TaxjarApi("fake-token", new { apiUrl = "http://localhost:<port>", timeout = 15000 })` and called `TaxForOrderAsync`, with an `HttpListener` on that port recording the request. The body file is what the listener read, unchanged. The SDK serialises with `JsonConvert.SerializeObject(body)` (default settings), which is why null properties and `10.0` style numbers appear.

Headers the SDK sent in that capture (the token was a placeholder; the User-Agent carries the capturing machine's OS and runtime):

```
POST /v2/taxes HTTP/1.1
Authorization: Bearer <token>
User-Agent: TaxJar/.NET (macOS 26.6.2; Arm64; .NET 10.0.7) taxjar.net/4.0.0
Accept: application/json, text/json, text/x-json, text/javascript, application/xml, text/xml
Accept-Encoding: gzip, deflate, br
Content-Type: application/json; charset=utf-8
Content-Length: 562
```
