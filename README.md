# External Profile Plugin

Dataverse plugin that retrieves external profile contact data for a person and applies it to a CRM contact record.

---

## How It Works

```
Caller -> app_ApplyExternalProfileToContact (ContactId, PatientId)
              |
              +- 1. Validate contact exists
              +- 2. Call app_GetExternalProfileData -> raw JSON from the profile API
              +- 3. Deserialize response envelope
              +- 4. Map fields via ExternalProfileContactMapper
              +- 5. UpdateRequest for mapped fields, then a second for the sync timestamp
                        (both BypassCustomPluginExecution=true)
                        -> Returns: Success (bool), ErrorMessage (string), HttpStatusCode (int)
```

---

## Files

| File | Role |
|---|---|
| `ApplyExternalProfileToContact.cs` | Plugin entry point. Orchestration only - input validation, API call, update execution. |
| `ExternalProfileContactMapper.cs` | All field mapping logic. No plugin context dependency. |
| `ExternalProfileModel.cs` | DTOs only. Mirrors the external profile JSON structure. No logic. |
| `GetExternalProfileDataPlugin.cs` | HTTP proxy to the profile API. Returns raw JSON string via `app_GetExternalProfileData`. |

---

## What Gets Mapped

| Profile data |
|---|
| RESIDENCE address |
| CORRESPONDENCE address |
| HOME phone |
| MOBILE phone |
| WORK phone |
| Email |

For exact field names see `ExternalProfileContactMapper.cs` - that is the canonical source of truth.

---

## Tracing

Do not trace PII (patient ID, email, phone, address lines). Trace field names, counts, and outcomes only.

---

## Status Code Handling (429 & Other Failures)

When a profile call fails - throttling (429), gateway errors, auth problems, or a
malformed response - the plugin records the outcome on the Contact and returns it to the
caller instead of failing silently.

### The gateway is not a transparent proxy

Calls reach the profile service through a gateway, which terminates the backend response and emits its
own. Two consequences drive the design here:

**1. The wire status can disagree with the backend.** A backend 400 arrives as HTTP 200
with `errorOccurred: true` and `backendStatus: 400` in the body:

```json
{"errorOccurred":true,
 "data":{"messages":[{"code":"PRO201","key":"InvalidRequestBios","severity":"ERROR"}]},
 "status":200,"backendStatus":400}
```

`backendStatus` is present on success and error envelopes alike, so it - not the HTTP
status - is the source of truth.

**2. Rate-limit headers are stripped.** The backend returns `x-ratelimit-burst-capacity`,
`x-ratelimit-remaining`, `x-ratelimit-replenish-rate`, and an audit-id header. None
survive the gateway hop (verified by comparing a direct call against a gateway-proxied
one: 18 headers become 6, and `server: nginx` becomes `X-Powered-By: ASP.NET`).
**Header-driven backoff is therefore not possible at the moment.**

### Which value gets recorded

Precedence, highest first:

1. `backendStatus` from the envelope, when present
2. the gateway wire status, for responses that never reach or fail to parse into an envelope
3. a negative sentinel, when neither yields anything usable

| Scenario | Wire | `backendStatus` | Recorded |
|---|---|---|---|
| Success | 200 | 200 | 200 |
| Backend rejected the request | 200 | 400 | 400 |
| Backend throttled, wrapped by gateway | 200 | 429 | 429 |
| Backend throttled, passed through | 429 | - | 429 |
| Gateway route not found | 404 | - | 404 |
| DNS/TLS failure | 0 | - | 0 |

Sentinels distinguish "transport succeeded but no usable profile" from a genuine status.
They are negative so they can never collide with a real HTTP code:

| Value | Meaning |
|---|---|
| `-1` | `ExternalProfileData` empty or missing |
| `-2` | Deserialization failed, or envelope was null |
| `-3` | `errorOccurred: true` with no usable `backendStatus` |
| `-4` | Envelope parsed but contained no profile |

`-3` also covers the case where `errorOccurred: true` arrives with a 2xx `backendStatus`.
The two fields are not guaranteed to agree, and stamping a success code on a failure would
hide the record from a retry sweeper.

### Classification

| Status | Classification | Retry? |
|---|---|---|
| 2xx | Success | - |
| 408, 429 | Transient | Yes |
| 5xx | Transient | Yes |
| Other 4xx | Permanent | No |
| 0 / null | Unknown (transport failure) | No |

Recording happens in a `finally`, so every exit path - return or throw - writes exactly one
outcome.

### Where it lands

**Contact entity:**
- `app_externalprofilelaststatuscode` - Whole Number (accepts the negative sentinels)
- `app_externalprofilelastattempttime` - Date and Time, overwritten on every attempt
- `app_externalprofileretrycount` - Whole Number, reset to `0` by non-retry callers (see below)

**`app_GetExternalProfileData` Custom API:**
- `ExternalProfileData` (String) - raw gateway envelope
- `HttpStatusCode` (Integer) - the **gateway's** status, not the backend's
- `ErrorMessage` (String)

**`app_ApplyExternalProfileToContact` Custom API:**
- `ContactId` (Guid) - request, required
- `PatientId` (String) - request, required
- `IsRetry` (Boolean) - request, **optional**; see below
- `Success` (Boolean)
- `ErrorMessage` (String)
- `HttpStatusCode` (Integer) - the resolved value described above, matching
  `app_externalprofilelaststatuscode`

### The `IsRetry` flag

Distinguishes the retry sweeper from any other caller:

| Caller | `IsRetry` | Effect on `app_externalprofileretrycount` |
|---|---|---|
| Form JS / Cloud Flow / manual | absent or `false` | Reset to `0` |
| Retry sweeper | `true` | Left unchanged |
