# Enterprise Secure Proxy API

A configuration-driven, fail-closed proxy (C# / .NET 8, ASP.NET Core, EF Core, SQL Server). A caller asks for a configured operation by key with `POST /api/proxy/execute`. The destination, HTTP method and path come only from the database, and a request that fails any check never reaches the destination.

Design and decisions: [DESIGN-NOTES.md](DESIGN-NOTES.md). Fixed defects: [DEFECT-REPORT.md](DEFECT-REPORT.md). AI usage: [AI-USAGE.md](AI-USAGE.md).

## Requirements

- .NET 8 SDK
- SQL Server (LocalDB is enough) to run the application. The tests do not need it.

## Build and test

    dotnet build
    dotnet test

## Set up the database

By default the command below creates the database `EnterpriseProxy` on LocalDB, which is also what `appsettings.Development.json` uses. For another server or database, pass the connection string with `--connection` and set the same value in `ConnectionStrings__Proxy` when you run the application.

    dotnet tool restore
    dotnet ef database update --project src/EnterpriseProxy.Api
    dotnet ef database update --project src/EnterpriseProxy.Api --connection "<connection string>"   # other server

## Configure secrets

Nothing secret is stored in the repository. Provide these as environment variables (PowerShell syntax; use `export` on Linux or macOS):

| Variable | Purpose |
|---|---|
| `ConnectionStrings__Proxy` | SQL Server connection string (required outside Development) |
| `Admin__ApiKey` | Key for the admin endpoints, sent as `X-Admin-Key`. Without it they are closed. |
| `Encryption__Keys__<reference>` | Base64 of a 32-byte AES-256 key, for the encryption profile whose `KeyReference` is `<reference>` |

    $env:Admin__ApiKey = "<long random value>"
    ${env:Encryption__Keys__customer-key} = "<output of: openssl rand -base64 32>"

Other settings (section `Proxy`, defaults shown): `ConfigCacheSeconds` 30, `MaxEnvelopeBytes` 1048576, `RateLimit:PermitLimit` 100, `RateLimit:WindowSeconds` 60.

## Add a destination and an operation

Configuration lives in the database. Example: a destination, and an operation `customer.get` that calls `GET /customers/{urlId}` on it. Destinations must use https.

    DECLARE @d uniqueidentifier = NEWID(), @o uniqueidentifier = NEWID();
    INSERT Destinations (Id, Name, BaseUrl, IsEnabled, TimeoutSeconds, AllowedPorts, AllowPrivateAddress, MaxConcurrency, MaxResponseBytes, CreatedAtUtc, UpdatedAtUtc)
    VALUES (@d, N'example', N'https://api.example.com/v1', 1, 30, N'', 0, 50, 10485760, SYSUTCDATETIME(), SYSUTCDATETIME());
    INSERT Operations (Id, OperationKey, DestinationId, HttpMethod, PathTemplate, IsEnabled, MaxRequestBytes, RequiresEncryption, UnknownParameterPolicy, CreatedAtUtc, UpdatedAtUtc)
    VALUES (@o, N'customer.get', @d, N'GET', N'/customers/{urlId}', 1, 65536, 0, N'Reject', SYSUTCDATETIME(), SYSUTCDATETIME());
    INSERT ParameterRules (Id, OperationId, Name, Location, IsRequired, DataType)
    VALUES (NEWID(), @o, N'urlId', N'Path', 1, N'String');
    INSERT HeaderRules (Id, OperationId, HeaderName) VALUES (NEWID(), @o, N'X-Tenant');

## Run

    dotnet run --project src/EnterpriseProxy.Api --launch-profile https

If the browser or `curl` rejects the development certificate, run `dotnet dev-certs https --trust`. Then send `POST https://localhost:7022/api/proxy/execute` with `Content-Type: application/json` and the body:

    {"clientId":"customer.get","json":{"urlId":"42"}}

For an operation that requires encryption, send `encryptedPayload` instead of `json`; the format is in [DESIGN-NOTES.md](DESIGN-NOTES.md).

## Change configuration at run time

`GET` and `PUT` on `/api/admin/operations/{id}` with `X-Admin-Key`. `GET` returns the version as an `ETag`; `PUT` must send it back in `If-Match`. A stale version returns 409 and changes nothing. Every change is recorded in `ConfigurationHistory`.
