<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Certificates and ICertificateProvider

> **When to read this:** Read this for the new ref-counted `Certificate` wrapper, the segregated-interface `CertificateManager` design, the `ICertificateProvider` cache, and the obsoleted `X509Certificate2` direct-exposure APIs.

## Contents

- [Centralised certificate cache via `ICertificateProvider`](#centralised-certificate-cache-via-icertificateprovider)
- [Certificate Management](#certificate-management)
  - [ECC and AEAD security policies on .NET Framework use BouncyCastle](#ecc-and-aead-security-policies-on-net-framework-use-bouncycastle)
  - [Certificates with an empty distinguished name are always rejected](#certificates-with-an-empty-distinguished-name-are-always-rejected)
  - [An incomplete certificate chain can no longer be accepted](#an-incomplete-certificate-chain-can-no-longer-be-accepted)
  - [Certificate and CertificateCollection wrapper types](#certificate-and-certificatecollection-wrapper-types)
  - [CertificateManager and segregated interfaces](#certificatemanager-and-segregated-interfaces)
  - [CertificateIdentifier is metadata-only](#certificateidentifier-is-metadata-only)
  - [CertificateStoreIdentifier is a store description — `OpenStore` returns a caller-owned store](#certificatestoreidentifier-is-a-store-description--openstore-returns-a-caller-owned-store)
  - [PushManagement transactions: TrustList/Certificate updates now require `ApplyChanges`](#pushmanagement-transactions-trustlistcertificate-updates-now-require-applychanges)
  - [ServerConfiguration identity properties and opt-in members](#serverconfiguration-identity-properties-and-opt-in-members)
  - [`MaxTrustListSize` is advertised honestly and bounded by a safety ceiling](#maxtrustlistsize-is-advertised-honestly-and-bounded-by-a-safety-ceiling)
  - [Obsoleted certificate APIs](#obsoleted-certificate-apis)

## Centralised certificate cache via `ICertificateProvider`

A new public `ICertificateProvider` interface exposes the existing
`CertificateCache` for resolving private-key certs on demand:

```csharp
public interface ICertificateProvider
{
    Certificate? TryGetPrivateKeyCertificate(string thumbprint);          // sync
    ValueTask<Certificate?> GetPrivateKeyCertificateAsync(
        CertificateIdentifier identifier,
        ICertificatePasswordProvider? passwordProvider = null,
        string? applicationUri = null,
        CancellationToken ct = default);
}
```

`CertificateManager` exposes one via the new `CertificateProvider`
property; `ICertificateManager` likewise. The provider follows the
**TryGet → async ValueTask** pattern: cache hits complete
synchronously without allocations; misses fall through to
`CertificateIdentifierResolver.LoadPrivateKeyAsync` and write the
loaded cert back into the cache.

Wire it through to the new `X509IdentityTokenHandler` /
`UserIdentity.CreateAsync` overloads:

```csharp
UserIdentity userIdentity = await UserIdentity.CreateAsync(
    certificateIdentifier,
    passwordProvider,
    configuration.CertificateManager.CertificateProvider,
    ct);
```

## Certificate Management

### ECC and AEAD security policies on .NET Framework use BouncyCastle

OPC UA Part 6 requires the raw ECDH shared secret before HKDF, which the
.NET Framework BCL cannot produce (`DeriveKeyMaterial` always hashes it). The
.NET Framework 4.8 build computes that agreement with the managed
`BouncyCastle.Cryptography` package, already a dependency of
`Opc.Ua.Security.Certificates` on that target. The authenticated ciphers the
`_AesGcm` and `_ChaChaPoly` policies need (`AesGcm`, `ChaCha20Poly1305`) are
not in the .NET Framework BCL either, so that build runs AES-GCM and
ChaCha20-Poly1305 in BouncyCastle too. All ECC SecureChannel and user-token
policies (`ECC_nistP256`, `ECC_nistP384`, `ECC_brainpoolP256r1`,
`ECC_brainpoolP384r1` and their `_AesGcm` / `_ChaChaPoly` variants) and
`RSA_DH_AesGcm` / `RSA_DH_ChaChaPoly` are available there.

**Migration:** nothing is required. Note that on .NET Framework the agreement
and the authenticated ciphers do not run in a platform-validated cryptographic
module, so `CryptoCompliancePolicy.FipsOnly` withholds the ECC and AEAD
policies there; deployments with FIPS or certified-module requirements should
use the .NET 10+ build or an RSA policy.
See [ECC platform requirements](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/EccProfiles.md#known-limitations).

### Certificates with an empty distinguished name are always rejected

A certificate whose **subject or issuer is an empty distinguished name** is now rejected with the non-suppressible `Bad_CertificateInvalid`, on every target framework. An empty name is an empty `RDNSequence`: it identifies nothing, and two unrelated issuers become indistinguishable, so the certificate can never take part in a trust decision. RFC 5280 §4.1.2.4 requires a non-empty issuer, and §4.1.2.6 only permits an empty subject for an end entity carrying a critical `subjectAltName`, which a CA may never do.

On 1.5.378 the outcome depended on the platform: .NET's X.509 and PEM readers accept these certificates, so they could reach a trust list and be used. The check now runs in the validator before the trust-list lookup and the chain build, so trusting such a certificate, enabling `AutoAcceptUntrustedCertificates`, or approving the error from the validation callback will not make it pass.

Reading a PEM file also skips these certificates rather than importing them. `PEMReader.ImportPublicKeysFromPEM` drops only the offending entry and returns the rest, so one malformed certificate cannot empty an otherwise usable trust list.

**Migration steps:**

- Re-issue any certificate that carries an empty subject or issuer. There is no configuration switch to accept one.
- If a trust list silently shrinks after the upgrade, the dropped entries carried an empty name; `DistinguishedNameUtils.HasEmptyDistinguishedName` reports the same verdict the stack applies.

```csharp
if (DistinguishedNameUtils.HasEmptyDistinguishedName(certificate))
{
    // Bad_CertificateInvalid - re-issue with a real subject and issuer.
}
```

### An incomplete certificate chain can no longer be accepted

`Bad_CertificateChainIncomplete` is now **non-suppressible**. OPC 10000-4 §6.1.3 (Table 100, Build Certificate Chain) states that "an error during the chain creation may not be suppressed": a certificate is only trusted when every certificate of its chain can be found.

On 1.5.378 the validator classified this error as suppressible, so a `CertificateValidation` event handler that set `e.Accept = true`, or an `AcceptError` callback that returned `true`, could approve a CA-signed certificate whose CA was neither installed nor sent by the peer. That approval is now ignored: the callback is not invoked for this error and validation fails. `AutoAcceptUntrustedCertificates` is unaffected; it never accepted this error.

The same rule applies to PushManagement `UpdateCertificate` for the default application group: the `issuerCertificates` argument is ignored (OPC 10000-12 §7.10.5), so the issuing CA must already be in the group's TrustList, or the call fails with `Bad_CertificateChainIncomplete`.

**Migration steps:**

- Install the issuing CA certificates (and their CRLs) in the trusted or issuer certificate store, or make sure the peer sends its full chain.
- Remove `BadCertificateChainIncomplete` from any list of approved codes in validation callbacks; it no longer has an effect.
- Before calling `UpdateCertificate` with a CA-signed certificate, add the CA to the server's TrustList (for example with `UpdateTrustList` or `AddCertificate`).

### Certificate and CertificateCollection wrapper types

`X509Certificate2` and `X509Certificate2Collection` are no longer used directly in the public API. They are replaced by `Certificate` and `CertificateCollection` (in `Opc.Ua.Security.Certificates`).

**Migration steps:**

```csharp
// Before:
X509Certificate2 cert = new X509Certificate2(rawData);
X509Certificate2Collection certs = await store.Enumerate();

// After:
Certificate cert = new Certificate(rawData);
CertificateCollection certs = await store.EnumerateAsync();
```

`Certificate` implements reference counting. Call `AddRef()` before sharing a certificate across ownership boundaries, and `Dispose()` to release. The inner `X509Certificate2` is disposed when the last reference is released.

For .NET interop, use `certificate.AsX509Certificate2()` which returns a copy the caller must dispose. The internal `X509Certificate2` is accessible via the `internal X509` property for `InternalsVisibleTo` friends.

`CertificateBuilder.CreateForRSA()` and `CreateForECDsa()` now return `Certificate` instead of `X509Certificate2`.

### CertificateManager and segregated interfaces

A new centralized `CertificateManager` replaces the scattered certificate handling across `CertificateValidator`, `CertificateIdentifier`, `CertificateTypesProvider`, and `CertificateFactory`. It is composed of focused interfaces:

| Interface | Purpose | Location |
|-----------|---------|----------|
| `ICertificateRegistry` | Read-only access to app certificates | `Opc.Ua` |
| `ICertificateTrustListManager` | Named trust-list management | `Opc.Ua` |
| `ICertificateValidatorEx` | Trust-list-scoped validation | `Opc.Ua` |
| `ICertificateLifecycle` | Change notifications + cert updates | `Opc.Ua` |
| `ICertificateFactory` | Stateless cert creation/parsing | `Opc.Ua.Security.Certificates` |
| `ICertificateIssuer` | CA signing + CRL revocation | `Opc.Ua.Security.Certificates` |
| `ICertificateStoreProvider` | Pluggable store backends | `Opc.Ua` |

The `CertificateManager` is automatically initialized by `ServerBase` and `ApplicationInstance` during startup. Access it via `ServerBase.CertificateManager` or `ApplicationInstance.CertificateManager`.

**Trust-lists are now named and extensible:**

```csharp
// Well-known: TrustListIdentifier.Peers, .Users, .Https, .Rejected
// Custom:
manager.RegisterTrustList(new TrustListIdentifier("MqttBrokers"),
    trustedStorePath: "...", issuerStorePath: "...");

// Validate against any trust-list
var result = await manager.ValidateAsync(cert, TrustListIdentifier.Users);
```

**Subscribe to certificate changes:**

```csharp
manager.CertificateChanges.Subscribe(observer);
```

See [CertificateManager.md](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/CertificateManager.md) for the full API reference and usage guide.

### CertificateIdentifier is metadata-only

`CertificateIdentifier` no longer caches a `Certificate`, no longer implements `IDisposable`, and the cert-bearing constructors / instance methods have been removed. Use `CertificateIdentifierResolver` to materialize a `Certificate` from an identifier.

**Removed members:**

* `Certificate` get/set property and the cached `m_certificate` field.
* `IDisposable` declaration, `Dispose()`, `DisposeCertificate()`.
* Constructors `CertificateIdentifier(Certificate)`, `CertificateIdentifier(Certificate, CertificateValidationOptions)`, `CertificateIdentifier(byte[])`.
* Instance methods `FindAsync(...)`, `LoadPrivateKeyAsync(char[], ...)`, `LoadPrivateKeyExAsync(...)`, `OpenStore(...)`.
* `IOpenStore` interface declaration on `CertificateIdentifier`.

**`RawData`** is now backed by an explicit `byte[]` field. The setter still derives `SubjectName` / `Thumbprint` / `CertificateType` from the parsed raw bytes.

**`ICertificateRegistry.GetIssuersAsync`** now returns `IList<CertificateIssuerReference>` (a public sealed record with `Certificate Certificate, CertificateValidationOptions Options`) instead of `IList<CertificateIdentifier>`. Existing callers must update the list type and switch from `CertificateIdentifier.Certificate` to `CertificateIssuerReference.Certificate`.

**Migration patterns:**

| Before (legacy) | After |
|---|---|
| `var id = new CertificateIdentifier(cert);` | `var id = new CertificateIdentifier { Thumbprint = cert.Thumbprint, SubjectName = cert.Subject, CertificateType = CertificateIdentifier.GetCertificateType(cert) };` |
| `var id = new CertificateIdentifier(rawData);` | `var id = new CertificateIdentifier { RawData = rawData };` |
| `id.Certificate` (read) | `await CertificateIdentifierResolver.ResolveAsync(id, registry, needPrivateKey: false, applicationUri, telemetry, ct)` |
| `id.Certificate = cert;` | Drop the assignment. Cert lifecycle is owned by `CertificateManager` (use `ICertificateLifecycle.UpdateApplicationCertificateAsync`) or by a local variable. |
| `await id.FindAsync(true, applicationUri, telemetry, ct)` | `await CertificateIdentifierResolver.LoadPrivateKeyAsync(id, passwordProvider, applicationUri, telemetry, ct)` |
| `await id.LoadPrivateKeyExAsync(passwordProvider, applicationUri, telemetry, ct)` | `await CertificateIdentifierResolver.LoadPrivateKeyAsync(id, passwordProvider, applicationUri, telemetry, ct)` |
| `id.OpenStore(telemetry)` | `CertificateIdentifierResolver.OpenStore(id, telemetry)` |
| `using var id = new CertificateIdentifier(...);` | `var id = new CertificateIdentifier(...);` (no `using`) |
| `IList<CertificateIdentifier> issuers = ...; var cert = issuers[i].Certificate;` | `IList<CertificateIssuerReference> issuers = ...; var cert = issuers[i].Certificate;` |

See [CertificateManager.md](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/CertificateManager.md#materializing-a-certificate-from-a-certificateidentifier) for the resolver API this migration targets.

### CertificateStoreIdentifier is a store description — `OpenStore` returns a caller-owned store

`CertificateStoreIdentifier` follows the same design as `CertificateIdentifier`: it is only a *description* of a store (`StoreType` / `StorePath`), the analogue of a `CertificateIdentifier` resolving to a `Certificate`. It no longer caches a store instance.

**No API was removed or changed** — existing code compiles unchanged. What changed is the ownership contract of `OpenStore`:

* **Before:** `OpenStore` returned the *one* store instance cached on the identifier and shared by every caller. Disposing it destroyed shared state; the guidance was to call `Close()` and leave disposal to the identifier.
* **After:** every `OpenStore` call creates and opens a **new** store instance that the caller owns and must dispose. Two calls never return the same instance. If `Open` fails, the instance is disposed before the exception propagates.

**Migration patterns:**

| Before (legacy) | After |
|---|---|
| `var store = id.OpenStore(telemetry); ...; store.Close();` | `using ICertificateStore store = id.OpenStore(telemetry); ...` |
| Relying on two `OpenStore` calls observing the same instance / parsed-certificate cache | Each call is independent. A component that accesses a store repeatedly should open **one** instance, keep it for the component's lifetime, and dispose it at shutdown — the store refreshes its parsed-certificate cache itself when the backing data changes. |
| Re-opening the store per operation for cache warmth | Hold the instance open (see `CertificateValidationCore` and the server `TrustList` for the in-tree pattern). |

A caller that only ever called `Close()` on the returned store previously kept the shared cache warm; the same code now leaks the instance it owns — add a `using` or `Dispose()`. Standard IDisposable analyzers (`CA2000` / `IDE0067`) flag the pattern; no dedicated `UA00xx` migration rule exists because the API surface is unchanged.

**Server `TrustList` is `IDisposable`:** the Part 12 TrustList handler now holds its trusted/issuer store instances open across operations. Hosts that create `TrustList` handlers directly (custom node managers) must dispose them at shutdown; the in-tree `ServerConfigurationService` (formerly `ConfigurationNodeManager`) and GDS `ApplicationsNodeManager` do this for the handlers they own.

### PushManagement transactions: TrustList/Certificate updates now require `ApplyChanges`

The server's Part 12 `ServerConfiguration` (`ServerConfigurationService`,
hosted by `ServerNodeManager`; formerly `ConfigurationNodeManager`) now
implements the full OPC UA Part 12 §7.10.2 PushManagement transaction
model. This affects any code (Client or
custom `ServerConfiguration`-adjacent NodeManager) that calls the
`TrustList` `AddCertificate` / `RemoveCertificate` / `CloseAndUpdate`
Methods directly and previously observed the change take effect
immediately:

| 1.5.378 behavior | 2.0 behavior |
|---|---|
| `TrustList.AddCertificate` / `RemoveCertificate` / `CloseAndUpdate` applied to the store immediately; a subsequent `ReadTrustList` reflected the change right away. | The same calls are **staged**. The store is unchanged — and `ReadTrustList` still returns the *old* contents — until the Session that made the call also calls `ServerConfiguration.ApplyChanges`. `CloseAndUpdate` now always reports `applyChangesRequired = true` (previously reported `false` when no restart was needed). |
| No concept of a per-Session transaction; concurrent Sessions could interleave TrustList/Certificate updates freely. | Exactly one transaction is active at a time, owned by the Session that started it; every other Session's staging call fails with `Bad_TransactionPending` until that Session calls `ApplyChanges`, calls the new `CancelChanges` Method, or closes. |
| `UpdateCertificate`/`CreateSelfSignedCertificate` already required `ApplyChanges` (§7.7.5) — unaffected by this change. | Unchanged; now share the same transaction as TrustList updates, plus the new `DeleteCertificate` Method. |

No application code changes are required if you already call
`ApplyChanges` after every push-management write (the previously
recommended/spec-compliant pattern for Certificate updates) — this
change only affects code that assumed `TrustList` writes took effect
without it. See
[CertificateManager.md § PushManagement Transactions](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/CertificateManager.md#pushmanagement-transactions-opc-ua-part-12-7102-71011)
for the full model, the new standard nodes (`SupportsTransactions`,
`DeleteCertificate`, `CancelChanges`, `TransactionDiagnostics`), and the
`IPushConfigurationTransactionCoordinator` / `IPendingCertificateKeyStore`
DI replacement points.

For the **final, per-requirement Part 12 support status** — every ServerConfiguration/PushManagement, TrustList, certificate-alarm, KeyCredentialService and AuthorizationService requirement linked to its source *and* its automated tests, plus the applicable OPC UA profiles/conformance units and an explicit list of remaining optional/unsupported items — see the [GDS Conformance Matrix](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/GDS.md#conformance-matrix). Two behaviours that were **partial** in earlier 2.0 previews are now **complete**: the `TransactionDiagnostics` §7.10.17 DataValue-status semantics, and the certificate-expiration / TrustList-staleness alarms (`CertificateExpirationAlarmType` / `TrustListOutOfDateAlarmType`), which now perform real active/inactive transitions and emit events rather than only populating property values at startup.

### ServerConfiguration identity properties and opt-in members

`ServerConfigurationService` (formerly `ConfigurationNodeManager`) exposes
the following Optional OPC UA Part 12 §7.10.3 `ServerConfigurationType`
members:

| Member | Change |
|---|---|
| `ApplicationUri`, `ProductUri`, `ApplicationType`, `ApplicationNames` | Now **always exposed** on `ServerConfiguration`, seeded from the `ApplicationConfiguration`. Previously suppressed. Clients that browsed and found these absent will now find them present; no client that ignores them is affected. |
| `HasSecureElement`, `InApplicationSetup` | Exposed only when configured via `ServerConfigurationOptions`. Suppressed otherwise (unchanged default). |
| `ResetToServerDefaults` (§7.10.13) | Exposed only when an `IServerConfigurationResetProvider` is configured. Suppressed otherwise (unchanged default). |
| `ConfigurationFile` (§7.10.20) | Exposed only when an `IApplicationConfigurationFileProvider` is configured. Suppressed otherwise (unchanged default). |

Configure the surface fluently (`ConfigureServerConfiguration`,
`WithServerConfigurationReset`, `WithApplicationConfigurationFile`), via DI, or
through `PushConfigurationDependencies.Options` (a `ServerConfigurationOptions`)
passed to `MainNodeManagerFactory` or the `ServerNodeManager` constructor. In
earlier 2.0 previews this was a `ServerConfigurationOptions` argument on
`ConfigurationNodeManager`/`MainNodeManagerFactory`. See
[CertificateManager.md § Optional ServerConfiguration Surface](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/CertificateManager.md#optional-serverconfiguration-surface-opc-ua-part-12-7103-71013-71020).

### `MaxTrustListSize` is advertised honestly and bounded by a safety ceiling

Previously, a `ServerConfiguration.MaxTrustListSize` of `0` (unlimited per OPC
UA Part 12 §8.4.5) was advertised to Clients as `0` while the server silently
enforced a hidden 1 MiB cap on TrustList `Read`/`Write`. The advertised
value and the enforced value could therefore disagree.

The server now:

- **Advertises the honest effective limit.** `ServerConfiguration.MaxTrustListSize`
  now reports the value the TrustList handlers actually enforce — never `0`
  while a finite cap is in force. A server configured with `MaxTrustListSize = 0`
  now advertises the safety ceiling (default 1 MiB) instead of `0`.
- **Adds a configurable resource-protection safety ceiling.**
  `ServerConfigurationOptions.MaxTrustListSizeSafetyCeiling` (default
  1 MiB) bounds the actually-enforced size. The effective limit is:
  `MaxTrustListSize == 0` → the ceiling; `MaxTrustListSize` above the ceiling →
  the ceiling; otherwise → the configured `MaxTrustListSize`.

**Migration action.** No action is required for the common cases
(`MaxTrustListSize` of `0` or a finite value ≤ 1 MiB); enforcement is
unchanged and only the advertised value becomes honest. **If you configured a
finite `MaxTrustListSize` larger than 1 MiB**, raise
`ServerConfigurationOptions.MaxTrustListSizeSafetyCeiling` to at least that
value, otherwise the effective limit is clamped to the ceiling:

```csharp
builder.ConfigureServerConfiguration(o =>
{
    // Accept TrustLists up to 8 MiB (e.g. many large CRLs).
    o.MaxTrustListSizeSafetyCeiling = 8 * 1024 * 1024;
});
```

The legacy `TrustList` constructor overloads (without an explicit safety
ceiling) are unchanged and remain fully backward compatible: a finite size is
honored exactly (never clamped) and `0` falls back to the 1 MiB default.

### Obsoleted certificate APIs

The following static factory methods remain `[Obsolete]` forwarders and emit
`CS0618` when used. Migrate them to the instance-based factory and issuer APIs.

| Obsolete API | Replacement |
|-------------|-------------|
| `CertificateFactory.Create(ReadOnlyMemory<byte>)` | `Certificate.FromRawData(ReadOnlyMemory<byte>)` or `DefaultCertificateFactory.Instance.CreateFromRawData(...)` |
| `CertificateFactory.CreateCertificate(string)` | `DefaultCertificateFactory.Instance.CreateCertificate(string)` |
| `CertificateFactory.CreateCertificate(string, string, string, ArrayOf<string>)` | `DefaultCertificateFactory.Instance.CreateApplicationCertificate(...)` |
| `CertificateFactory.CreateSigningRequest(...)` | `DefaultCertificateFactory.Instance.CreateSigningRequest(...)` |
| `CertificateFactory.RevokeCertificate(...)` | `DefaultCertificateIssuer.Instance.RevokeCertificates(...)` |
| `CertificateFactory.CreateCertificateWithPEMPrivateKey(...)` | `DefaultCertificateFactory.Instance.CreateWithPEMPrivateKey(...)` |
| `CertificateFactory.CreateCertificateWithPrivateKey(...)` | `DefaultCertificateFactory.Instance.CreateWithPrivateKey(...)` |
| `CertificateStoreType.RegisterCertificateStoreType(...)` | Register `ICertificateStoreProvider` through dependency injection, pass it to `CertificateManager`, or add it to `ApplicationInstance.CertificateStoreProviders`. The registration API is removed in 2.1. |

#### Removed certificate APIs

The following types and properties are removed, not obsolete forwarders.
Update callers before compiling against 2.0.

| Removed API | Replacement |
|-------------|-------------|
| `CertificateValidator` (class) | `ICertificateManager` (composed of `ICertificateValidatorEx` for validation, `ICertificateRegistry` for app certs, `ICertificateTrustListManager` for trust lists, `ICertificateLifecycle` for change events). Construct via `CertificateManagerFactory.Create(securityConfiguration, telemetry, ...)` |
| `ICertificateValidator` (interface) | `ICertificateValidatorEx` from `ICertificateManager`. The new interface returns a structured `CertificateValidationResult` (`IsValid`, `StatusCode`, `Errors`, `IsBeingTrustedTransiently`) instead of throwing. Per-error accept logic moves from the `CertificateValidation` event to the new `CertificateValidationOptions.AcceptError` callback. |
| `CertificateTypesProvider` (class) | `ICertificateRegistry` (composed in `ICertificateManager`). Use `using CertificateEntry? e = manager.AcquireApplicationCertificateBySecurityPolicy(securityPolicyUri);` (caller-owned — dispose the entry). The entry already carries the chain: use `e.IssuerChain` / `e.GetEncodedChainBlob()`. |
| `CertificateValidatorAdapter` (class) | No legacy bridge; consume `ICertificateValidatorEx` or `ICertificateManager` directly. |
| `ApplicationConfiguration.CertificateValidator` (property) | `ApplicationConfiguration.CertificateManager` (set in `ApplicationInstance.CheckApplicationInstanceCertificatesAsync`) |
| `ServerBase.CertificateValidator` (property) | `ServerBase.CertificateManager` |
| `ServerBase.InstanceCertificateTypesProvider` (property) | `ServerBase.CertificateManager` (use `ICertificateRegistry` surface) |

> **Lifecycle ordering.** `configuration.CertificateManager` is populated *inside* `await applicationInstance.CheckApplicationInstanceCertificatesAsync(...)`. Code that reads it before that call gets `null`. The required ordering is:

> 1. Construct `new ApplicationInstance(telemetry)`.
> 2. Load `ApplicationConfiguration` (e.g. via `LoadApplicationConfigurationAsync`).
> 3. `await applicationInstance.CheckApplicationInstanceCertificatesAsync(silent: false, ..., ct);`.
> 4. Read `configuration.CertificateManager` / pass `configuration.CertificateManager.CertificateProvider` to `UserIdentity.CreateAsync(...)`.

#### Migrating the `CertificateValidator.CertificateValidation` event

The legacy event with mutable `e.Accept = true` has been replaced by
the structured `CertificateValidationOptions.AcceptError` callback. The following
untrusted-certificate exception is for controlled development only; configure
trust stores instead in production.

```csharp
// Before:
configuration.CertificateValidator.CertificateValidation += (s, e) =>
{
    if (e.Error.StatusCode == StatusCodes.BadCertificateUntrusted)
    {
        e.Accept = true;
    }
};
await configuration.CertificateValidator.ValidateAsync(cert);

// After:
var options = new CertificateValidationOptions
{
    AcceptError = (cert, error) =>
        error.StatusCode == StatusCodes.BadCertificateUntrusted
};
CertificateValidationResult result =
    await configuration.CertificateManager.ValidateAsync(cert, options: options);
if (!result.IsValid)
{
    throw new ServiceResultException(result.StatusCode);
}
```

#### Endpoint-aware validation helpers

`CertificateValidator.ValidateApplicationUri(...)` and
`CertificateValidator.ValidateDomains(...)` are now exposed as extension
methods on `ICertificateValidatorEx` in the
`Opc.Ua.CertificateValidationExtensions` static class. Change the receiver to
`configuration.CertificateManager`; the removed legacy class is not a
compatibility shim.

> The `CertificateFactory.DefaultKeySize` / `DefaultLifeTime` / `DefaultHashSize` constants are
> intentionally **not** marked obsolete; they remain the canonical default values used across
> configuration sites.

Replace the obsolete calls rather than suppressing `CS0618` across a file.
Warnings for forwarders do not imply that the removed APIs above are available.

---

**See also**

- Related: [identity.md](identity.md), [configuration.md](configuration.md), [sessions-subscriptions.md](sessions-subscriptions.md).
- [2.0 migration index](README.md) — analyzer quick-start + symptom → sub-doc table.
- [Migration Guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md) — landing page across versions.
