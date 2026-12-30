<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# Post-quantum (PQC) connection test samples

A stripped-down server and client that test connections with the post-quantum
security policies of the stack, and a tool that creates the test certificates.

| Project | Purpose |
| --- | --- |
| `PqcCertificateTool` | Creates the test certificates and certificate stores with the certificate builder of the stack. Called by `New-PqcCertificates.ps1`. |
| `PqcServer` | Console server that only exposes endpoints. It has the standard server address space and nothing else. |
| `PqcClient` | Console client that connects to one or all endpoints of the server with every user identity type and reports `PASS` or `FAIL`. |

The server exposes `opc.tcp://localhost:62600/PqcServer` with these security profiles:

| Security policy | Modes | Certificates |
| --- | --- | --- |
| `ML_DSA_ML_KEM_AesGcm`, `ML_DSA_ML_KEM_ChaChaPoly` (pure post-quantum: ML-DSA signatures, ML-KEM key encapsulation) | Sign, SignAndEncrypt | ML-DSA-65 |
| `ECC_ML_KEM_nistP256_AesGcm`, `ECC_ML_KEM_nistP256_ChaChaPoly` (hybrid: ECC and ML-KEM key agreement) | Sign, SignAndEncrypt | ECC nistP256 |
| `ECC_ML_KEM_nistP384_AesGcm`, `ECC_ML_KEM_nistP384_ChaChaPoly` (hybrid) | Sign, SignAndEncrypt | ECC nistP384 |
| `ECC_ML_KEM_brainpoolP256r1_AesGcm`, `ECC_ML_KEM_brainpoolP256r1_ChaChaPoly` (hybrid) | Sign, SignAndEncrypt | ECC brainpoolP256r1 |
| `ECC_ML_KEM_brainpoolP384r1_AesGcm`, `ECC_ML_KEM_brainpoolP384r1_ChaChaPoly` (hybrid) | Sign, SignAndEncrypt | ECC brainpoolP384r1 |
| `ECC_nistP384_ChaChaPoly` (classic, for comparison) | Sign, SignAndEncrypt | ECC nistP384 |

The same endpoints are also reachable through the OPC UA TLS tunnel at
`opc.tls://localhost:62601/PqcServer` (`--tls-port`, `0` turns it off): the UA-CP messages
of `opc.tcp` over TLS 1.3. Pass that URL to the client to test them. The tunnel closes a
connection whose TLS handshake did not negotiate a post-quantum key exchange, so on a
machine whose TLS configuration offers no ML-KEM group every test through the tunnel fails
with `BadSecurityPolicyRejected`; see
[docs/Transports.md](../../docs/Transports.md#tls-tunnel-opctls).

The hybrid policies for curve25519 and curve448 are defined by the stack but not
supported on any platform yet, so the samples do not list them. A server
certificate store created before the nistP256 and brainpool profiles were added
has no certificates for them: create the certificates again with `-Force`.

Every endpoint accepts the user identity tokens Anonymous, UserName and X509 Certificate.
The server knows one user, `pqcuser` with the password `pqcpassword`. The X509 user
certificate has the key algorithm of the application certificates of the security policy.

> The post-quantum policies are provisional: OPC UA has not published their profiles, so
> the URIs, algorithms and Nonce layouts can change, see
> [docs/Profiles.md](../../docs/Profiles.md#post-quantum-security-policies-provisional).
> The application certificates for `ML_DSA_ML_KEM_AesGcm` have the certificate type
> `PqcMlDsaApplicationCertificateType` (`MlDsa` in a configuration file). It is one type for
> all ML-DSA parameter sets; the policy accepts ML-DSA-65 and ML-DSA-87 keys and rejects
> ML-DSA-44 keys. The certificate tool creates ML-DSA-65 keys.
>
> `ML_DSA_ML_KEM_AesGcm` needs .NET 10 or later and an operating system whose
> cryptographic library has ML-DSA and ML-KEM (`MLDsa.IsSupported` and `MLKem.IsSupported`
> are true). Without them the stack does not offer the policy and the certificate tool
> cannot create the ML-DSA certificates. The samples were not run on such a platform; create
> the certificates with `-Algorithm nistP384` there and remove the policy and its
> certificate from `PqcServer.Config.xml` if the server does not start with them.

> The user, its password and the certificates are for these samples only. The private
> keys are stored without a password. Never use them anywhere else.

All commands below are run in the root directory of the repository.

## 1. Create the certificates

The certificates are not created automatically. Create them once with the script
(Windows PowerShell 5.1 or later):

```
powershell.exe -ExecutionPolicy Bypass -File samples\PQC\New-PqcCertificates.ps1
```

It creates three PKI variants in `samples/PQC/pki` (ignored by git):

| Variant | Application and user certificates |
| --- | --- |
| `self-signed` | self-signed |
| `ca1` | issued by a root CA |
| `ca2` | issued by an intermediate CA that is issued by a root CA; the server and the client have different intermediate CAs |

Options of the script:

| Option | Meaning |
| --- | --- |
| `-Variant self-signed\|ca1\|ca2\|all` | The variant to create. Default: `all`. |
| `-Algorithm nistP384,MLDsa65` | The key algorithms of the certificates: `nistP256`, `nistP384`, `brainpoolP256r1`, `brainpoolP384r1` (ECC) and `MLDsa65` (ML-DSA-65). Default: the algorithms of all security profiles, which is all five. |
| `-Force` | Replace a variant that exists. Without it an existing variant is an error. |
| `-OutputPath <dir>` | The directory for the variants. Default: `samples/PQC/pki`. |

The script runs the tool with `dotnet run`; the tool can also be run directly:

```
dotnet run --project samples/PQC/PqcCertificateTool -f net10.0 -- --output samples/PQC/pki --variant ca2 --algorithm nistP384,MLDsa65 --force
```

Every algorithm gets its own set of certificates in the same stores: its own CA
certificates and CRLs, application certificates with the same subject names as for the
other algorithm, and a user certificate `CN=PqcUser <algorithm>`. A ML-DSA-65 certificate
is issued and its CRL is signed by a ML-DSA-65 CA. The file names carry the algorithm,
e.g. `PqcServer [MLDsa65] [<thumbprint>].der`.

Each variant has the OPC UA directory certificate stores of the server and the client:

```
pki/<variant>/
  server/own/certs, own/private      server application certificate and private key
  server/trusted/certs               client application certificate
  server/issuer/certs, issuer/crl    CA certificates of the own chain, CRLs of all CAs (ca1, ca2)
  server/trustedUser/certs           user certificate
  server/issuerUser/certs, .../crl   CA certificates of the user certificate and their CRLs (ca1, ca2)
  server/rejected                    certificates the server rejected
  client/own/certs, own/private      client application certificate and private key
  client/trusted/certs               server application certificate
  client/issuer/certs, issuer/crl    CA certificates of the own chain, CRLs of all CAs (ca1, ca2)
  client/user/certs, user/private    user certificate and private key (X509 user identity)
  client/rejected                    certificates the client rejected
  ca/certs, ca/private               CA certificates and private keys (ca1, ca2)
```

The server and the client trust each other through these stores only: neither accepts
untrusted certificates automatically, and both reject a CA without a CRL. Only the
certificate of the peer is in a `trusted` store. The CA certificates are in the `issuer`
stores, where they validate the chain of the trusted certificate without making every
certificate of the CA trusted.

With `ca2` the server certificate is issued by `PQC Sample Server Intermediate CA` and
the client and user certificates by `PQC Sample Client Intermediate CA`, both below the
same root CA. An application has the root CA and its own intermediate CA in its `issuer`
store, which it needs to send its certificate chain. It does not have the certificate of
the intermediate CA of the peer: the peer sends it in the OpenSecureChannel request or
response, and the application builds and validates the chain to the root CA with the
certificate from the wire. Only the CRL of the intermediate CA of the peer is in the
`issuer` store (`crl/Peer CA [<thumbprint>].crl`), because both sides reject a CA whose
revocation status is unknown. A user identity token carries no chain, so the server has
the intermediate CA of the client in `issuerUser`.

The application certificates have the application URI
(`urn:<host name>:OPCFoundation:PqcServer` or `...:PqcClient`) and the DNS names
`localhost` and the host name in the subject alternative name. Create the certificates
on the machine that runs the samples.

## 2. Start the server

```
dotnet run --project samples/PQC/PqcServer -f net10.0
```

| Option | Meaning |
| --- | --- |
| `--pki <variant>` | The PKI variant: `self-signed` (default), `ca1` or `ca2`. |
| `--port <port>` | The port. Default: `62600`. |
| `--tls-port <port>` | The port of the TLS tunnel (`opc.tls`). Default: `62601`; `0` for no TLS tunnel. |
| `--pki-root <dir>` | The directory with the PKI variants. Default: `samples/PQC/pki`. |
| `--token-lifetime <seconds>` | The lifetime of the SecureChannel SecurityTokens the server issues. Default: `10`. |

For example `dotnet run --project samples/PQC/PqcServer -f net10.0 -- --pki ca2`.

The SecurityToken lifetime is deliberately short, so that a connection test sees the
renewal of the SecureChannel after a few seconds. It is the server that decides: a token
starts with the lifetime the server is configured with
(`TransportQuotas.SecurityTokenLifetime`), and a client can only shorten it with the
lifetime it requests, but not below 60 seconds
(`TcpMessageLimits.MinSecurityTokenLifeTime`). Do not use such a lifetime in a real
server: every renewal is a new key negotiation.

The server has one application certificate per certificate type, both with the subject
`CN=PqcServer, O=OPC Foundation`; a security policy uses the certificate of its type.

The endpoints, security policies, user token policies and certificate stores are listed in
[`PqcServer/PqcServer.Config.xml`](PqcServer/PqcServer.Config.xml).

## 3. Run the client

The client and the server must use the same PKI variant.

Test the endpoints of one security policy, optionally only one security mode:

```
dotnet run --project samples/PQC/PqcClient -f net10.0 -- --policy ML_DSA_ML_KEM_AesGcm
dotnet run --project samples/PQC/PqcClient -f net10.0 -- --policy ECC_ML_KEM_nistP384_ChaChaPoly --mode SignAndEncrypt
```

Test every endpoint the server exposes:

```
dotnet run --project samples/PQC/PqcClient -f net10.0 -- --all
dotnet run --project samples/PQC/PqcClient -f net10.0 -- opc.tcp://localhost:62600/PqcServer --all --pki ca2
```

| Option | Meaning |
| --- | --- |
| `<server URL>` | Default: `opc.tcp://localhost:62600/PqcServer`. `opc.tls://localhost:62601/PqcServer` tests the endpoints of the TLS tunnel. |
| `--policy <name>` | Test the endpoints of one security policy, by display name or URI. |
| `--mode Sign\|SignAndEncrypt` | With `--policy`: test only this security mode. |
| `--all` | Test every endpoint of the server. |
| `--pki <variant>` | The PKI variant: `self-signed` (default), `ca1` or `ca2`. |
| `--pki-root <dir>` | The directory with the PKI variants. Default: `samples/PQC/pki`. |
| `--token-lifetime <seconds>` | The lifetime of the SecureChannel SecurityToken the client requests. Default: `60`. The server decides: it issues the lifetime it is configured with if that is shorter (PqcServer: 10 s), and it raises a request below 60 s to 60 s. |
| `--parallel` | Run all tests at the same time instead of one after the other. |
| `--discovery GetEndpoints2\|GetEndpoints` | The service that gets the endpoints. Default: `GetEndpoints2`. |
| `--verbose` | Log the information messages of the stack, including the SecureChannel renewal. |

The client gets the endpoints with the GetEndpoints2 service. Each selected endpoint is
tested once per user identity token type it supports. One test:

1. opens a SecureChannel, creates a session and activates it with the user identity,
2. reads `Server_ServerStatus_CurrentTime` once per second until the client renewed the
   SecurityToken of the SecureChannel,
3. reads once more, now secured with the renewed token,
4. closes the session.

The client detects the renewal with the `OnTokenActivated` event of the channel: the
test passes only if the channel reports a token with the same channel id and another
token id than the one the channel was opened with. The line of a passed test shows both
token ids and the lifetime the server issued the first token with.

The client renews the token after about 75% of the lifetime the server issued it with
(the stack varies this by 5% of the lifetime), and the test waits for the renewal for that
lifetime and 15 seconds more. With the 10 seconds of the PqcServer the test sees the
renewal 5 to 8 seconds after the session was activated and takes about 8 seconds; `--parallel` runs all tests at the same time. A test line looks
like this:

```
PASS  ML_DSA_ML_KEM_AesGcm SignAndEncrypt Certificate (7.7 s): channel 7: token 1 (lifetime 10 s) renewed to token 2 after 6.8 s, 8 reads, server time ...
```

The client has one application certificate per certificate type of the security profiles
and uses the one of the security policy of the endpoint. Both sides send their CA
certificates with the application certificate (`SendCertificateChain`). An
OpenSecureChannel message with ML-DSA-65 certificates, the ML-DSA-65 signature and the
ML-KEM Nonce has about 10 kB with a self-signed certificate, 16 kB with `ca1` and 22 kB
with `ca2`. It has to fit into one message chunk, which the default buffer size of 65535
bytes allows.

The client prints a `PASS` or `FAIL` line for every security policy, security mode and
user identity, and a summary. The exit code is `0` if all tests passed, `1` if a test
failed and `2` for a usage or setup error, e.g. missing certificates or a server that
does not answer.

## Add a security policy or certificate type

1. Add the security profile to `Profiles` in
   [`Shared/PqcSampleDefaults.cs`](Shared/PqcSampleDefaults.cs).
2. Add the `ServerSecurityPolicy` entries, and for a new certificate type the
   `CertificateIdentifier`, to [`PqcServer/PqcServer.Config.xml`](PqcServer/PqcServer.Config.xml).
3. For a new key algorithm, add it to the table in
   [`PqcCertificateTool/KeyAlgorithm.cs`](PqcCertificateTool/KeyAlgorithm.cs) and create
   the certificates again with `-Force`.

The client needs no change: it gets its application certificates and the user certificate
for a security policy from `Profiles`.
