using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using Serilog.Events;
using RemoteAppManager.Core.Extensions;
using RemoteAppManager.Web.Workers;

try
{
    Console.Title = "RemoteApp & RDS Session Manager";
}
catch
{
    // Ignore when running non-interactively as a service
}

var webAppOptions = new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
};

var builder = WebApplication.CreateBuilder(webAppOptions);

// Enable Windows Service hosting
builder.Host.UseWindowsService(options =>
{
    options.ServiceName = "RemoteAppManagerWeb";
});

// Serilog Structured Logging
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        path: Path.Combine(AppContext.BaseDirectory, "logs", "service-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

builder.Host.UseSerilog();

// Core Services
builder.Services.AddRemoteAppManagerCore(builder.Configuration);

// Background Worker for pre-warming cache
builder.Services.AddHostedService<RdsRefreshBackgroundWorker>();

// Cookie Authentication
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "RemoteAppManager_Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.SlidingExpiration = false;
        options.Events.OnSigningIn = context =>
        {
            // The handler sets an expiry before invoking this event. Keep the cookie for the browser session.
            context.Properties.ExpiresUtc = null;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }
            context.Response.Redirect("/");
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization();

// Brotli/Gzip for JSON snapshots and static assets
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
});

// Controllers & JSON options
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });

// OpenAPI / Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "RemoteApp & RDS Session Manager Web API",
        Version = "v1",
        Description = "API для управления фермами RemoteApp, активными сеансами, профилями и кэшем 1С"
    });
});

// Health Checks
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy("RemoteApp Manager Service is running"));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(
            new { message = "Внутренняя ошибка сервиса. Подробности в журнале" },
            context.RequestAborted);
    }));
}

app.UseResponseCompression();

var staticFileOptions = new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // Markup, styles and scripts are revalidated by ETag on every load (cheap 304), images are cached
        string ext = Path.GetExtension(ctx.File.Name);
        bool isImage = ext is ".png" or ".ico" or ".svg";
        ctx.Context.Response.Headers.CacheControl = isImage ? "public, max-age=604800" : "no-cache";
    }
};

app.UseDefaultFiles();
app.UseStaticFiles(staticFileOptions);

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

// API description is available to signed-in administrators only
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/swagger"),
    branch => branch.Use(async (context, next) =>
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await next(context);
    }));

app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "RemoteApp Manager Web API v1");
    c.RoutePrefix = "swagger";
});

app.MapHealthChecks("/health");
app.MapControllers();

// Unknown API routes are an error, not a page
app.MapFallback("/api/{**path}", () => Results.Json(new { message = "Маршрут API не найден" }, statusCode: StatusCodes.Status404NotFound));

// Fallback to index.html for SPA routing
app.MapFallbackToFile("index.html", staticFileOptions);

try
{
    string url = builder.Configuration["Kestrel:Endpoints:Http:Url"] ?? "http://localhost:5000";
    Log.Information("Starting RemoteApp & RDS Session Manager Web Service on {Url}", url);
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "RemoteApp Manager Service terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
