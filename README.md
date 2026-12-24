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

## Deploy live

1. Push this repository to GitHub.
2. Create an Azure App Service, Render Web Service, or Railway service using the Dockerfile.
3. Set the public port to 8080 and enable HTTPS and WebSockets.
4. Add `Cors__AllowedOrigins__0=https://your-domain.example` only if the frontend is hosted on another origin.
5. Use the platform's custom-domain flow, attach your domain, and verify `/health`, `/manifest.json`, `/sw.js`, and `/hubs/live/negotiate`.

The live presence count is process-local. A single instance is supported by this repository. For horizontal scaling, replace the in-memory presence service and add a shared SignalR backplane such as Redis.
