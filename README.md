# SANATAN Web

ASP.NET Core 10 + SignalR PWA for a single-user digital mandir.

## Run locally

```powershell
cd C:\Users\sljha\Downloads\rel\Sanatan.Web
dotnet restore
dotnet run --launch-profile http
```

Open `http://localhost:5277`. Health: `http://localhost:5277/health`.

## Authentication and database

The app uses a SQLite database (`sanatan.db`) for email/password users and role-based admin accounts.

For local email/password testing, create an account from the sign-in screen. To seed an admin account, set environment variables before starting:

```powershell
$env:Admin__Email = "admin@example.com"
$env:Admin__Password = "UseAStrongUniquePassword"
dotnet run --launch-profile http
```

Google sign-in:

```powershell
$env:Authentication__Google__ClientId = "..."
$env:Authentication__Google__ClientSecret = "..."
```

Apple sign-in:

```powershell
$env:Authentication__Apple__ClientId = "..."
$env:Authentication__Apple__TeamId = "..."
$env:Authentication__Apple__KeyId = "..."
$env:Authentication__Apple__PrivateKey = "..."
```

Configure the OAuth provider callback URLs as `https://your-domain.example/signin-google` and `https://your-domain.example/signin-apple`.

## Production container

```powershell
docker build -t sanatan-web .
docker run --rm -p 8080:8080 sanatan-web
```

The container listens on port 8080. Set `Cors__AllowedOrigins__0=https://your-domain.example` when a separate frontend origin is used.

## Render deployment settings

Create a Render Web Service using the repository's Dockerfile with these exact settings:

| Setting | Value |
| --- | --- |
| Runtime | Docker |
| Dockerfile path | `./Dockerfile` |
| Docker build context | `.` |
| Docker command | Leave blank; the Dockerfile entrypoint starts the app |
| Health check path | `/health` |
| Port | `8080` |
| Auto-deploy | Enabled from the deployment branch |

Add a Render persistent disk:

| Disk setting | Value |
| --- | --- |
| Name | `sanatan-data` |
| Mount path | `/var/data` |
| Initial size | `1 GB` |

Set these Render environment variables:

| Variable | Value |
| --- | --- |
| `ASPNETCORE_ENVIRONMENT` | `Production` |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | `true` |
| `Storage__Path` | `/var/data` |

The app writes `sanatan.db` and Data Protection keys under `Storage__Path`. Do not set `ConnectionStrings__SanatanDb` for this deployment; `Storage__Path` controls both database and key storage.

For Digital Asset Links, set one or more fingerprints in Render:

```text
DigitalAssetLinks__Sha256Fingerprints__0=<SHA-256 fingerprint>
DigitalAssetLinks__Sha256Fingerprints__1=<second SHA-256 fingerprint>
```

The package name is fixed to `com.jharishav99.sanatan`. Add the fingerprint environment variables only after obtaining the signing certificate fingerprints from the Google Play Console or your signing key.

Set OAuth, admin, and CORS variables only when needed. Store secrets only in Render environment variables, never in this repository.

## Deploy live

1. Push this repository to GitHub.
2. Create the Render Web Service and persistent disk with the settings above.
3. Set the environment variables and attach the disk before the first deployment.
4. Enable HTTPS and WebSockets.
5. Add `Cors__AllowedOrigins__0=https://your-domain.example` only if the frontend is hosted on another origin.
6. Use the platform's custom-domain flow, attach your domain, and verify `/health`, `/manifest.json`, `/sw.js`, `/privacy.html`, `/delete-account.html`, `/.well-known/assetlinks.json`, and `/hubs/live/negotiate`.

The live presence count is process-local. A single instance is supported by this repository. For horizontal scaling, replace the in-memory presence service and add a shared SignalR backplane such as Redis.
