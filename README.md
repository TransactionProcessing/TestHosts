# TestHosts

## HTTPS listener

Staging and development-staging configurations enable the HTTPS-only Kestrel listener on port 9000 using the shared `TransactionProcessing.CertificateDefaults` package. Supply the CA-issued certificate through deployment configuration:

- `ServiceOptions__KestrelOptions__Path`: path to the mounted PFX file, or a PEM full-chain file (leaf first, then intermediates).
- For PFX, set `ServiceOptions__KestrelOptions__Password` through a secret provider.
- For PEM, set `ServiceOptions__KestrelOptions__KeyPath` to the matching private key file.

The certificate must include the deployed TestHosts DNS name in its SAN and its chain must be trusted by callers. The shared package fails startup if certificate configuration is missing or invalid. Protect mounted private keys and do not commit certificates or credentials. Local and integration-test configurations leave HTTPS disabled unless explicitly enabled.
