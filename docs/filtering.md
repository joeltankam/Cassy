# Filter recordings

[Documentation](README.md) / [Capture and storage](README.md#capture-and-storage)

Choose routes and methods before sampling. The following example records roughly one in ten matching `GET` requests.
It skips private routes entirely and omits bodies on payment routes.

```csharp
builder.Services.AddCassy(options =>
{
    options.Filters.PathIncludePatterns = ["/api/orders/**"];
    options.Filters.PathExcludePatterns.Add("/api/orders/private/**");
    options.Filters.Methods = ["GET"];
    options.Capture.HeaderAllowList = ["Accept", "Content-Type"];
    options.Capture.HeaderDenyList.Add("X-Private-*");
    options.Capture.QueryParameterDenyList.Add("invite");
    options.Capture.BodyExcludePathPatterns.Add("/api/orders/payment/**");
    options.Sampling.Rate = 0.1;
});
```

## Evaluation order

1. Check `Enabled`. A disabled middleware passes requests through.
2. Check `PathIncludePatterns`, then `PathExcludePatterns`. An exclusion wins.
3. Check `Methods` case-insensitively. Defaults are GET, POST, PUT, PATCH and DELETE.
4. Sample matching traffic. The example captures about 10% of eligible requests.
5. Apply [field-level options](configuration.md) while building the recording.
6. After the application runs, check `StatusCodes` for completed responses or `Exceptions` for escaping exceptions.

Empty method and path include lists in code allow all methods or paths.
To disable capture, set `Enabled` to false.

## Capture failures

To keep HTTP 500–599 responses and requests that throw, configure both filters.

```csharp
builder.Services.AddCassy(options =>
{
    options.Filters.StatusCodes = Enumerable.Range(500, 100).ToList();
    options.Filters.Exceptions = ExceptionCaptureMode.Include;
    options.Capture.IncludeResponse = true;
});
```

Status filtering works even with `IncludeResponse` disabled. It saves storage and
delivery work, but request capture and any response buffering still happen before
the outcome is known. An empty list keeps all completed responses.

If a downstream exception handler converts an error into a response, Cassy uses
its status. If the exception escapes through Cassy, `Include` and `Only` submit
the filtered request with `UnhandledException = true` and no response. Cassy
stores no exception message, stack trace or partial response and rethrows the
original exception. Aborted requests that throw are skipped. The default
`Exclude` skips escaping exceptions. Use `Only` to skip all completed responses.
Path, method and sampling rules still apply in every mode.

## Glob syntax

Patterns match the entire value without regard to case. A single `*` matches
zero or more characters other than `/`. A double `**` can cross slashes.
A question mark matches one character.

| Pattern | Matches | Misses |
| --- | --- | --- |
| `/api/**` | `/api/users`, `/api/v2/orders/123` | `/api` |
| `/api/*/items` | `/api/orders/items` | `/api/orders/123/items` |
| `/health*` | `/health`, `/healthz` | `/health/live` |
| `/v?/orders` | `/v2/orders` | `/v10/orders` |

A nonempty header allow list restricts capture to matching names. The deny
list always wins. Query exclusions use exact, case-insensitive decoded names.
Body exclusions apply to both directions and retain metadata.
Use [synthetic substitutions](configuration.md#substitute-synthetic-request-values) for replayable test strings.
Use [JSON redaction](configuration.md#redact-json-fields) for individual
properties. Exclude the whole body for sensitive form submissions.

[Configuration](configuration.md) · [Operations](operations.md)
