# TestHosts

## Certificate rotation

TestHosts uses `ConfigureTransactionProcessingHttps()` with an explicit
`ListenAnyIP(9000, ... UseHttps())` listener. CertificateDefaults 2026.12.5
applies its HTTPS defaults to that listener. An endpoint with its own
certificate or selector keeps its own configuration.

Enable rotation in the TestHosts entry in the configuration service for each
deployment environment. No additional appsettings entries are required.

| Configuration key | Value |
| --- | --- |
| `ServiceOptions:KestrelOptions:ReloadEnabled` | `true` |
| `ServiceOptions:KestrelOptions:ReloadBeforeExpiry` | Positive .NET time span, for example `01:00:00` |

The default is disabled, with a one-hour expiry window when enabled. Choose a
window that starts after the external CA renewal normally completes and leaves
enough time to recover from failed renewals. Confirm the CA schedule and
deployment mounts before enabling this in each environment.

The shared service checks every five seconds inside the expiry window. It
validates the replacement and requires a later expiry. Invalid or unavailable
files leave the active certificate in use and are retried. New HTTP/1.1 and
HTTP/2 TLS handshakes receive the replacement after a successful reload.
Existing connections remain usable. TLS session resumption can retain earlier
authentication state, and HTTP/3 is outside the shared callback's support.

Renew externally and atomically replace the PFX at its configured path.
For PEM, switch a directory symlink containing both the full chain and
matching key. Omit the root from the served chain. If the PFX password changes,
update the configuration-service value before or alongside the file.
The provider polls for changes every five minutes by default. Environment-variable
changes require a restart. Allow for provider refresh and retries when
choosing the window.

Monitor the shared certificate reload logs and certificate expiry. Verify the
served chain and hostname from a trusted client after rotation. The shared
package logs reload success and failure. Expiry metrics and alerting can be
added centrally if deployment monitoring needs them.

The `CertificateRotationTests` integration test exercises the explicit HTTPS
listener with a PFX, an invalid replacement, a subsequent valid replacement,
and an existing connection. It trusts only the generated test certificates
and disables TLS resumption for fresh-handshake verification.

## HTTPS listener

Staging and development-staging configurations enable the HTTPS-only Kestrel listener on port 9000 using the shared `TransactionProcessing.CertificateDefaults` package. Supply the CA-issued certificate through deployment configuration:

- `ServiceOptions__KestrelOptions__Path`: path to the mounted PFX file, or a PEM full-chain file (leaf first, then intermediates).
- For PFX, set `ServiceOptions__KestrelOptions__Password` through a secret provider.
- For PEM, set `ServiceOptions__KestrelOptions__KeyPath` to the matching private key file.

The certificate must include the deployed TestHosts DNS name in its SAN and its chain must be trusted by callers. The shared package fails startup if certificate configuration is missing or invalid. Protect mounted private keys and do not commit certificates or credentials. Local and integration-test configurations leave HTTPS disabled unless explicitly enabled.
