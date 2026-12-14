# ADR-0006: Supplementary feature pins

- Status: Accepted
- Date: 2026-12-10

## Context

Turnkey retires the legacy email OTP activities. The replacement flow needs
helpers that exist only in newer upstream releases: `encryptOtpCodeToBundle`
and `verifyOtpVerificationToken` in `@turnkey/crypto@2.15.0`, and the raw
signature format in `@turnkey/api-key-stamper@0.6.21`. The rest of the port
is verified against `@turnkey/crypto@2.8.8` and
`@turnkey/api-key-stamper@0.5.0`.

A full repin would move every existing helper to the newer releases at once.
Between those versions upstream also changed HPKE (optional purpose binding),
added OAuth 2.0 and secret-import encryption, and rewrote parts of the test
file. Re-verifying all of that is a separate piece of work from adding the OTP
helpers.

## Decision

A newer upstream release may be pinned as a **supplementary pin** that covers
only a named subset. The supplementary pin has every mechanical part of a pin:
npm version and tarball SHA-256, Git commit, retained source snapshot, source
checksums, drift monitoring, and coverage-map rows for every test in its
retained test files. Tests outside the subset in those files are N/A rows that
name the base pin or the unported API.

The source snapshot is a subset of upstream `src/`. Upstream test files that do
not test the OTP subset are left out, so they have no coverage-map rows. No gate
enforces which files are kept; the list below is the record.

The ported subset must not change the wire behavior of anything on the base
pin. Where the subset calls a helper that already exists on the base pin, the
helper's wire format must be the same in both releases, and the C# file header
says so.

## Retained snapshot

Paths are under `packages/<package>/src/` at `tkhq/sdk@b7d76976`.

| Package | Kept | Left out | Reason left out |
|---|---|---|---|
| `crypto` | `index.ts`, `constants.ts`, `crypto.ts`, `turnkey.ts` | `math.ts`, `proof.ts`, `webhooks.ts` | Not used by the subset |
| `crypto` | `__tests__/crypto-test.ts` | `__tests__/oauth2-test.ts`, `proof-tests.ts`, `purpose-binding-test.ts`, `secrets-test.ts`, `webhooks-test.ts` | OAuth 2.0, proofs, purpose binding, secret import and webhooks; none covers OTP, tokens or raw signatures |
| `crypto` | none | `__fixtures__/*` | Inputs of the left-out tests |
| `api-key-stamper` | `index.ts` | `nodecrypto.ts`, `purejs.ts`, `webcrypto.ts`, `utils.ts`, `tink/*` | Per-runtime signing implementations, verified on the 0.5.0 pin |
| `api-key-stamper` | none | `__tests__/signature-test.ts`, `stamp-test.ts`, `elliptic-curves-test.ts`, `shared.ts` | DER signatures, stamps and curves; no raw format |
| `api-key-stamper` | none | `__fixtures__/*` | Inputs of the left-out tests |

## Alternatives considered

- Full repin to the newer releases: deferred, because it re-verifies unrelated
  helpers on the same deadline as the OTP migration.
- Port the helpers without a pin: rejected, because the code would have no
  checksum-pinned source or coverage mapping.

## Consequences

- A package can appear twice in the pin set. The checksum tools list the exact
  package-version set, so both versions are enforced.
- A later full repin removes the supplementary pin and folds its N/A rows back.
- `src/Crypto.cs` and `src/ApiKeyStamper.cs` name which members come from which
  pin.

## Related files

- `docs/compatibility/upstream-pins.md`
- `tests/UpstreamSources/turnkey-crypto-2.15.0/`
- `tests/UpstreamSources/turnkey-api-key-stamper-0.6.21/`
- `tools/compatibility/coverage-map.na.tsv`
