# Automated test coverage

Run from the solution root with the .NET 10 SDK:

```powershell
dotnet test
```

The `FirebirdStudio.Tests` project currently contains deterministic unit tests for:

- Remote and embedded profile validation, invalid ports, control characters, pool bounds, and trigger/pooling constraints.
- JSON profile save/load/update/delete, concurrent saves within one repository instance, absence of password fields, malformed JSON, duplicate identifiers, and temporary-file cleanup.
- Firebird provider connection-string mapping for remote and embedded profiles, including the no-pooling override used by connection tests.
- Credential adapter save/get/delete, missing entries, stable profile-scoped keys, invalid profile identifiers, pre-cancelled operations, and zeroing of the retrieved byte buffer.
- Session connect/disconnect, duplicate session rejection, password redaction, cancellation and disposal, pooling configuration, and manager disposal behavior.
- SQL completion, SQL formatting, generated table DDL, and catalog source previews for views, triggers, procedures, and domains. Multiline comparisons normalize line endings to support LF and CRLF checkouts.

The deterministic session tests inject a fake provider connection. The credential adapter tests inject a fake `ILatchkey`; they do not substitute a plaintext backend into production code.

## Real Firebird TCP/IP integration

On Fedora x86-64 with Bash, Podman, and the .NET 10 SDK, run from the repository root:

```bash
bash scripts/test-firebird-tcp.sh        # 5.0, 4.0, 3.0, then 2.5
bash scripts/test-firebird-tcp.sh 5.0    # one version
```

Set `FIREBIRD_TEST_CONTAINER_RUNTIME=docker` to use Docker. The runner starts one disposable container per version with a temporary password and a dynamically assigned loopback port. It removes each container and its anonymous volumes on exit. The images are the [official Firebird images](https://hub.docker.com/r/firebirdsql/firebird) for 5.0.4, 4.0.7, and 3.0.14 and the [archived Firebird 2.5 image](https://github.com/jacobalberty/firebird-docker) for the legacy scenario.

For an existing dedicated test server, set the following environment variables and run the same suite from Linux or Windows.

| Variable | Value |
|---|---|
| `FIREBIRD_TEST_VERSION` | Expected server series, one of `5.0`, `4.0`, `3.0`, or `2.5` |
| `FIREBIRD_TEST_DIRECTORY` | Absolute path **on the server** to a dedicated test directory where Firebird may create and drop databases |
| `FIREBIRD_TEST_PASSWORD` | Test account password |
| `FIREBIRD_TEST_HOST` / `FIREBIRD_TEST_PORT` | Defaults to `127.0.0.1` / `3050` |
| `FIREBIRD_TEST_USER` | Defaults to `SYSDBA`. The account must be allowed to create databases and use their monitoring tables. |

```bash
dotnet test tests/FirebirdStudio.Tests/FirebirdStudio.Tests.csproj -c Release \
  --filter 'Category=FirebirdIntegration' --logger 'console;verbosity=detailed'
```

The TCP/IP test creates a new `studio-it-<guid>.fdb` and drops it after disconnecting. It exercises server and session behavior, catalog and routine metadata, table DDL, typed parameters, transaction visibility, cancellation, result paging, script execution, and manual transactions. Without `FIREBIRD_TEST_VERSION`, this test is skipped.

## Real Firebird embedded integration

Set `FIREBIRD_TEST_CLIENT_LIBRARY` to the full path of a compatible embedded Firebird client library, then run the integration tests. The client must match the test process architecture and have access to its native dependencies.

```powershell
$env:FIREBIRD_TEST_CLIENT_LIBRARY = 'C:\path\to\embedded\fbclient.dll'
dotnet test tests/FirebirdStudio.Tests/FirebirdStudio.Tests.csproj -c Release --filter 'Category=FirebirdIntegration'
```

The embedded scenarios create disposable databases in the system temp directory. They cover result paging, BLOB previews, table filters, row edits and staged deletion, transaction cleanup on disconnect, schema comparison, and migration rollback. Run the suite separately for each installed engine you want to verify. Ordinary packaging runs skip these tests unless the library is configured.

## Platform integration tests still required

Run credential-store round-trip, overwrite, delete, missing-key, locked/unavailable-store, and persistence tests on real Windows Credential Manager, macOS Keychain, and Linux Secret Service environments. Linux CI must provide a D-Bus session and Secret Service implementation (for example GNOME Keyring). Use unique disposable profile IDs and verify that no credential appears in the JSON profile file.

## Verification status

Pull-request validation runs the standard test suite and repository structure checks. Use the [Firebird compatibility matrix](../docs/architecture/FIREBIRD-COMPATIBILITY.md) to distinguish recorded real-server results from scenarios available in the current suite. Run `python scripts/verify-structure.py` to check source and project structure locally.
