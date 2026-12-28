using System.Collections.Concurrent;
using System.Net.Mail;
using System.Security.Claims;
using System.Threading.RateLimiting;
using AspNet.Security.OAuth.Apple;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var storagePath = builder.Configuration["Storage:Path"];
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("Sanatan.Web");
if (!string.IsNullOrWhiteSpace(storagePath))
{
    storagePath = Path.GetFullPath(storagePath);
    Directory.CreateDirectory(storagePath);
    var keyPath = Path.Combine(storagePath, "keys");
    Directory.CreateDirectory(keyPath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyPath));
}

builder.Services.AddDbContext<SanatanDbContext>(options =>
{
    var connectionString = !string.IsNullOrWhiteSpace(storagePath)
        ? $"Data Source={Path.Combine(storagePath, "sanatan.db")}"
        : builder.Configuration.GetConnectionString("SanatanDb");
    options.UseSqlite(connectionString);
});
builder.Services.AddSingleton<PasswordHasher<SanatanUser>>();
builder.Services.AddSingleton<LivePresenceService>();
builder.Services.AddSignalR();
builder.Services.AddHealthChecks();

var authentication = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "sanatan.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = builder.Environment.IsProduction()
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
    })
    .AddCookie("External", options =>
    {
        options.Cookie.Name = "sanatan.external";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = builder.Environment.IsProduction()
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
    });

var googleConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Google:ClientId"]) &&
                       !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Google:ClientSecret"]);
if (googleConfigured)
{
    authentication.AddGoogle("Google", options =>
    {
        options.ClientId = builder.Configuration["Authentication:Google:ClientId"]!;
        options.ClientSecret = builder.Configuration["Authentication:Google:ClientSecret"]!;
        options.CallbackPath = "/signin-google";
        options.SignInScheme = "External";
        options.Scope.Add("email");
        options.Scope.Add("profile");
    });
}

var appleConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Apple:ClientId"]) &&
                      !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Apple:TeamId"]) &&
                      !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Apple:KeyId"]) &&
                      !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Apple:PrivateKey"]);
if (appleConfigured)
{
    var applePrivateKey = builder.Configuration["Authentication:Apple:PrivateKey"]!;
    authentication.AddApple("Apple", options =>
    {
        options.ClientId = builder.Configuration["Authentication:Apple:ClientId"]!;
        options.TeamId = builder.Configuration["Authentication:Apple:TeamId"]!;
        options.KeyId = builder.Configuration["Authentication:Apple:KeyId"]!;
        options.PrivateKey = (_, _) => Task.FromResult(applePrivateKey.AsMemory());
        options.CallbackPath = "/signin-apple";
        options.SignInScheme = "External";
    });
}

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        policy.WithOrigins(origins)
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("api", limiter =>
    {
        limiter.PermitLimit = 60;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("account-deletion", limiter =>
    {
        limiter.PermitLimit = 5;
        limiter.Window = TimeSpan.FromMinutes(10);
        limiter.QueueLimit = 0;
    });
});

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SanatanDbContext>();
    await db.Database.EnsureCreatedAsync();

    var adminEmail = app.Configuration["Admin:Email"]?.Trim();
    var adminPassword = app.Configuration["Admin:Password"];
    if (!string.IsNullOrWhiteSpace(adminEmail) &&
        !string.IsNullOrWhiteSpace(adminPassword))
    {
        var normalizedEmail = adminEmail.ToUpperInvariant();
        var admin = await db.Users.FirstOrDefaultAsync(user => user.EmailNormalized == normalizedEmail);
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher<SanatanUser>>();
        if (admin is null)
        {
            admin = new SanatanUser
            {
                Email = adminEmail,
                EmailNormalized = normalizedEmail,
                DisplayName = "SANATAN Admin",
                Role = "Admin",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            db.Users.Add(admin);
        }

        admin.Role = "Admin";
        admin.PasswordHash = hasher.HashPassword(admin, adminPassword);
        await db.SaveChangesAsync();
    }
}

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("UnhandledRequest");
        logger.LogError(exception, "Unhandled exception for {Method} {Path}",
            context.Request.Method, context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            error = "An unexpected server error occurred.",
            requestId = context.TraceIdentifier
        });
    });
});

app.Use(async (context, next) =>
{
    context.Response.Headers.Append("X-Content-Type-Options", "nosniff");
    context.Response.Headers.Append("X-Frame-Options", "DENY");
    context.Response.Headers.Append("Referrer-Policy", "strict-origin-when-cross-origin");
    context.Response.Headers.Append("Permissions-Policy", "camera=(), microphone=(self), geolocation=()");
    context.Response.Headers.Append("Cross-Origin-Opener-Policy", "same-origin");
    await next();
});

app.UseCors("FrontendPolicy");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapHub<LiveHub>("/hubs/live").RequireAuthorization();

app.MapGet("/api/auth/me", async (
    HttpContext context,
    SanatanDbContext db) =>
{
    if (context.User.Identity?.IsAuthenticated != true)
    {
        return Results.Ok(new { authenticated = false });
    }

    var id = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (!int.TryParse(id, out var userId))
    {
        return Results.Ok(new { authenticated = false });
    }

    var user = await db.Users.FindAsync(userId);
    if (user is null)
    {
        return Results.Ok(new { authenticated = false });
    }

    return Results.Ok(new
    {
        authenticated = true,
        id = user.Id,
        email = user.Email,
        displayName = user.DisplayName,
        role = user.Role
    });
});

app.MapPost("/api/auth/register", async (
    RegisterRequest request,
    SanatanDbContext db,
    PasswordHasher<SanatanUser> hasher,
    HttpContext context) =>
{
    var email = request.Email?.Trim();
    var password = request.Password;
    if (string.IsNullOrWhiteSpace(email) ||
        !MailAddress.TryCreate(email, out _) ||
        password is null ||
        password.Length < 8)
    {
        return Results.BadRequest(new { error = "Use a valid email and a password of at least 8 characters." });
    }

    var normalizedEmail = email.ToUpperInvariant();
    if (await db.Users.AnyAsync(user => user.EmailNormalized == normalizedEmail))
    {
        return Results.Conflict(new { error = "An account with this email already exists." });
    }

    var user = new SanatanUser
    {
        Email = email,
        EmailNormalized = normalizedEmail,
        DisplayName = request.DisplayName?.Trim() is { Length: > 0 } name ? name : email,
        Role = "User",
        CreatedAtUtc = DateTimeOffset.UtcNow
    };
    user.PasswordHash = hasher.HashPassword(user, password);
    db.Users.Add(user);
    await db.SaveChangesAsync();
    await SignInUser(context, user);

    return Results.Ok(new
    {
        id = user.Id,
        email = user.Email,
        displayName = user.DisplayName,
        role = user.Role
    });
}).RequireRateLimiting("api");

app.MapPost("/api/auth/login", async (
    LoginRequest request,
    SanatanDbContext db,
    PasswordHasher<SanatanUser> hasher,
    HttpContext context) =>
{
    var email = request.Email?.Trim();
    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(request.Password))
    {
        return Results.BadRequest(new { error = "Email and password are required." });
    }

    var normalizedEmail = email.ToUpperInvariant();
    var user = await db.Users.FirstOrDefaultAsync(value => value.EmailNormalized == normalizedEmail);
    if (user?.PasswordHash is null)
    {
        return Results.Unauthorized();
    }

    var result = hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);
    if (result == PasswordVerificationResult.Failed)
    {
        return Results.Unauthorized();
    }

    if (result == PasswordVerificationResult.SuccessRehashNeeded)
    {
        user.PasswordHash = hasher.HashPassword(user, request.Password);
        await db.SaveChangesAsync();
    }

    await SignInUser(context, user);
    return Results.Ok(new
    {
        id = user.Id,
        email = user.Email,
        displayName = user.DisplayName,
        role = user.Role
    });
}).RequireRateLimiting("api");

app.MapPost("/api/auth/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok(new { status = "signed out" });
});

app.MapDelete("/api/auth/account", async (
    HttpContext context,
    SanatanDbContext db) =>
{
    var id = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (!int.TryParse(id, out var userId))
    {
        return Results.Unauthorized();
    }

    var user = await db.Users.FindAsync(userId);
    if (user is null)
    {
        return Results.Unauthorized();
    }

    db.Users.Remove(user);
    await db.SaveChangesAsync();
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
}).RequireAuthorization().RequireRateLimiting("account-deletion");

app.MapGet("/api/auth/providers", () => Results.Ok(new
{
    google = googleConfigured,
    apple = appleConfigured
}));

app.MapGet("/api/auth/external/{provider}", (string provider) =>
{
    var normalizedProvider = provider.ToLowerInvariant();
    var configured = normalizedProvider == "google" ? googleConfigured :
                     normalizedProvider == "apple" ? appleConfigured : false;
    if (!configured)
    {
        return Results.NotFound(new { error = $"{provider} sign-in is not configured." });
    }

    var properties = new AuthenticationProperties
    {
        RedirectUri = "/api/auth/external/callback"
    };
    properties.Items["provider"] = normalizedProvider;
    return Results.Challenge(properties, [normalizedProvider == "google" ? "Google" : "Apple"]);
});

app.MapGet("/api/auth/external/callback", async (
    HttpContext context,
    SanatanDbContext db) =>
{
    var external = await context.AuthenticateAsync("External");
    var subject = external.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    var provider = external.Ticket?.AuthenticationScheme;
    if (!external.Succeeded || string.IsNullOrWhiteSpace(subject) || provider is null)
    {
        await context.SignOutAsync("External");
        return Results.Redirect("/?auth=error");
    }

    var email = external.Principal?.FindFirst(ClaimTypes.Email)?.Value?.Trim();
    var displayName = external.Principal?.FindFirst(ClaimTypes.Name)?.Value?.Trim();
    var normalizedEmail = email?.ToUpperInvariant();
    SanatanUser? user = provider.Equals("Google", StringComparison.OrdinalIgnoreCase)
        ? await db.Users.FirstOrDefaultAsync(value => value.GoogleSubject == subject)
        : await db.Users.FirstOrDefaultAsync(value => value.AppleSubject == subject);

    if (user is null && normalizedEmail is not null)
    {
        user = await db.Users.FirstOrDefaultAsync(value => value.EmailNormalized == normalizedEmail);
    }

    if (user is null)
    {
        user = new SanatanUser
        {
            Email = email,
            EmailNormalized = normalizedEmail,
            DisplayName = displayName ?? (email ?? $"{provider} user"),
            Role = "User",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
    }

    if (provider.Equals("Google", StringComparison.OrdinalIgnoreCase))
    {
        user.GoogleSubject = subject;
    }
    else
    {
        user.AppleSubject = subject;
    }

    if (string.IsNullOrWhiteSpace(user.DisplayName) && !string.IsNullOrWhiteSpace(displayName))
    {
        user.DisplayName = displayName;
    }

    await db.SaveChangesAsync();
    await context.SignOutAsync("External");
    await SignInUser(context, user);
    return Results.Redirect("/?auth=success");
});

app.MapGet("/api/live/status", (LivePresenceService presence) =>
    Results.Ok(new
    {
        liveUsers = presence.LiveUsers,
        currentActivity = presence.CurrentActivity,
        serverTimeUtc = DateTimeOffset.UtcNow
    })).RequireAuthorization();

app.MapPost("/api/live/activity", async (
    LiveActivity activity,
    LivePresenceService presence,
    IHubContext<LiveHub> hub) =>
{
    if (string.IsNullOrWhiteSpace(activity.Type))
    {
        return Results.BadRequest(new { error = "Activity type is required." });
    }

    var normalized = activity with
    {
        Type = activity.Type.Trim()[..Math.Min(activity.Type.Trim().Length, 40)],
        Detail = activity.Detail?.Trim()[..Math.Min(activity.Detail?.Trim().Length ?? 0, 120)]
    };

    presence.RecordActivity(normalized);
    await hub.Clients.All.SendAsync("LiveActivity", normalized);
    return Results.Accepted();
}).RequireAuthorization().RequireRateLimiting("api");

app.MapGet("/api/admin/status", () => Results.Ok(new
{
    status = "admin access verified",
    serverTimeUtc = DateTimeOffset.UtcNow
})).RequireAuthorization("AdminOnly");

app.MapGet("/api/health", () => Results.Ok(new
{
    status = "healthy",
    serverTimeUtc = DateTimeOffset.UtcNow
}));

app.MapHealthChecks("/health");

var assetLinkFingerprints = builder.Configuration
    .GetSection("DigitalAssetLinks:Sha256Fingerprints")
    .Get<string[]>() ?? [];

app.MapGet("/.well-known/assetlinks.json", () => Results.Json(new[]
{
    new
    {
        relation = new[] { "delegate_permission/common.handle_all_urls" },
        target = new
        {
            @namespace = "android_app",
            package_name = "com.jharishav99.sanatan",
            sha256_cert_fingerprints = assetLinkFingerprints
                .Where(fingerprint => !string.IsNullOrWhiteSpace(fingerprint))
                .Select(fingerprint => fingerprint.Trim())
                .ToArray()
        }
    }
}));

app.MapFallbackToFile("/index.html");

app.Run();

static async Task SignInUser(HttpContext context, SanatanUser user)
{
    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new(ClaimTypes.Name, user.DisplayName),
        new(ClaimTypes.Role, user.Role)
    };
    if (!string.IsNullOrWhiteSpace(user.Email))
    {
        claims.Add(new Claim(ClaimTypes.Email, user.Email));
    }

    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    var principal = new ClaimsPrincipal(identity);
    var properties = new AuthenticationProperties
    {
        IsPersistent = true,
        AllowRefresh = true
    };
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, properties);
}

public sealed record RegisterRequest(string? Email, string? Password, string? DisplayName);
public sealed record LoginRequest(string? Email, string? Password);
public sealed record LiveActivity(string Type, string? Detail);

public sealed class SanatanUser
{
    public int Id { get; set; }
    public string? Email { get; set; }
    public string? EmailNormalized { get; set; }
    public string DisplayName { get; set; } = "";
    public string? PasswordHash { get; set; }
    public string Role { get; set; } = "User";
    public string? GoogleSubject { get; set; }
    public string? AppleSubject { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class SanatanDbContext(DbContextOptions<SanatanDbContext> options) : DbContext(options)
{
    public DbSet<SanatanUser> Users => Set<SanatanUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SanatanUser>(entity =>
        {
            entity.HasKey(user => user.Id);
            entity.HasIndex(user => user.EmailNormalized).IsUnique();
            entity.HasIndex(user => user.GoogleSubject).IsUnique();
            entity.HasIndex(user => user.AppleSubject).IsUnique();
            entity.Property(user => user.Email).HasMaxLength(320);
            entity.Property(user => user.EmailNormalized).HasMaxLength(320);
            entity.Property(user => user.DisplayName).HasMaxLength(120);
            entity.Property(user => user.Role).HasMaxLength(20);
        });
    }
}

public sealed class LivePresenceService
{
    private readonly ConcurrentDictionary<string, byte> _connections = new();
    private readonly object _activityLock = new();
    private LiveActivity _currentActivity = new("welcome", "A devotee joined SANATAN");

    public int LiveUsers => _connections.Count;

    public LiveActivity CurrentActivity
    {
        get
        {
            lock (_activityLock)
            {
                return _currentActivity;
            }
        }
    }

    public void Connect(string connectionId) => _connections.TryAdd(connectionId, 0);

    public void Disconnect(string connectionId) => _connections.TryRemove(connectionId, out _);

    public void RecordActivity(LiveActivity activity)
    {
        lock (_activityLock)
        {
            _currentActivity = activity;
        }
    }
}

public sealed class LiveHub(LivePresenceService presence, IHubContext<LiveHub> hub) : Hub
{
    public override async Task OnConnectedAsync()
    {
        presence.Connect(Context.ConnectionId);
        await hub.Clients.All.SendAsync("LivePresence", presence.LiveUsers);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        presence.Disconnect(Context.ConnectionId);
        await hub.Clients.All.SendAsync("LivePresence", presence.LiveUsers);
        await base.OnDisconnectedAsync(exception);
    }

    public async Task SendActivity(LiveActivity activity)
    {
        if (string.IsNullOrWhiteSpace(activity.Type))
        {
            throw new HubException("Activity type is required.");
        }

        var normalized = activity with
        {
            Type = activity.Type.Trim()[..Math.Min(activity.Type.Trim().Length, 40)],
            Detail = activity.Detail?.Trim()[..Math.Min(activity.Detail?.Trim().Length ?? 0, 120)]
        };

        presence.RecordActivity(normalized);
        await Clients.All.SendAsync("LiveActivity", normalized);
    }
}
